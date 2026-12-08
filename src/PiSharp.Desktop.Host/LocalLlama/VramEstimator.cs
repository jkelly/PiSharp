// Pre-load VRAM estimator (weights + mmproj + KV cache + runtime overhead) with self-calibration from measured PID VRAM,
// and GPU admission fit analysis (loaded / fits / fits_with_eviction / busy / insufficient).
using System.Globalization;

namespace PiSharp.Desktop.Host.LocalLlama;

internal static class VramEstimator
{
    private const double MiB = 1024.0 * 1024.0;
    private const long ContextBaselineMiB = 350;

    /// <summary>Estimates GPU VRAM required to load <paramref name="config"/> with its current settings.</summary>
    public static VramEstimate Estimate(LocalLlamaModelConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.GpuLayers == 0)
            return new VramEstimate(0, 0, 0, 0, 0, "estimated", CpuOnly: true);

        var gguf = config.Gguf;
        long totalBytes = gguf?.TotalFileBytes ?? 0;
        if (totalBytes <= 0 && !string.IsNullOrWhiteSpace(config.ModelPath) && File.Exists(config.ModelPath))
        {
            try { totalBytes = new FileInfo(config.ModelPath).Length; } catch (IOException) { }
        }

        var totalLayers = gguf?.EffectiveBlockCount ?? 32;
        var offloadedLayers = config.GpuLayers < 0 ? totalLayers : Math.Min(config.GpuLayers, totalLayers);
        var offloadRatio = totalLayers > 0 ? (double)offloadedLayers / totalLayers : 1.0;

        var weightsMiB = (long)Math.Ceiling((totalBytes / MiB) * offloadRatio);

        long mmprojMiB = 0;
        if (!string.IsNullOrWhiteSpace(config.MmprojPath) && File.Exists(config.MmprojPath))
        {
            try { mmprojMiB = (long)Math.Ceiling(new FileInfo(config.MmprojPath).Length / MiB); } catch (IOException) { }
        }

        // KV cache: layers * n_kv_heads * (key_dim * bytes_k + value_dim * bytes_v) * ctx * parallel_slots
        var nKvHeads = gguf?.EffectiveHeadCountKv ?? 8;
        var keyDim = gguf?.EffectiveHeadDim ?? 128;
        var valDim = gguf?.EffectiveValueDim ?? keyDim;
        var ctx = Math.Max(512, config.ContextSize);
        var slots = Math.Max(1, config.ParallelSlots);
        var bytesK = KvBytesPerElement(config.KvCacheTypeK);
        var bytesV = KvBytesPerElement(config.KvCacheTypeV);
        var kvBytes = (double)offloadedLayers * nKvHeads * (keyDim * bytesK + valDim * bytesV) * ctx * slots;
        var kvMiB = (long)Math.Ceiling(kvBytes / MiB);

        var computeOverheadMiB = ContextBaselineMiB + Math.Max(512L, (long)Math.Ceiling(weightsMiB * 0.08));
        var estimatedTotal = weightsMiB + mmprojMiB + kvMiB + computeOverheadMiB;

        if (config.LastMeasuredVramMiB is { } measured and > 0 &&
            string.Equals(config.LastMeasuredSettingsHash, config.ComputeSettingsHash(), StringComparison.Ordinal))
        {
            return new VramEstimate(weightsMiB, mmprojMiB, kvMiB, computeOverheadMiB, Math.Max(estimatedTotal, measured), "measured", CpuOnly: false);
        }

