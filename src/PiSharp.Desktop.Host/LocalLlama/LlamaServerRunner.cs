// Managed llama-server child process runner (with Windows Job Object crash cleanup, safe ArgumentList construction,
// /health readiness polling, bounded ring-buffer logs) plus FakeLlamaServerRunner for PISHARP_DESKTOP_LLAMA_FAKE tests.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace PiSharp.Desktop.Host.LocalLlama;

/// <summary>One running llama-server instance serving a single local GGUF model on loopback.</summary>
internal interface ILlamaServerInstance : IAsyncDisposable
{
    int Pid { get; }
    int Port { get; }
    string ApiKey { get; }
    Uri BaseUrl { get; }
    bool IsRunning { get; }
    event Action<int?>? Exited;
    IReadOnlyList<string> RecentLogs();
    Task StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>Starts and probes llama-server binaries (real process pool or fake test server).</summary>
internal interface ILlamaServerRunner : IDisposable
{
    Task<LocalLlamaBinaryInfo> ProbeBinaryAsync(string? configuredPath, CancellationToken cancellationToken = default);
    Task<ILlamaServerInstance> StartAsync(LocalLlamaModelConfig config, LocalLlamaGlobalSettings settings, int? targetGpuIndex,
        long estimatedVramMiB, Action<string> onProgress, CancellationToken cancellationToken = default);
}

/// <summary>Production runner launching isolated llama-server.exe child processes bound to a Windows Job Object.</summary>
internal sealed class LlamaServerProcessRunner : ILlamaServerRunner
{
    private readonly WindowsJobObject? job = OperatingSystem.IsWindows() ? WindowsJobObject.TryCreate() : null;
    private readonly HttpClient healthHttp = new() { Timeout = TimeSpan.FromSeconds(3) };

    public async Task<LocalLlamaBinaryInfo> ProbeBinaryAsync(string? configuredPath, CancellationToken cancellationToken = default)
    {
        var resolved = ResolveBinaryPath(configuredPath);
        if (resolved is null)
        {
            // A llama-server found on PATH or in a standard folder is only offered: it runs once the user picks it.
            var detected = DetectBinaryPath();
            var error = !string.IsNullOrWhiteSpace(configuredPath)
                ? $"llama-server was not found at {configuredPath.Trim()}. Pick it again: the path must be a full path to the file."
                : detected is not null
                    ? $"Found llama-server at {detected}. Choose it to use it: PiSharp only runs a llama-server you picked."
                    : "Pick llama-server.exe in Engine settings. PiSharp only runs a llama-server you picked.";
            return new LocalLlamaBinaryInfo(false, null, null, error, detected);
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(4));
            var psi = new ProcessStartInfo(resolved)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--version");
            using var proc = Process.Start(psi);
            if (proc is null) return new LocalLlamaBinaryInfo(true, resolved, null, null);
            var stdout = await proc.StandardOutput.ReadToEndAsync(cts.Token).ConfigureAwait(false);
            var stderr = await proc.StandardError.ReadToEndAsync(cts.Token).ConfigureAwait(false);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            var versionLine = (stdout + "\n" + stderr)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(line => line.Contains("version", StringComparison.OrdinalIgnoreCase) || line.Contains("build", StringComparison.OrdinalIgnoreCase))
                ?? (stdout + "\n" + stderr).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            return new LocalLlamaBinaryInfo(true, resolved, versionLine, null);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new LocalLlamaBinaryInfo(true, resolved, null, error.Message);
        }
    }

