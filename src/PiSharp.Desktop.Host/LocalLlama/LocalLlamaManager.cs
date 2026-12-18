// GPU-aware local GGUF model manager: coordinates GGUF inspection, VRAM estimation, multi-model co-residency,
// serialized admission, LRU idle eviction, active-request leasing, self-calibrated PID VRAM tracking, and idle auto-unload.
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace PiSharp.Desktop.Host.LocalLlama;

/// <summary>An active inference lease holding a loaded local llama.cpp model in GPU memory for the duration of a turn.</summary>
internal sealed class LocalLlamaLease : IAsyncDisposable
{
    private readonly Action onRelease;
    private int released;

    internal LocalLlamaLease(LocalLlamaModelConfig config, Uri baseUrl, string apiKey, Action onRelease)
    {
        Config = config;
        BaseUrl = baseUrl;
        ApiKey = apiKey;
        this.onRelease = onRelease;
    }

    public LocalLlamaModelConfig Config { get; }
    public Uri BaseUrl { get; }
    public string ApiKey { get; }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref released, 1) == 0) onRelease();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Outcome of an explicit load request (reports any idle models evicted to make room).</summary>
internal sealed record LocalLlamaLoadResult(LocalLlamaModelStatus Model, IReadOnlyList<string> EvictedModels, GpuSnapshot Gpu);

/// <summary>Manages configured GGUF models, live GPU VRAM budgets, and running llama-server instances.</summary>
internal sealed partial class LocalLlamaManager : IAsyncDisposable
{
    /// <summary>The provider ID used in PiSharp's model catalog for host-managed local GGUF models.</summary>
    public const string ProviderId = "local-llama";
    public const string ProviderDisplayName = "Local llama.cpp (GGUF)";

    private static readonly int[] ContextPresets = [65536, 131072, 262144, 524288, 1048576];

    private readonly LocalLlamaStore store;
    private readonly IGpuMonitor gpu;
    private readonly ILlamaServerRunner runner;
    private readonly ILogger<LocalLlamaManager>? log;
    private readonly SemaphoreSlim admissionGate = new(1, 1);
    private readonly ConcurrentDictionary<string, RuntimeSlot> slots = new(StringComparer.Ordinal);
    private readonly Timer idleTimer;
    private int disposed;

