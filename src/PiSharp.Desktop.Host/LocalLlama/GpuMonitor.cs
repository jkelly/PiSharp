// Live GPU VRAM monitor: NVML P/Invoke (primary, sub-millisecond, per-PID VRAM), nvidia-smi fallback,
// Windows DXGI fallback (AMD/Intel), system RAM readout, plus deterministic FakeGpuMonitor for automated tests.
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace PiSharp.Desktop.Host.LocalLlama;

/// <summary>Probes live GPU memory and per-process VRAM consumption.</summary>
internal interface IGpuMonitor : IDisposable
{
    Task<GpuSnapshot> SnapshotAsync(CancellationToken cancellationToken = default);
}

/// <summary>Composite monitor trying NVML -> nvidia-smi -> DXGI -> system RAM only.</summary>
internal sealed class CompositeGpuMonitor : IGpuMonitor
{
    private readonly NvmlProbe nvml = new();
    private readonly SemaphoreSlim gate = new(1, 1);
    private GpuSnapshot? cached;
    private DateTimeOffset cachedAt;

    public async Task<GpuSnapshot> SnapshotAsync(CancellationToken cancellationToken = default)
    {
        if (cached is { } recent && DateTimeOffset.UtcNow - cachedAt < TimeSpan.FromMilliseconds(750))
            return recent;

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (cached is { } hit && DateTimeOffset.UtcNow - cachedAt < TimeSpan.FromMilliseconds(750))
                return hit;

            var (totalRam, availRam) = ReadSystemRamMiB();
            var now = DateTimeOffset.UtcNow;

            if (nvml.TryRead(out var nvDevices, out var nvProcs))
            {
                return Cache(new GpuSnapshot("nvml", nvDevices.Count > 0, nvDevices, nvProcs, totalRam, availRam, now));
            }

            if (await TryNvidiaSmiAsync(cancellationToken).ConfigureAwait(false) is { } smi)
            {
                return Cache(new GpuSnapshot("nvidia-smi", smi.Devices.Count > 0, smi.Devices, smi.Processes, totalRam, availRam, now));
            }

            if (OperatingSystem.IsWindows() && DxgiProbe.TryRead(out var dxgiDevices))
            {
                return Cache(new GpuSnapshot("dxgi", dxgiDevices.Count > 0, dxgiDevices, [], totalRam, availRam, now));
            }

            return Cache(new GpuSnapshot("cpu-only", false, [], [], totalRam, availRam, now,
                "No supported GPU telemetry driver detected (NVIDIA NVML/nvidia-smi or DXGI). CPU RAM fallback active."));
        }
        finally
        {
            gate.Release();
        }
    }

    public void InvalidateCache() => cached = null;

    private GpuSnapshot Cache(GpuSnapshot snapshot)
    {
        cached = snapshot;
        cachedAt = snapshot.CapturedAt;
        return snapshot;
    }

    public void Dispose()
    {
        nvml.Dispose();
        gate.Dispose();
    }

    // ─── NVIDIA NVML P/Invoke (nvml.dll) ────────────────────────────────────

    private sealed unsafe class NvmlProbe : IDisposable
    {
        private const int NvmlSuccess = 0;
        private const int NvmlErrorInsufficientSize = 7;

        [StructLayout(LayoutKind.Sequential)]
        private struct NvmlMemory
        {
            public ulong Total;
            public ulong Free;
            public ulong Used;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NvmlUtilization
        {
            public uint Gpu;
            public uint Memory;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NvmlProcessInfoV2
        {
            public uint Pid;
            public ulong UsedGpuMemory;
            public uint GpuInstanceId;
            public uint ComputeInstanceId;
        }

        private delegate int InitDelegate();
        private delegate int ShutdownDelegate();
        private delegate int DeviceGetCountDelegate(out uint count);
        private delegate int DeviceGetHandleDelegate(uint index, out IntPtr device);
        private delegate int DeviceGetStringDelegate(IntPtr device, byte* buffer, uint length);
        private delegate int DeviceGetMemoryInfoDelegate(IntPtr device, out NvmlMemory memory);
        private delegate int DeviceGetTemperatureDelegate(IntPtr device, uint sensorType, out uint temp);
        private delegate int DeviceGetUtilizationDelegate(IntPtr device, out NvmlUtilization util);
        private delegate int DeviceGetComputeProcsDelegate(IntPtr device, ref uint count, NvmlProcessInfoV2* infos);

        private IntPtr handle;
        private bool initialized;
        private bool unavailable;
        private ShutdownDelegate? shutdown;
        private DeviceGetCountDelegate? getCount;
        private DeviceGetHandleDelegate? getHandle;
        private DeviceGetStringDelegate? getName;
        private DeviceGetStringDelegate? getUuid;
        private DeviceGetMemoryInfoDelegate? getMemory;
        private DeviceGetTemperatureDelegate? getTemp;
        private DeviceGetUtilizationDelegate? getUtil;
        private DeviceGetComputeProcsDelegate? getProcs;

        public bool TryRead(out List<GpuDeviceInfo> devices, out List<GpuProcessUsage> processes)
        {
            devices = [];
            processes = [];
            if (unavailable || !EnsureInit()) return false;
            try
            {
                if (getCount!(out var count) != NvmlSuccess) return false;
                var nameBuf = stackalloc byte[96];
                var uuidBuf = stackalloc byte[96];
                var procs = stackalloc NvmlProcessInfoV2[64];
                for (uint i = 0; i < count; i++)
                {
                    if (getHandle!(i, out var dev) != NvmlSuccess) continue;
                    if (getMemory!(dev, out var mem) != NvmlSuccess) continue;
                    var name = getName!(dev, nameBuf, 96) == NvmlSuccess ? ReadNullTerminated(nameBuf, 96) : $"NVIDIA GPU {i}";
                    var uuid = getUuid is not null && getUuid(dev, uuidBuf, 96) == NvmlSuccess ? ReadNullTerminated(uuidBuf, 96) : null;
                    int? temp = getTemp is not null && getTemp(dev, 0, out var t) == NvmlSuccess ? (int)t : null;
                    int? util = getUtil is not null && getUtil(dev, out var u) == NvmlSuccess ? (int)u.Gpu : null;

                    const long MiB = 1024L * 1024L;
                    devices.Add(new GpuDeviceInfo((int)i, name, "nvidia", uuid,
                        (long)(mem.Total / MiB), (long)(mem.Used / MiB), (long)(mem.Free / MiB), temp, util));

                    if (getProcs is not null)
                    {
                        uint procCount = 64;
                        var status = getProcs(dev, ref procCount, procs);
                        if (status == NvmlSuccess || status == NvmlErrorInsufficientSize)
                        {
                            var n = Math.Min((int)procCount, 64);
                            for (var p = 0; p < n; p++)
                            {
                                // NVML reports ulong.MaxValue when per-process memory is unavailable (e.g. WDDM).
                                var usedBytes = procs[p].UsedGpuMemory;
                                if (usedBytes == ulong.MaxValue) continue;
                                processes.Add(new GpuProcessUsage((int)procs[p].Pid, (int)i, (long)(usedBytes / MiB)));
                            }
                        }
                    }
                }
                return devices.Count > 0;
            }
            catch
            {
                return false;
            }
        }

        private bool EnsureInit()
        {
            if (initialized) return true;
            if (unavailable) return false;
            try
            {
                // Windows: full paths only. A bare "nvml.dll" is searched for in the current folder and on PATH too, so a planted one would
                // load into the host (security review 2026-12-17, follow-up). The driver installs it in System32 (older drivers: NVSMI).
                // Linux: the dynamic loader's search (ld.so cache, system folders), which never looks in the current folder or PATH.
                string[] candidates = OperatingSystem.IsWindows()
                    ? [Path.Combine(Environment.SystemDirectory, "nvml.dll"),
                       Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvml.dll")]
                    : ["libnvidia-ml.so.1", "libnvidia-ml.so"];
                foreach (var path in candidates)
                {
                    if (NativeLibrary.TryLoad(path, out handle)) break;
                }
                if (handle == IntPtr.Zero) { unavailable = true; return false; }

                var init = Bind<InitDelegate>("nvmlInit_v2") ?? Bind<InitDelegate>("nvmlInit");
                shutdown = Bind<ShutdownDelegate>("nvmlShutdown");
                getCount = Bind<DeviceGetCountDelegate>("nvmlDeviceGetCount_v2");
                getHandle = Bind<DeviceGetHandleDelegate>("nvmlDeviceGetHandleByIndex_v2");
                getName = Bind<DeviceGetStringDelegate>("nvmlDeviceGetName");
                getUuid = Bind<DeviceGetStringDelegate>("nvmlDeviceGetUUID");
                getMemory = Bind<DeviceGetMemoryInfoDelegate>("nvmlDeviceGetMemoryInfo");
                getTemp = Bind<DeviceGetTemperatureDelegate>("nvmlDeviceGetTemperature");
                getUtil = Bind<DeviceGetUtilizationDelegate>("nvmlDeviceGetUtilizationRates");
                getProcs = Bind<DeviceGetComputeProcsDelegate>("nvmlDeviceGetComputeRunningProcesses_v3")
                        ?? Bind<DeviceGetComputeProcsDelegate>("nvmlDeviceGetComputeRunningProcesses_v2");

                if (init is null || getCount is null || getHandle is null || getName is null || getMemory is null || init() != NvmlSuccess)
                {
                    Dispose();
                    unavailable = true;
                    return false;
                }
                initialized = true;
                return true;
            }
            catch
            {
                Dispose();
                unavailable = true;
                return false;
            }
        }

        private T? Bind<T>(string symbol) where T : Delegate =>
            NativeLibrary.TryGetExport(handle, symbol, out var ptr) ? Marshal.GetDelegateForFunctionPointer<T>(ptr) : null;

        private static string ReadNullTerminated(byte* ptr, int maxLen)
        {
            var len = 0;
            while (len < maxLen && ptr[len] != 0) len++;
            return Encoding.UTF8.GetString(ptr, len).Trim();
        }

        public void Dispose()
        {
            if (initialized && shutdown is not null)
            {
                try { _ = shutdown(); } catch { }
            }
            initialized = false;
            if (handle != IntPtr.Zero)
            {
                NativeLibrary.Free(handle);
                handle = IntPtr.Zero;
            }
        }
    }

    // ─── nvidia-smi Fallback ────────────────────────────────────────────────

    private static async Task<(List<GpuDeviceInfo> Devices, List<GpuProcessUsage> Processes)?> TryNvidiaSmiAsync(CancellationToken ct)
    {
        if (NvidiaSmiPath() is not { } smi) return null;
        try
        {
            var gpuText = await RunCommandAsync(smi,
                ["--query-gpu=index,name,uuid,memory.total,memory.used,memory.free,temperature.gpu,utilization.gpu", "--format=csv,noheader,nounits"], ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(gpuText)) return null;

            var devices = new List<GpuDeviceInfo>();
            var uuidToIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawLine in gpuText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var cols = rawLine.Split(',', StringSplitOptions.TrimEntries);
                if (cols.Length < 6) continue;
                if (!int.TryParse(cols[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx)) continue;
                var name = cols[1];
                var uuid = cols[2];
                if (!TryParseMiB(cols[3], out var total) || !TryParseMiB(cols[4], out var used) || !TryParseMiB(cols[5], out var free)) continue;
                int? temp = cols.Length > 6 && int.TryParse(cols[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : null;
                int? util = cols.Length > 7 && int.TryParse(cols[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out var u) ? u : null;
                devices.Add(new GpuDeviceInfo(idx, name, "nvidia", uuid, total, used, free, temp, util));
                if (uuid.Length > 0) uuidToIndex[uuid] = idx;
            }
            if (devices.Count == 0) return null;

            var procs = new List<GpuProcessUsage>();
            var procText = await RunCommandAsync(smi,
                ["--query-compute-apps=pid,gpu_uuid,used_gpu_memory,process_name", "--format=csv,noheader,nounits"], ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(procText))
            {
                foreach (var rawLine in procText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var cols = rawLine.Split(',', StringSplitOptions.TrimEntries);
                    if (cols.Length < 3) continue;
                    if (!int.TryParse(cols[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)) continue;
                    if (!TryParseMiB(cols[2], out var mem)) continue;
                    var gpuIdx = uuidToIndex.TryGetValue(cols[1], out var foundIdx) ? foundIdx : 0;
                    procs.Add(new GpuProcessUsage(pid, gpuIdx, mem, cols.Length > 3 ? cols[3] : null));
                }
            }
            return (devices, procs);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>nvidia-smi from the driver's own folders only (security review 2026-12-17, follow-up): a bare name is searched for in the
    /// current folder and on PATH, where a planted one would run on every status read.</summary>
    internal static string? NvidiaSmiPath()
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
               Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe")]
            : ["/usr/bin/nvidia-smi", "/usr/local/bin/nvidia-smi", "/usr/lib/wsl/lib/nvidia-smi"];
        return candidates.FirstOrDefault(File.Exists);
    }

    private static bool TryParseMiB(string text, out long mib)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) && d >= 0)
        {
            mib = (long)Math.Round(d);
            return true;
        }
        mib = 0;
        return false;
    }

    private static async Task<string?> RunCommandAsync(string exe, string[] args, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(4));
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi);
        if (process is null) return null;
        var stdout = await process.StandardOutput.ReadToEndAsync(cts.Token).ConfigureAwait(false);
        await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        return process.ExitCode == 0 ? stdout : null;
    }

    // ─── Windows DXGI Fallback (AMD / Intel GPUs) ───────────────────────────

    private static unsafe class DxgiProbe
    {
        private static readonly Guid IidFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
        private static readonly Guid IidAdapter3 = new("645967A4-1392-4310-A798-8053CE3E93FD");

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DxgiAdapterDesc1
        {
            public fixed char Description[128];
            public uint VendorId;
            public uint DeviceId;
            public uint SubSysId;
            public uint Revision;
            public nuint DedicatedVideoMemory;
            public nuint DedicatedSystemMemory;
            public nuint SharedSystemMemory;
            public long AdapterLuid;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DxgiQueryVideoMemoryInfo
        {
            public ulong Budget;
            public ulong CurrentUsage;
            public ulong AvailableForReservation;
            public ulong CurrentReservation;
        }

        [DllImport("dxgi.dll", ExactSpelling = true)]
        private static extern int CreateDXGIFactory1(in Guid riid, out IntPtr ppFactory);

        public static bool TryRead(out List<GpuDeviceInfo> devices)
        {
            devices = [];
            IntPtr factory = IntPtr.Zero;
            try
            {
                if (CreateDXGIFactory1(in IidFactory1, out factory) < 0 || factory == IntPtr.Zero) return false;
                var vtable = *(IntPtr**)factory;
                var enumAdapters1 = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)vtable[12];
                const ulong MiB = 1024UL * 1024UL;
                var gpuIdx = 0;

                for (uint i = 0; ; i++)
                {
                    if (enumAdapters1(factory, i, out var adapter1) < 0 || adapter1 == IntPtr.Zero) break;
                    try
                    {
                        var avt = *(IntPtr**)adapter1;
                        var getDesc1 = (delegate* unmanaged[Stdcall]<IntPtr, out DxgiAdapterDesc1, int>)avt[10];
                        if (getDesc1(adapter1, out var desc) < 0) continue;
                        // Skip software renderer (DXGI_ADAPTER_FLAG_SOFTWARE = 2) or zero dedicated VRAM adapters.
                        if ((desc.Flags & 2u) != 0 || desc.DedicatedVideoMemory == 0) continue;

                        var totalMiB = (long)((ulong)desc.DedicatedVideoMemory / MiB);
                        long usedMiB = 0;
                        long freeMiB = totalMiB;

                        var qi = (delegate* unmanaged[Stdcall]<IntPtr, in Guid, out IntPtr, int>)avt[0];
                        if (qi(adapter1, in IidAdapter3, out var adapter3) >= 0 && adapter3 != IntPtr.Zero)
                        {
                            try
                            {
                                var a3vt = *(IntPtr**)adapter3;
                                var queryMem = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, out DxgiQueryVideoMemoryInfo, int>)a3vt[14];
                                if (queryMem(adapter3, 0, 0, out var info) >= 0)
                                {
                                    var budgetMiB = (long)(info.Budget / MiB);
                                    if (budgetMiB > 0) totalMiB = Math.Max(totalMiB, budgetMiB);
                                    usedMiB = (long)(info.CurrentUsage / MiB);
                                    freeMiB = Math.Max(0, totalMiB - usedMiB);
                                }
                            }
                            finally { Marshal.Release(adapter3); }
                        }

                        var name = new string(desc.Description).TrimEnd('\0').Trim();
                        var vendor = desc.VendorId switch
                        {
                            0x10DE => "nvidia",
                            0x1002 => "amd",
                            0x8086 => "intel",
                            _ => "other",
                        };
                        devices.Add(new GpuDeviceInfo(gpuIdx++, name, vendor, null, totalMiB, usedMiB, freeMiB));
                    }
                    finally { Marshal.Release(adapter1); }
                }
                return devices.Count > 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (factory != IntPtr.Zero) Marshal.Release(factory);
            }
        }
    }

    // ─── System RAM Readout ─────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    internal static (long TotalMiB, long AvailableMiB) ReadSystemRamMiB()
    {
        const ulong MiB = 1024UL * 1024UL;
        if (OperatingSystem.IsWindows())
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref status))
                return ((long)(status.TotalPhys / MiB), (long)(status.AvailPhys / MiB));
        }
        var total = (long)((ulong)GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / MiB);
        return (total, total / 2);
    }
}