    public async Task<ILlamaServerInstance> StartAsync(LocalLlamaModelConfig config, LocalLlamaGlobalSettings settings, int? targetGpuIndex,
        long estimatedVramMiB, Action<string> onProgress, CancellationToken cancellationToken = default)
    {
        var binary = ResolveBinaryPath(settings.ServerBinaryPath)
            ?? throw new InvalidOperationException(DetectBinaryPath() is { } detected
                ? $"Choose llama-server in Settings › Local models first (found {detected}). PiSharp only runs a llama-server you picked."
                : "Pick llama-server.exe in Settings › Local models first. PiSharp only runs a llama-server you picked.");
        if (!File.Exists(config.ModelPath))
            throw new FileNotFoundException($"GGUF model file not found: {config.ModelPath}", config.ModelPath);

        var port = AllocateLoopbackPort();
        var apiKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var args = BuildArguments(config, port, apiKey);

        var psi = new ProcessStartInfo(binary)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(binary) ?? Environment.CurrentDirectory,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        onProgress($"Starting llama-server on port {port}…");
        var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start llama-server process.");
        job?.Assign(process);

        var instance = new ProcessLlamaInstance(process, port, apiKey);
        try
        {
            await WaitForHealthyAsync(instance, settings.StartupTimeoutSeconds, onProgress, cancellationToken).ConfigureAwait(false);
            return instance;
        }
        catch
        {
            await instance.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static List<string> BuildArguments(LocalLlamaModelConfig config, int port, string apiKey)
    {
        var args = new List<string>
        {
            "--host", "127.0.0.1",
            "--port", port.ToString(CultureInfo.InvariantCulture),
            "--api-key", apiKey,
            "-m", config.ModelPath,
            "-c", Math.Max(512, config.ContextSize).ToString(CultureInfo.InvariantCulture),
            "-ngl", config.GpuLayers < 0 ? "999" : config.GpuLayers.ToString(CultureInfo.InvariantCulture),
            "-np", Math.Max(1, config.ParallelSlots).ToString(CultureInfo.InvariantCulture),
            "-b", Math.Max(64, config.BatchSize).ToString(CultureInfo.InvariantCulture),
            "-ub", Math.Max(64, config.UbatchSize).ToString(CultureInfo.InvariantCulture),
            "--alias", config.Id,
        };

        if (!string.IsNullOrWhiteSpace(config.MmprojPath))
        {
            args.Add("--mmproj");
            args.Add(config.MmprojPath.Trim());
        }

        if (config.FlashAttention is "on" or "off" or "auto")
        {
            args.Add("--flash-attn");
            args.Add(config.FlashAttention);
        }

        if (!string.IsNullOrWhiteSpace(config.KvCacheTypeK) && !config.KvCacheTypeK.Equals("f16", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("-ctk");
            args.Add(config.KvCacheTypeK.Trim());
        }
        if (!string.IsNullOrWhiteSpace(config.KvCacheTypeV) && !config.KvCacheTypeV.Equals("f16", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("-ctv");
            args.Add(config.KvCacheTypeV.Trim());
        }

        if (config.Threads > 0)
        {
            args.Add("-t");
            args.Add(config.Threads.ToString(CultureInfo.InvariantCulture));
        }

        if (int.TryParse(config.GpuDevice, NumberStyles.Integer, CultureInfo.InvariantCulture, out var gpuIdx))
        {
            args.Add("--split-mode");
            args.Add("none");
            args.Add("--main-gpu");
            args.Add(gpuIdx.ToString(CultureInfo.InvariantCulture));
        }
        else if (config.GpuDevice == "split-layer")
        {
            args.Add("--split-mode");
            args.Add("layer");
        }
        else if (config.GpuDevice == "split-row")
        {
            args.Add("--split-mode");
            args.Add("row");
        }

        if (!string.IsNullOrWhiteSpace(config.TensorSplit))
        {
            args.Add("--tensor-split");
            args.Add(config.TensorSplit.Trim());
        }

        if (config.Jinja) args.Add("--jinja");
        if (config.ReasoningFormat is "deepseek" or "none")
        {
            args.Add("--reasoning-format");
            args.Add(config.ReasoningFormat);
        }
        if (!string.IsNullOrWhiteSpace(config.ChatTemplate))
        {
            args.Add("--chat-template");
            args.Add(config.ChatTemplate.Trim());
        }
        if (config.Mlock) args.Add("--mlock");
        if (config.NoMmap) args.Add("--no-mmap");

        if (!string.IsNullOrWhiteSpace(config.ExtraArgs))
            args.AddRange(SplitArgs(config.ExtraArgs));

        return args;
    }

    internal static IReadOnlyList<string> SplitArgs(string text)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        char quoteChar = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == quoteChar) inQuotes = false;
                else current.Append(c);
            }
            else if (c is '"' or '\'')
            {
                inQuotes = true;
                quoteChar = c;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0) { result.Add(current.ToString()); current.Clear(); }
            }
            else
            {
                current.Append(c);
            }
        }
        if (current.Length > 0) result.Add(current.ToString());
        return result;
    }

    private async Task WaitForHealthyAsync(ProcessLlamaInstance instance, int timeoutSeconds, Action<string> onProgress, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(timeoutSeconds, 10, 600));
        var healthUri = new Uri($"http://127.0.0.1:{instance.Port}/health");
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (!instance.IsRunning)
            {
                var tail = string.Join(" | ", instance.RecentLogs().TakeLast(6));
                throw new InvalidOperationException($"llama-server exited before becoming ready (exit code {instance.ExitCode}).{(tail.Length > 0 ? " " + tail : "")}");
            }
            try
            {
                using var resp = await healthHttp.GetAsync(healthUri, ct).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.OK) return;
                if (resp.StatusCode == HttpStatusCode.ServiceUnavailable)
                    onProgress("Loading model tensors into GPU memory…");
            }
            catch (HttpRequestException) { /* Still binding socket. */ }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { /* Per-probe timeout. */ }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        throw new TimeoutException($"llama-server did not report healthy within {timeoutSeconds}s.");
    }

    /// <summary>The llama-server this host runs: only the full path the user saved in Settings › Local models (the settings route needs
    /// the app session key). Null when none is saved or the file is gone.</summary>
    /// <remarks>Security review 2026-12-17 (follow-up): a blank path used to auto-detect llama-server from PATH and the profile's folders
    /// and run it, for <c>--version</c> on every status read and as the model server. Any program that can write to one of those
    /// folders (an agent among them) could plant one there. <see cref="DetectBinaryPath"/> now only offers what it finds.</remarks>
    public static string? ResolveBinaryPath(string? configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath)) return null;
        var trimmed = configuredPath.Trim().Trim('"');
        return Path.IsPathFullyQualified(trimmed) && File.Exists(trimmed) ? Path.GetFullPath(trimmed) : null;
    }

    /// <summary>A llama-server found on PATH (full folder paths only) or in a standard install folder, offered for the user to pick.
    /// Never run.</summary>
    public static string? DetectBinaryPath()
    {
        var exeName = OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server";
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Path.IsPathFullyQualified(dir)) continue;
            var candidate = Path.Combine(dir, exeName);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        if (OperatingSystem.IsWindows())
        {
            string[] common =
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "llama.cpp", exeName),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "llama.cpp", exeName),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "shims", exeName),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "llama.cpp", exeName),
            ];
            foreach (var candidate in common)
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        return null;
    }

    internal static int AllocateLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public void Dispose()
    {
        healthHttp.Dispose();
        job?.Dispose();
    }

    private sealed class ProcessLlamaInstance : ILlamaServerInstance
    {
        private const int MaxLogLines = 300;
        private readonly Process process;
        private readonly ConcurrentQueue<string> logs = new();
        private int logCount;
        private int disposed;

        public ProcessLlamaInstance(Process process, int port, string apiKey)
        {
            this.process = process;
            Pid = process.Id;
            Port = port;
            ApiKey = apiKey;
            BaseUrl = new Uri($"http://127.0.0.1:{port}/v1");

            process.EnableRaisingEvents = true;
            process.OutputDataReceived += (_, e) => AppendLog(e.Data);
            process.ErrorDataReceived += (_, e) => AppendLog(e.Data);
            process.Exited += (_, _) =>
            {
                int? code = null;
                try { code = process.ExitCode; } catch { }
                ExitCode = code;
                Exited?.Invoke(code);
            };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        public int Pid { get; }
        public int Port { get; }
        public string ApiKey { get; }
        public Uri BaseUrl { get; }
        public int? ExitCode { get; private set; }
        public bool IsRunning { get { try { return !process.HasExited; } catch { return false; } } }
        public event Action<int?>? Exited;

        public IReadOnlyList<string> RecentLogs() => [.. logs];

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            if (!IsRunning) return;
            try
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
            catch { /* Already gone. */ }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            await StopAsync().ConfigureAwait(false);
            process.Dispose();
        }

        private void AppendLog(string? line)
        {
            if (line is null) return;
            logs.Enqueue(line);
            if (Interlocked.Increment(ref logCount) > MaxLogLines)
            {
                logs.TryDequeue(out _);
                Interlocked.Decrement(ref logCount);
            }
        }
    }

    // ─── Windows Job Object (kill child llama-server on host crash/exit) ────

    private sealed class WindowsJobObject : IDisposable
    {
        private const int JobObjectExtendedLimitInformation = 9;
        private const uint JobObjectLimitKillOnJobClose = 0x2000;

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInfo
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(IntPtr hJob, int infoType, ref JobObjectExtendedLimitInfo lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        private IntPtr handle;

        private WindowsJobObject(IntPtr handle) => this.handle = handle;

        public static WindowsJobObject? TryCreate()
        {
            try
            {
                var h = CreateJobObjectW(IntPtr.Zero, null);
                if (h == IntPtr.Zero) return null;
                var info = new JobObjectExtendedLimitInfo
                {
                    BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = JobObjectLimitKillOnJobClose },
                };
                if (!SetInformationJobObject(h, JobObjectExtendedLimitInformation, ref info, (uint)Marshal.SizeOf<JobObjectExtendedLimitInfo>()))
                {
                    CloseHandle(h);
                    return null;
                }
                return new WindowsJobObject(h);
            }
            catch { return null; }
        }

        public void Assign(Process process)
        {
            if (handle == IntPtr.Zero) return;
            try { _ = AssignProcessToJobObject(handle, process.Handle); } catch { }
        }

        public void Dispose()
        {
            if (handle != IntPtr.Zero)
            {
                CloseHandle(handle);
                handle = IntPtr.Zero;
            }
        }
    }
}