        return new VramEstimate(weightsMiB, mmprojMiB, kvMiB, computeOverheadMiB, estimatedTotal, "estimated", CpuOnly: false);
    }

    /// <summary>Evaluates whether <paramref name="config"/> can be loaded given the current GPU snapshot and loaded models.</summary>
    public static VramFitAnalysis EvaluateFit(
        LocalLlamaModelConfig config,
        VramEstimate estimate,
        GpuSnapshot gpu,
        IReadOnlyList<LoadedModelSnapshot> loadedModels,
        LocalLlamaGlobalSettings settings)
    {
        if (loadedModels.Any(m => m.Id == config.Id))
        {
            var self = loadedModels.First(m => m.Id == config.Id);
            return new VramFitAnalysis("loaded", self.VramMiB, gpu.FreeVramMiB, settings.VramReserveMiB,
                Math.Max(0, gpu.FreeVramMiB - settings.VramReserveMiB), gpu.TotalVramMiB, [], "Loaded in GPU memory.");
        }

        if (estimate.CpuOnly)
        {
            return new VramFitAnalysis("fits", 0, gpu.FreeVramMiB, settings.VramReserveMiB,
                Math.Max(0, gpu.FreeVramMiB - settings.VramReserveMiB), gpu.TotalVramMiB, [], "CPU-only (0 GPU layers).");
        }

        var (targetFree, targetTotal, targetGpuIndex) = TargetPoolMemory(config, gpu);
        var reserve = Math.Max(0, settings.VramReserveMiB);
        var effectiveFree = Math.Max(0, targetFree - reserve);

        if (targetTotal <= 0)
        {
            return new VramFitAnalysis("insufficient", estimate.TotalMiB, 0, reserve, 0, 0, [],
                "No GPU VRAM detected. Set GPU layers (ngl) to 0 to run on CPU.");
        }

        if (effectiveFree >= estimate.TotalMiB)
        {
            var reason = loadedModels.Count > 0
                ? $"Fits alongside currently loaded model(s) ({FormatGiB(estimate.TotalMiB)} needed, {FormatGiB(effectiveFree)} usable free)."
                : $"Fits in free GPU memory ({FormatGiB(estimate.TotalMiB)} needed, {FormatGiB(effectiveFree)} usable free).";
            return new VramFitAnalysis("fits", estimate.TotalMiB, targetFree, reserve, effectiveFree, targetTotal, [], reason);
        }

        // Check idle non-pinned LRU eviction candidates on the same GPU pool.
        var matchingLoaded = loadedModels
            .Where(m => targetGpuIndex is null || m.GpuIndex is null || m.GpuIndex == targetGpuIndex)
            .ToList();

        var evictable = matchingLoaded
            .Where(m => m.ActiveRequests == 0 && !m.Pinned)
            .OrderBy(m => m.LastUsedAt)
            .ToList();

        long reclaimable = 0;
        var toEvict = new List<string>();
        foreach (var candidate in evictable)
        {
            toEvict.Add(candidate.Id);
            reclaimable += candidate.VramMiB;
            if (effectiveFree + reclaimable >= estimate.TotalMiB)
            {
                return new VramFitAnalysis("fits_with_eviction", estimate.TotalMiB, targetFree, reserve, effectiveFree, targetTotal, toEvict,
                    $"Needs {FormatGiB(estimate.TotalMiB)}; fits after unloading idle model(s): {string.Join(", ", toEvict)}.");
            }
        }

        // Check if busy or pinned models are blocking what would otherwise fit.
        var totalManaged = matchingLoaded.Sum(m => m.VramMiB);
        if (effectiveFree + totalManaged >= estimate.TotalMiB)
        {
            var blockers = matchingLoaded.Where(m => m.ActiveRequests > 0 || m.Pinned)
                .Select(m => $"{m.Id} ({FormatGiB(m.VramMiB)}, {(m.ActiveRequests > 0 ? "busy" : "pinned")})");
            return new VramFitAnalysis("busy", estimate.TotalMiB, targetFree, reserve, effectiveFree, targetTotal, [],
                $"Needs {FormatGiB(estimate.TotalMiB)} ({FormatGiB(effectiveFree)} usable free); blocked by {string.Join(", ", blockers)}.");
        }

        return new VramFitAnalysis("insufficient", estimate.TotalMiB, targetFree, reserve, effectiveFree, targetTotal, [],
            $"Estimated {FormatGiB(estimate.TotalMiB)} exceeds available GPU capacity ({FormatGiB(targetTotal)} total, {FormatGiB(effectiveFree)} usable free). Lower context size, use q8_0/q4_0 KV cache, or reduce GPU layers.");
    }

    internal static (long FreeMiB, long TotalMiB, int? SingleGpuIndex) TargetPoolMemory(LocalLlamaModelConfig config, GpuSnapshot gpu)
    {
        if (gpu.Devices.Count == 0) return (0, 0, null);
        if (int.TryParse(config.GpuDevice, NumberStyles.Integer, CultureInfo.InvariantCulture, out var explicitIndex))
        {
            var dev = gpu.Devices.FirstOrDefault(d => d.Index == explicitIndex) ?? gpu.Devices[0];
            return (dev.FreeMiB, dev.TotalMiB, dev.Index);
        }
        if (config.GpuDevice is "split-layer" or "split-row" || gpu.Devices.Count > 1 && config.GpuDevice == "auto")
        {
            return (gpu.FreeVramMiB, gpu.TotalVramMiB, null);
        }
        var primary = gpu.Devices[0];
        return (primary.FreeMiB, primary.TotalMiB, primary.Index);
    }

    internal static double KvBytesPerElement(string? type) => (type ?? "f16").Trim().ToLowerInvariant() switch
    {
        "f32" => 4.0,
        "f16" or "bf16" => 2.0,
        "q8_0" => 1.0625,
        "q5_0" or "q5_1" => 0.72,
        "q4_0" or "q4_1" => 0.5625,
        "iq4_nl" => 0.5625,
        _ => 2.0,
    };

    public static string FormatGiB(long mib) =>
        (mib / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
}

/// <summary>Snapshot of a currently loaded model used by <see cref="VramEstimator.EvaluateFit"/>.</summary>
internal sealed record LoadedModelSnapshot(string Id, long VramMiB, int? GpuIndex, int ActiveRequests, bool Pinned, DateTimeOffset LastUsedAt);