/// <summary>Deterministic fake GPU monitor driven by PISHARP_DESKTOP_LLAMA_FAKE for unit and host integration tests.</summary>
internal sealed class FakeGpuMonitor : IGpuMonitor
{
    private readonly Lock gate = new();
    private readonly List<GpuDeviceInfo> baseDevices;
    private readonly long totalRamMiB;
    private readonly long availRamMiB;
    private readonly Dictionary<int, (int GpuIndex, long UsedMiB)> allocatedByPid = [];

    public FakeGpuMonitor(string configPath)
    {
        var doc = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
        baseDevices = [];
        if (doc["gpus"] is JsonArray gpus)
        {
            foreach (var node in gpus.OfType<JsonObject>())
            {
                var idx = node["index"]?.GetValue<int>() ?? baseDevices.Count;
                var name = node["name"]?.GetValue<string>() ?? $"Fake GPU {idx}";
                var vendor = node["vendor"]?.GetValue<string>() ?? "nvidia";
                var total = node["totalMiB"]?.GetValue<long>() ?? 24576;
                var used = node["usedMiB"]?.GetValue<long>() ?? 2048;
                baseDevices.Add(new GpuDeviceInfo(idx, name, vendor, $"FAKE-GPU-{idx}", total, used, Math.Max(0, total - used)));
            }
        }
        totalRamMiB = doc["totalRamMiB"]?.GetValue<long>() ?? 65536;
        availRamMiB = doc["availableRamMiB"]?.GetValue<long>() ?? 32768;
    }

    public void Allocate(int pid, int gpuIndex, long usedMiB)
    {
        lock (gate) allocatedByPid[pid] = (gpuIndex, usedMiB);
    }

    public void Release(int pid)
    {
        lock (gate) allocatedByPid.Remove(pid);
    }

    public Task<GpuSnapshot> SnapshotAsync(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            var devices = baseDevices.Select(dev =>
            {
                var extra = allocatedByPid.Values.Where(v => v.GpuIndex == dev.Index).Sum(v => v.UsedMiB);
                var used = Math.Min(dev.TotalMiB, dev.UsedMiB + extra);
                return dev with { UsedMiB = used, FreeMiB = Math.Max(0, dev.TotalMiB - used) };
            }).ToList();
            var procs = allocatedByPid.Select(pair => new GpuProcessUsage(pair.Key, pair.Value.GpuIndex, pair.Value.UsedMiB, "fake-llama-server")).ToList();
            return Task.FromResult(new GpuSnapshot("fake", devices.Count > 0, devices, procs, totalRamMiB, availRamMiB, DateTimeOffset.UtcNow));
        }
    }

    public void Dispose() { }
}