/// <summary>In-process fake llama-server runner used when PISHARP_DESKTOP_LLAMA_FAKE is set: allocates fake GPU VRAM and serves /v1/chat/completions.</summary>
internal sealed class FakeLlamaServerRunner(FakeGpuMonitor gpu) : ILlamaServerRunner
{
    private int nextPid = 90_000;

    public Task<LocalLlamaBinaryInfo> ProbeBinaryAsync(string? configuredPath, CancellationToken cancellationToken = default) =>
        Task.FromResult(new LocalLlamaBinaryInfo(true, string.IsNullOrWhiteSpace(configuredPath) ? "fake-llama-server.exe" : configuredPath, "fake-llama-server b9999", null));

    public async Task<ILlamaServerInstance> StartAsync(LocalLlamaModelConfig config, LocalLlamaGlobalSettings settings, int? targetGpuIndex,
        long estimatedVramMiB, Action<string> onProgress, CancellationToken cancellationToken = default)
    {
        onProgress($"Starting fake llama-server for {config.Id}…");
        var pid = Interlocked.Increment(ref nextPid);
        var apiKey = "fake-llama-key-" + pid.ToString(CultureInfo.InvariantCulture);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
        app.MapPost("/v1/chat/completions", async (HttpContext http) =>
        {
            http.Response.ContentType = "text/event-stream";
            var idJson = System.Text.Json.JsonSerializer.Serialize(config.Id);
            var replyJson = System.Text.Json.JsonSerializer.Serialize("Hello from fake " + config.Id);
            var chunk =
                "data: {\"id\":\"cmpl-fake\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":" + idJson +
                ",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":" + replyJson + "},\"finish_reason\":null}]}\n\n" +
                "data: {\"id\":\"cmpl-fake\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":" + idJson +
                ",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":6,\"total_tokens\":16}}\n\n" +
                "data: [DONE]\n\n";
            await http.Response.WriteAsync(chunk, http.RequestAborted).ConfigureAwait(false);
        });
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        var uri = new Uri(app.Urls.First());
        if (config.GpuLayers != 0 && estimatedVramMiB > 0)
            gpu.Allocate(pid, targetGpuIndex ?? 0, estimatedVramMiB);

        return new FakeLlamaInstance(app, gpu, pid, uri.Port, apiKey, config.Id, estimatedVramMiB);
    }

    public void Dispose() { }

    private sealed class FakeLlamaInstance(WebApplication app, FakeGpuMonitor gpu, int pid, int port, string apiKey, string modelId, long vramMiB)
        : ILlamaServerInstance
    {
        private int stopped;
        public int Pid { get; } = pid;
        public int Port { get; } = port;
        public string ApiKey { get; } = apiKey;
        public Uri BaseUrl { get; } = new($"http://127.0.0.1:{port}/v1");
        public bool IsRunning => Volatile.Read(ref stopped) == 0;
        public event Action<int?>? Exited;

        public IReadOnlyList<string> RecentLogs() =>
            [$"[fake] llama-server started for {modelId} on 127.0.0.1:{Port} (PID {Pid}, VRAM {vramMiB} MiB)"];

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref stopped, 1) != 0) return;
            gpu.Release(Pid);
            try { await app.StopAsync(cancellationToken).ConfigureAwait(false); } catch { }
            Exited?.Invoke(0);
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }
}