    public LocalLlamaManager(LocalLlamaStore store, IGpuMonitor gpu, ILlamaServerRunner runner, ILogger<LocalLlamaManager>? log = null)
    {
        this.store = store;
        this.gpu = gpu;
        this.runner = runner;
        this.log = log;
        idleTimer = new Timer(_ => _ = SweepIdleAsync(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    /// <summary>Raised whenever runtime state, GPU allocations, or model configs change.</summary>
    public event Action? StateChanged;

    /// <summary>Raised whenever the list of configured models or their catalog properties change.</summary>
    public event Action? CatalogChanged;

    public LocalLlamaDocument Document => store.Current;

    public LocalLlamaModelConfig? FindConfig(string modelId) =>
        store.Current.Models.FirstOrDefault(m => m.Id == modelId);

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex SlugPattern();

    /// <summary>Returns the full snapshot of settings, binary probe, live GPU VRAM, and per-model runtime + fit analysis.</summary>
    public async Task<LocalLlamaSnapshot> SnapshotAsync(CancellationToken cancellationToken = default)
    {
        var doc = store.Current;
        var gpuSnap = await gpu.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        var binary = await runner.ProbeBinaryAsync(doc.Settings.ServerBinaryPath, cancellationToken).ConfigureAwait(false);
        var loaded = LoadedSnapshots(gpuSnap, doc);

        var statuses = doc.Models.Select(config => BuildStatus(config, gpuSnap, loaded, doc.Settings)).ToList();
        return new LocalLlamaSnapshot(doc.Settings, binary, gpuSnap, statuses);
    }

    /// <summary>Inspects a .gguf file header and evaluates live VRAM estimate and GPU fit against current free memory.</summary>
    public async Task<LocalLlamaInspectResult> InspectAsync(string modelPath, string? mmprojPath, LocalLlamaModelConfig? overrides,
        CancellationToken cancellationToken = default)
    {
        var meta = GgufInspector.Inspect(modelPath);
        var suggestedId = GgufInspector.SuggestId(meta.ModelPath);
        var suggestedName = meta.Name;
        var defaultCtx = ChooseDefaultContext(meta.ContextLength);
        var effectiveMmproj = mmprojPath is not null ? (string.IsNullOrWhiteSpace(mmprojPath) ? null : mmprojPath.Trim()) : meta.SuggestedMmprojPath;

        var probeConfig = (overrides ?? new LocalLlamaModelConfig()) with
        {
            Id = string.IsNullOrWhiteSpace(overrides?.Id) ? suggestedId : overrides.Id.Trim(),
            Name = string.IsNullOrWhiteSpace(overrides?.Name) ? suggestedName : overrides.Name.Trim(),
            ModelPath = meta.ModelPath,
            MmprojPath = effectiveMmproj,
            Gguf = meta,
            ContextSize = overrides is { ContextSize: > 0 } ? ClampContext(overrides.ContextSize, meta.ContextLength) : defaultCtx,
            Reasoning = overrides is not null ? overrides.Reasoning : meta.DetectedReasoning,
        };

        var doc = store.Current;
        var gpuSnap = await gpu.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        var loaded = LoadedSnapshots(gpuSnap, doc);
        var estimate = VramEstimator.Estimate(probeConfig);
        var fit = VramEstimator.EvaluateFit(probeConfig, estimate, gpuSnap, loaded, doc.Settings);
        return new LocalLlamaInspectResult(meta, suggestedId, suggestedName, defaultCtx, estimate, fit, gpuSnap);
    }

    /// <summary>Adds or updates a local GGUF model configuration.</summary>
    public async Task<LocalLlamaModelStatus> SaveModelAsync(LocalLlamaModelConfig input, string? originalId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var id = (input.Id ?? "").Trim().ToLowerInvariant();
        if (!SlugPattern().IsMatch(id))
            throw new ArgumentException("Model ID must use lower-case letters, digits, and dashes (1–64 chars, starting with letter or digit).");
        if (string.IsNullOrWhiteSpace(input.ModelPath))
            throw new ArgumentException("Choose a .gguf model file.");
        var fullModelPath = Path.GetFullPath(input.ModelPath.Trim());
        if (!File.Exists(fullModelPath))
            throw new ArgumentException($"Model file does not exist: {fullModelPath}");

        string? fullMmproj = null;
        if (!string.IsNullOrWhiteSpace(input.MmprojPath))
        {
            fullMmproj = Path.GetFullPath(input.MmprojPath.Trim());
            if (!File.Exists(fullMmproj))
                throw new ArgumentException($"Multimodal projector (mmproj) file does not exist: {fullMmproj}");
        }

        var gguf = GgufInspector.Inspect(fullModelPath);
        if (input.ContextSize < 512)
            throw new ArgumentException("Context size must be at least 512 tokens.");
        if (gguf.ContextLength > 0 && input.ContextSize > gguf.ContextLength)
            throw new ArgumentException($"Context size ({input.ContextSize}) exceeds this model's maximum allowed context ({gguf.ContextLength}).");

        var existing = store.Current.Models.FirstOrDefault(m => m.Id == (originalId ?? id));
        if (originalId is null && store.Current.Models.Any(m => m.Id == id) && existing is null)
            throw new ArgumentException($"A local model with ID \"{id}\" already exists.");
        if (originalId is not null && originalId != id && store.Current.Models.Any(m => m.Id == id))
            throw new ArgumentException($"A local model with ID \"{id}\" already exists.");

        var normalized = input with
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(input.Name) ? gguf.Name : input.Name.Trim(),
            ModelPath = fullModelPath,
            MmprojPath = fullMmproj,
            Gguf = gguf,
            ParallelSlots = Math.Clamp(input.ParallelSlots <= 0 ? 1 : input.ParallelSlots, 1, 16),
            BatchSize = Math.Clamp(input.BatchSize <= 0 ? 2048 : input.BatchSize, 64, 16384),
            UbatchSize = Math.Clamp(input.UbatchSize <= 0 ? 512 : input.UbatchSize, 64, 8192),
            Threads = Math.Max(0, input.Threads),
            FlashAttention = input.FlashAttention is "on" or "off" or "auto" ? input.FlashAttention : "on",
            KvCacheTypeK = string.IsNullOrWhiteSpace(input.KvCacheTypeK) ? "f16" : input.KvCacheTypeK.Trim(),
            KvCacheTypeV = string.IsNullOrWhiteSpace(input.KvCacheTypeV) ? "f16" : input.KvCacheTypeV.Trim(),
            GpuDevice = string.IsNullOrWhiteSpace(input.GpuDevice) ? "auto" : input.GpuDevice.Trim(),
            ReasoningFormat = input.ReasoningFormat is "auto" or "deepseek" or "none" ? input.ReasoningFormat : "auto",
            LastMeasuredVramMiB = existing?.LastMeasuredVramMiB,
            LastMeasuredSettingsHash = existing?.LastMeasuredSettingsHash,
        };
        if (normalized.LastMeasuredSettingsHash != normalized.ComputeSettingsHash())
            normalized = normalized with { LastMeasuredVramMiB = null, LastMeasuredSettingsHash = null };

        // If renamed or launch settings changed on an idle loaded model, unload it so next use applies new settings.
        var priorKey = originalId ?? id;
        if (existing is not null && (priorKey != id || existing.ComputeSettingsHash() != normalized.ComputeSettingsHash()) &&
            slots.TryGetValue(priorKey, out var oldSlot) && oldSlot.Instance is not null && oldSlot.ActiveRequests == 0)
        {
            await UnloadModelAsync(priorKey, force: false, cancellationToken).ConfigureAwait(false);
        }

        store.Update(doc =>
        {
            var list = new List<LocalLlamaModelConfig>(doc.Models);
            var idx = list.FindIndex(m => m.Id == priorKey);
            if (idx >= 0) list[idx] = normalized;
            else list.Add(normalized);
            return doc with { Models = list };
        });

        CatalogChanged?.Invoke();
        StateChanged?.Invoke();

        var snap = await SnapshotAsync(cancellationToken).ConfigureAwait(false);
        return snap.Models.First(m => m.Config.Id == id);
    }

    /// <summary>Updates global settings (binary path, eviction policy, VRAM reserve, idle unload timeout).</summary>
    public async Task<LocalLlamaGlobalSettings> UpdateSettingsAsync(LocalLlamaGlobalSettings next, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (next.EvictionPolicy is not (LocalLlamaGlobalSettings.EvictAutoIdle or LocalLlamaGlobalSettings.EvictNever))
            throw new ArgumentException($"EvictionPolicy must be {LocalLlamaGlobalSettings.EvictAutoIdle} or {LocalLlamaGlobalSettings.EvictNever}.");
        // The host runs only this path, so it is a full path: a relative one would resolve against the host's current folder.
        var binaryPath = next.ServerBinaryPath?.Trim().Trim('"') ?? "";
        if (binaryPath.Length > 0 && !Path.IsPathFullyQualified(binaryPath))
            throw new ArgumentException("serverBinaryPath must be a full path to llama-server, or blank.");
        var sanitized = next with
        {
            ServerBinaryPath = binaryPath,
            VramReserveMiB = Math.Clamp(next.VramReserveMiB, 0, 65536),
            IdleUnloadMinutes = Math.Clamp(next.IdleUnloadMinutes, 0, 1440),
            StartupTimeoutSeconds = Math.Clamp(next.StartupTimeoutSeconds <= 0 ? 120 : next.StartupTimeoutSeconds, 10, 600),
        };
        store.Update(doc => doc with { Settings = sanitized });
        StateChanged?.Invoke();
        await Task.CompletedTask.ConfigureAwait(false);
        return sanitized;
    }

    /// <summary>Toggles whether a configured model is pinned against auto-eviction.</summary>
    public LocalLlamaModelConfig SetPinned(string id, bool pinned)
    {
        LocalLlamaModelConfig? updated = null;
        store.Update(doc =>
        {
            var list = new List<LocalLlamaModelConfig>(doc.Models);
            var idx = list.FindIndex(m => m.Id == id);
            if (idx < 0) throw new KeyNotFoundException($"No local GGUF model \"{id}\".");
            updated = list[idx] with { Pinned = pinned };
            list[idx] = updated;
            return doc with { Models = list };
        });
        StateChanged?.Invoke();
        return updated!;
    }

    /// <summary>Stops (if loaded) and deletes a local model configuration.</summary>
    public async Task RemoveModelAsync(string id, CancellationToken cancellationToken = default)
    {
        if (FindConfig(id) is null) throw new KeyNotFoundException($"No local GGUF model \"{id}\".");
        await UnloadModelAsync(id, force: true, cancellationToken).ConfigureAwait(false);
        slots.TryRemove(id, out _);
        store.Update(doc => doc with { Models = doc.Models.Where(m => m.Id != id).ToList() });
        CatalogChanged?.Invoke();
        StateChanged?.Invoke();
    }

    /// <summary>Explicitly loads a configured GGUF model with GPU memory checks and optional idle LRU eviction.</summary>
    public async Task<LocalLlamaLoadResult> LoadModelAsync(string id, bool? forceEvict = null, CancellationToken cancellationToken = default)
    {
        var (_, evicted) = await EnsureLoadedInternalAsync(id, acquireLease: false, forceEvict, cancellationToken).ConfigureAwait(false);
        var snap = await SnapshotAsync(cancellationToken).ConfigureAwait(false);
        var model = snap.Models.First(m => m.Config.Id == id);
        return new LocalLlamaLoadResult(model, evicted, snap.Gpu);
    }

    /// <summary>Ensures <paramref name="id"/> is loaded (evicting idle models if needed &amp; permitted) and holds an active lease.</summary>
    public async Task<LocalLlamaLease> AcquireLeaseAsync(string id, CancellationToken cancellationToken = default)
    {
        var (lease, _) = await EnsureLoadedInternalAsync(id, acquireLease: true, forceEvict: null, cancellationToken).ConfigureAwait(false);
        return lease!;
    }

    /// <summary>Unloads a loaded local model, freeing its GPU VRAM.</summary>
    public async Task<bool> UnloadModelAsync(string id, bool force = false, CancellationToken cancellationToken = default)
    {
        await admissionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!slots.TryGetValue(id, out var slot) || slot.Instance is null) return false;
            if (slot.ActiveRequests > 0 && !force)
                throw new InvalidOperationException($"Model \"{id}\" is currently serving {slot.ActiveRequests} active request(s). Wait for it to finish or pass force: true.");
            await StopSlotLockedAsync(slot, cancellationToken).ConfigureAwait(false);
            InvalidateGpuCache();
            StateChanged?.Invoke();
            return true;
        }
        finally
        {
            admissionGate.Release();
        }
    }

    /// <summary>Unloads all currently loaded idle, non-pinned models to reclaim GPU memory.</summary>
    public async Task<IReadOnlyList<string>> UnloadIdleModelsAsync(CancellationToken cancellationToken = default)
    {
        await admissionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var doc = store.Current;
            var unloaded = new List<string>();
            foreach (var (id, slot) in slots)
            {
                if (slot.Instance is null || slot.ActiveRequests > 0) continue;
                var cfg = doc.Models.FirstOrDefault(m => m.Id == id);
                if (cfg?.Pinned == true) continue;
                await StopSlotLockedAsync(slot, cancellationToken).ConfigureAwait(false);
                unloaded.Add(id);
            }
            if (unloaded.Count > 0)
            {
                InvalidateGpuCache();
                StateChanged?.Invoke();
            }
            return unloaded;
        }
        finally
        {
            admissionGate.Release();
        }
    }

    /// <summary>Recent stdout/stderr log lines for a model's llama-server process.</summary>
    public IReadOnlyList<string> Logs(string id) =>
        slots.TryGetValue(id, out var slot) ? slot.RecentLogs() : [];

    // ─── Core Serialized Admission & Eviction Engine ────────────────────────

    private async Task<(LocalLlamaLease? Lease, IReadOnlyList<string> Evicted)> EnsureLoadedInternalAsync(
        string id, bool acquireLease, bool? forceEvict, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        await admissionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var doc = store.Current;
            var config = doc.Models.FirstOrDefault(m => m.Id == id)
                ?? throw new KeyNotFoundException($"Local GGUF model \"{id}\" is not configured.");
            var slot = slots.GetOrAdd(id, static key => new RuntimeSlot(key));

            // Fast path: already loaded and running.
            if (slot.Instance is { IsRunning: true } running)
            {
                slot.LastUsedAt = DateTimeOffset.UtcNow;
                LocalLlamaLease? fastLease = acquireLease ? CreateLease(config, running, slot) : null;
                StateChanged?.Invoke();
                return (fastLease, []);
            }

            InvalidateGpuCache();
            var gpuSnap = await gpu.SnapshotAsync(cancellationToken).ConfigureAwait(false);
            var estimate = VramEstimator.Estimate(config);
            var loaded = LoadedSnapshots(gpuSnap, doc);
            var fit = VramEstimator.EvaluateFit(config, estimate, gpuSnap, loaded, doc.Settings);
            var evicted = new List<string>();

            var allowEvict = forceEvict ?? (doc.Settings.EvictionPolicy == LocalLlamaGlobalSettings.EvictAutoIdle);
            if (fit.Status == "fits_with_eviction")
            {
                if (!allowEvict)
                {
                    throw new InsufficientVramException(id, fit,
                        $"Cannot load \"{config.Name}\" without unloading idle model(s) ({string.Join(", ", fit.WouldEvict)}), and auto-eviction is disabled. Unload a model or enable auto-evict-idle.");
                }

                foreach (var victimId in fit.WouldEvict)
                {
                    if (!slots.TryGetValue(victimId, out var victimSlot) || victimSlot.Instance is null) continue;
                    log?.LogInformation("Evicting idle local llama model {Victim} to free GPU VRAM for {Requested}.", victimId, id);
                    await StopSlotLockedAsync(victimSlot, cancellationToken).ConfigureAwait(false);
                    evicted.Add(victimId);
                }

                // Wait briefly for CUDA/driver VRAM reclamation to reflect in GPU snapshot.
                gpuSnap = await WaitForVramReclaimAsync(config, estimate, doc.Settings, cancellationToken).ConfigureAwait(false);
                loaded = LoadedSnapshots(gpuSnap, doc);
                fit = VramEstimator.EvaluateFit(config, estimate, gpuSnap, loaded, doc.Settings);
            }

            if (fit.Status is not ("fits" or "loaded"))
                throw new InsufficientVramException(id, fit, fit.Reason);

            var (_, _, targetGpu) = VramEstimator.TargetPoolMemory(config, gpuSnap);
            var freeBefore = gpuSnap.FreeVramMiB;
            slot.State = "loading";
            slot.Progress = "Starting llama-server…";
            slot.Error = null;
            StateChanged?.Invoke();

            ILlamaServerInstance instance;
            try
            {
                instance = await runner.StartAsync(config, doc.Settings, targetGpu, estimate.TotalMiB, progress =>
                {
                    slot.Progress = progress;
                    StateChanged?.Invoke();
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                slot.State = "failed";
                slot.Progress = null;
                slot.Error = error.Message;
                StateChanged?.Invoke();
                throw;
            }

            slot.Attach(instance, targetGpu, estimate.TotalMiB, () =>
            {
                InvalidateGpuCache();
                StateChanged?.Invoke();
            });

            // Self-calibrate actual VRAM from per-PID GPU telemetry (or GPU free delta).
            InvalidateGpuCache();
            var afterSnap = await gpu.SnapshotAsync(cancellationToken).ConfigureAwait(false);
            var measured = afterSnap.ProcessVramMiB(instance.Pid);
            if (measured is null && !estimate.CpuOnly && freeBefore > afterSnap.FreeVramMiB)
            {
                var delta = freeBefore - afterSnap.FreeVramMiB;
                if (delta > 256) measured = delta;
            }
            if (measured is { } actual and > 0)
            {
                slot.ActualVramMiB = actual;
                RecordMeasuredVram(id, actual, config.ComputeSettingsHash());
            }

            var activeLease = acquireLease ? CreateLease(config, instance, slot) : null;
            StateChanged?.Invoke();
            return (activeLease, evicted);
        }
        finally
        {
            admissionGate.Release();
        }
    }

    private LocalLlamaLease CreateLease(LocalLlamaModelConfig config, ILlamaServerInstance instance, RuntimeSlot slot)
    {
        Interlocked.Increment(ref slot.ActiveRequestsCount);
        slot.LastUsedAt = DateTimeOffset.UtcNow;
        return new LocalLlamaLease(config, instance.BaseUrl, instance.ApiKey, () =>
        {
            Interlocked.Decrement(ref slot.ActiveRequestsCount);
            slot.LastUsedAt = DateTimeOffset.UtcNow;
            StateChanged?.Invoke();
        });
    }

    private async Task<GpuSnapshot> WaitForVramReclaimAsync(LocalLlamaModelConfig config, VramEstimate estimate,
        LocalLlamaGlobalSettings settings, CancellationToken ct)
    {
        for (var i = 0; i < 20; i++)
        {
            InvalidateGpuCache();
            var snap = await gpu.SnapshotAsync(ct).ConfigureAwait(false);
            var (free, _, _) = VramEstimator.TargetPoolMemory(config, snap);
            if (free - settings.VramReserveMiB >= estimate.TotalMiB) return snap;
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        InvalidateGpuCache();
        return await gpu.SnapshotAsync(ct).ConfigureAwait(false);
    }

    private static async Task StopSlotLockedAsync(RuntimeSlot slot, CancellationToken ct)
    {
        slot.State = "unloading";
        var instance = slot.Detach();
        if (instance is not null)
        {
            slot.SnapshotLogs(instance.RecentLogs());
            await instance.DisposeAsync().ConfigureAwait(false);
        }
        slot.State = "unloaded";
        slot.Progress = null;
        slot.ActualVramMiB = null;
    }

    private void RecordMeasuredVram(string id, long actualMiB, string settingsHash)
    {
        try
        {
            store.Update(doc =>
            {
                var list = new List<LocalLlamaModelConfig>(doc.Models);
                var idx = list.FindIndex(m => m.Id == id);
                if (idx < 0) return doc;
                list[idx] = list[idx] with { LastMeasuredVramMiB = actualMiB, LastMeasuredSettingsHash = settingsHash };
                return doc with { Models = list };
            });
        }
        catch { /* Best-effort calibration persistence. */ }
    }

    private List<LoadedModelSnapshot> LoadedSnapshots(GpuSnapshot gpuSnap, LocalLlamaDocument doc)
    {
        var list = new List<LoadedModelSnapshot>();
        foreach (var (id, slot) in slots)
        {
            if (slot.Instance is not { IsRunning: true } running) continue;
            var cfg = doc.Models.FirstOrDefault(m => m.Id == id);
            var pidVram = gpuSnap.ProcessVramMiB(running.Pid);
            if (pidVram is { } live and > 0) slot.ActualVramMiB = live;
            var vram = slot.ActualVramMiB ?? slot.EstimatedVramMiB;
            list.Add(new LoadedModelSnapshot(id, vram, slot.GpuIndex, slot.ActiveRequests, cfg?.Pinned == true, slot.LastUsedAt));
        }
        return list;
    }

    private LocalLlamaModelStatus BuildStatus(LocalLlamaModelConfig config, GpuSnapshot gpuSnap,
        IReadOnlyList<LoadedModelSnapshot> loaded, LocalLlamaGlobalSettings settings)
    {
        var estimate = VramEstimator.Estimate(config);
        var fit = VramEstimator.EvaluateFit(config, estimate, gpuSnap, loaded, settings);
        if (!slots.TryGetValue(config.Id, out var slot))
            return new LocalLlamaModelStatus(config, LocalLlamaRuntimeState.Unloaded, estimate, fit);

        var running = slot.Instance is { IsRunning: true } ? slot.Instance : null;
        var state = running is not null ? "loaded" : slot.State == "loaded" ? "unloaded" : slot.State;
        var runtime = new LocalLlamaRuntimeState(
            state,
            running?.Pid,
            running?.Port,
            running is not null ? slot.ActualVramMiB ?? slot.EstimatedVramMiB : null,
            slot.ActiveRequests,
            slot.LoadedAt,
            slot.LastUsedAt == default ? null : slot.LastUsedAt,
            slot.Progress,
            slot.Error);
        return new LocalLlamaModelStatus(config, runtime, estimate, fit);
    }

    private async Task SweepIdleAsync()
    {
        if (Volatile.Read(ref disposed) != 0) return;
        var timeoutMinutes = store.Current.Settings.IdleUnloadMinutes;
        if (timeoutMinutes <= 0) return;
        if (!await admissionGate.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            var cutoff = DateTimeOffset.UtcNow.AddMinutes(-timeoutMinutes);
            var doc = store.Current;
            var changed = false;
            foreach (var (id, slot) in slots)
            {
                if (slot.Instance is not { IsRunning: true } || slot.ActiveRequests > 0) continue;
                var cfg = doc.Models.FirstOrDefault(m => m.Id == id);
                if (cfg?.Pinned == true) continue;
                if (slot.LastUsedAt > cutoff) continue;
                log?.LogInformation("Auto-unloading idle local llama model {Model} after {Minutes}m.", id, timeoutMinutes);
                await StopSlotLockedAsync(slot, CancellationToken.None).ConfigureAwait(false);
                changed = true;
            }
            if (changed)
            {
                InvalidateGpuCache();
                StateChanged?.Invoke();
            }
        }
        catch { /* Best effort watchdog. */ }
        finally { admissionGate.Release(); }
    }

    private void InvalidateGpuCache()
    {
        if (gpu is CompositeGpuMonitor composite) composite.InvalidateCache();
    }

    private static int ChooseDefaultContext(int modelMaxContext)
    {
        if (modelMaxContext <= 0) return 65536;
        // Pick the smallest preset >= 64k that fits, or clamp directly to modelMaxContext when smaller than 64k.
        return modelMaxContext < ContextPresets[0] ? modelMaxContext : ContextPresets[0];
    }

    private static int ClampContext(int requested, int modelMaxContext) =>
        modelMaxContext > 0 ? Math.Clamp(requested, 512, modelMaxContext) : Math.Max(512, requested);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await idleTimer.DisposeAsync().ConfigureAwait(false);
        await admissionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var slot in slots.Values)
                await StopSlotLockedAsync(slot, CancellationToken.None).ConfigureAwait(false);
            slots.Clear();
        }
        finally
        {
            admissionGate.Release();
            admissionGate.Dispose();
        }
        runner.Dispose();
        gpu.Dispose();
    }

    private sealed class RuntimeSlot(string id)
    {
        private IReadOnlyList<string> lastLogs = [];
        public string Id { get; } = id;
        public string State { get; set; } = "unloaded";
        public ILlamaServerInstance? Instance { get; private set; }
        public int? GpuIndex { get; private set; }
        public long EstimatedVramMiB { get; private set; }
        public long? ActualVramMiB { get; set; }
        public int ActiveRequestsCount;
        public int ActiveRequests => Volatile.Read(ref ActiveRequestsCount);
        public DateTimeOffset? LoadedAt { get; private set; }
        public DateTimeOffset LastUsedAt { get; set; }
        public string? Progress { get; set; }
        public string? Error { get; set; }

        public void Attach(ILlamaServerInstance instance, int? gpuIndex, long estimatedVramMiB, Action onUnexpectedExit)
        {
            Instance = instance;
            GpuIndex = gpuIndex;
            EstimatedVramMiB = estimatedVramMiB;
            ActualVramMiB = null;
            LoadedAt = DateTimeOffset.UtcNow;
            LastUsedAt = LoadedAt.Value;
            State = "loaded";
            Progress = null;
            Error = null;
            instance.Exited += code =>
            {
                if (!ReferenceEquals(Instance, instance)) return;
                lastLogs = instance.RecentLogs();
                Instance = null;
                ActualVramMiB = null;
                State = code is null or 0 ? "unloaded" : "failed";
                if (code is not (null or 0))
                    Error = $"llama-server exited unexpectedly (code {code}).";
                onUnexpectedExit();
            };
        }

        public ILlamaServerInstance? Detach()
        {
            var prior = Instance;
            Instance = null;
            return prior;
        }

        public void SnapshotLogs(IReadOnlyList<string> lines) => lastLogs = lines;

        public IReadOnlyList<string> RecentLogs() => Instance?.RecentLogs() ?? lastLogs;
    }
}
