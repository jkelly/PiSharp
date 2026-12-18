// Domain models for local GGUF model profiles, GGUF header metadata, GPU VRAM telemetry, VRAM estimates, and admission fit analysis.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PiSharp.Desktop.Host.LocalLlama;

/// <summary>One physical GPU's live VRAM snapshot.</summary>
internal sealed record GpuDeviceInfo(
    int Index,
    string Name,
    string Vendor,
    string? Uuid,
    long TotalMiB,
    long UsedMiB,
    long FreeMiB,
    int? TemperatureC = null,
    int? UtilizationPct = null);

/// <summary>Live VRAM usage attributed to a running process on a GPU.</summary>
internal sealed record GpuProcessUsage(int Pid, int GpuIndex, long UsedMiB, string? ProcessName = null);

/// <summary>Complete machine GPU + RAM memory snapshot.</summary>
internal sealed record GpuSnapshot(
    string Source,
    bool Available,
    IReadOnlyList<GpuDeviceInfo> Devices,
    IReadOnlyList<GpuProcessUsage> Processes,
    long TotalRamMiB,
    long AvailableRamMiB,
    DateTimeOffset CapturedAt,
    string? Error = null)
{
    public long TotalVramMiB => Devices.Sum(d => d.TotalMiB);
    public long UsedVramMiB => Devices.Sum(d => d.UsedMiB);
    public long FreeVramMiB => Devices.Sum(d => d.FreeMiB);

    public long? ProcessVramMiB(int pid)
    {
        long sum = 0;
        var found = false;
        foreach (var entry in Processes)
        {
            if (entry.Pid != pid) continue;
            sum += entry.UsedMiB;
            found = true;
        }
        return found ? sum : null;
    }
}

/// <summary>Metadata extracted from a local GGUF model file header (plus shard &amp; mmproj discovery).</summary>
internal sealed record GgufMetadata
{
    public string ModelPath { get; init; } = "";
    public string Name { get; init; } = "";
    public string Architecture { get; init; } = "llama";
    public string Quantization { get; init; } = "unknown";
    public int? FileType { get; init; }
    public int ShardCount { get; init; } = 1;
    public long TotalFileBytes { get; init; }
    public int BlockCount { get; init; }
    public int ContextLength { get; init; }
    public int EmbeddingLength { get; init; }
    public int HeadCount { get; init; }
    public int HeadCountKv { get; init; }
    public int KeyLength { get; init; }
    public int ValueLength { get; init; }
    public bool HasChatTemplate { get; init; }
    public bool DetectedReasoning { get; init; }
    public string? SuggestedMmprojPath { get; init; }

    public int EffectiveHeadDim => KeyLength > 0 ? KeyLength : HeadCount > 0 && EmbeddingLength > 0 ? EmbeddingLength / HeadCount : 128;
    public int EffectiveValueDim => ValueLength > 0 ? ValueLength : EffectiveHeadDim;
    public int EffectiveHeadCountKv => HeadCountKv > 0 ? HeadCountKv : HeadCount > 0 ? HeadCount : 8;
    public int EffectiveBlockCount => BlockCount > 0 ? BlockCount : 32;
}

/// <summary>Global settings for the Desktop Host's local llama.cpp manager (stored in local-models.json).</summary>
internal sealed record LocalLlamaGlobalSettings
{
    public const string EvictAutoIdle = "auto-evict-idle";
    public const string EvictNever = "never-evict";

    /// <summary>Full path to llama-server(.exe), picked by the user. Blank runs none: a llama-server found on PATH or in a standard
    /// install folder is only offered (<see cref="LocalLlamaBinaryInfo.Detected"/>).</summary>
    public string ServerBinaryPath { get; init; } = "";
    /// <summary><c>auto-evict-idle</c> or <c>never-evict</c>.</summary>
    public string EvictionPolicy { get; init; } = EvictAutoIdle;
    /// <summary>Minimum free VRAM headroom to preserve on the GPU (MiB).</summary>
    public long VramReserveMiB { get; init; } = 1024;
    /// <summary>Auto-unload idle non-pinned models after this many minutes (0 disables).</summary>
    public int IdleUnloadMinutes { get; init; }
    /// <summary>Seconds to wait for llama-server /health to answer 200 OK.</summary>
    public int StartupTimeoutSeconds { get; init; } = 120;
}

/// <summary>One configured local GGUF model profile.</summary>
internal sealed record LocalLlamaModelConfig
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string ModelPath { get; init; } = "";
    public string? MmprojPath { get; init; }
    public GgufMetadata? Gguf { get; init; }

    /// <summary>Context size (-c). Clamped to model max context unless custom RoPE scaling is configured.</summary>
    public int ContextSize { get; init; } = 65536;
    /// <summary>GPU layers (-ngl). -1 offloads all layers; 0 is CPU-only.</summary>
    public int GpuLayers { get; init; } = -1;
    /// <summary>Flash attention (-fa): on, off, or auto.</summary>
    public string FlashAttention { get; init; } = "on";
    /// <summary>K cache quantization (-ctk): f16, bf16, q8_0, q4_0, q4_1, q5_0, q5_1.</summary>
    public string KvCacheTypeK { get; init; } = "f16";
    /// <summary>V cache quantization (-ctv).</summary>
    public string KvCacheTypeV { get; init; } = "f16";
    /// <summary>Parallel decoding slots (-np).</summary>
    public int ParallelSlots { get; init; } = 1;
    /// <summary>Logical batch size (-b).</summary>
    public int BatchSize { get; init; } = 2048;
    /// <summary>Physical micro-batch size (-ub).</summary>
    public int UbatchSize { get; init; } = 512;
    /// <summary>CPU threads (-t); 0 lets llama-server auto-select.</summary>
    public int Threads { get; init; }
    /// <summary>GPU target: auto, split-layer, split-row, or a zero-based GPU index string ("0", "1", ...).</summary>
    public string GpuDevice { get; init; } = "auto";
    /// <summary>Optional multi-GPU split ratios (--tensor-split, e.g. "3,1").</summary>
    public string? TensorSplit { get; init; }
    /// <summary>Enable Jinja chat template processing (--jinja).</summary>
    public bool Jinja { get; init; } = true;
    /// <summary>Whether this model exposes reasoning / thinking tokens.</summary>
    public bool Reasoning { get; init; }
    /// <summary>Reasoning parser (--reasoning-format): auto, deepseek, or none.</summary>
    public string ReasoningFormat { get; init; } = "auto";
    /// <summary>Optional built-in chat template override (--chat-template).</summary>
    public string? ChatTemplate { get; init; }
    public bool Mlock { get; init; }
    public bool NoMmap { get; init; }
    /// <summary>Optional extra CLI arguments appended to llama-server.</summary>
    public string? ExtraArgs { get; init; }
    /// <summary>When pinned, auto-eviction will not unload this model automatically.</summary>
    public bool Pinned { get; init; }

    /// <summary>Self-calibrated actual VRAM observed from NVML/nvidia-smi on the last successful load.</summary>
    public long? LastMeasuredVramMiB { get; init; }
    public string? LastMeasuredSettingsHash { get; init; }

    public string ComputeSettingsHash()
    {
        var key = string.Join("|",
            ModelPath, MmprojPath ?? "",
            ContextSize.ToString(CultureInfo.InvariantCulture),
            GpuLayers.ToString(CultureInfo.InvariantCulture),
            FlashAttention, KvCacheTypeK, KvCacheTypeV,
            ParallelSlots.ToString(CultureInfo.InvariantCulture),
            BatchSize.ToString(CultureInfo.InvariantCulture),
            UbatchSize.ToString(CultureInfo.InvariantCulture),
            GpuDevice, TensorSplit ?? "", ExtraArgs ?? "");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];
    }
}

/// <summary>Estimated or self-calibrated VRAM footprint for loading a model with its configured settings.</summary>
internal sealed record VramEstimate(
    long WeightsMiB,
    long MmprojMiB,
    long KvCacheMiB,
    long ComputeOverheadMiB,
    long TotalMiB,
    string Source,
    bool CpuOnly);

/// <summary>GPU memory admission analysis for a model against the current GPU snapshot and loaded models.</summary>
internal sealed record VramFitAnalysis(
    string Status,
    long NeededMiB,
    long FreeMiB,
    long ReserveMiB,
    long EffectiveFreeMiB,
    long TotalGpuMiB,
    IReadOnlyList<string> WouldEvict,
    string Reason);

/// <summary>Live runtime state of one managed local llama.cpp model.</summary>
internal sealed record LocalLlamaRuntimeState(
    string State,
    int? Pid,
    int? Port,
    long? ActualVramMiB,
    int ActiveRequests,
    DateTimeOffset? LoadedAt,
    DateTimeOffset? LastUsedAt,
    string? Progress,
    string? Error)
{
    public static LocalLlamaRuntimeState Unloaded { get; } = new("unloaded", null, null, null, 0, null, null, null, null);
}

/// <summary>The configured llama-server's status. <paramref name="Detected"/>: a llama-server found on PATH or in a standard folder
/// when none is configured, offered for the user to pick (never run).</summary>
internal sealed record LocalLlamaBinaryInfo(bool Found, string? Path, string? Version, string? Error, string? Detected = null);

/// <summary>Combined model configuration, runtime state, VRAM estimate, and admission fit analysis.</summary>
internal sealed record LocalLlamaModelStatus(
    LocalLlamaModelConfig Config,
    LocalLlamaRuntimeState Runtime,
    VramEstimate Estimate,
    VramFitAnalysis Fit);

/// <summary>Full GET /v1/desk/local-models response.</summary>
internal sealed record LocalLlamaSnapshot(
    LocalLlamaGlobalSettings Settings,
    LocalLlamaBinaryInfo Binary,
    GpuSnapshot Gpu,
    IReadOnlyList<LocalLlamaModelStatus> Models);

/// <summary>Result of POST /v1/desk/local-models/inspect.</summary>
internal sealed record LocalLlamaInspectResult(
    GgufMetadata Gguf,
    string SuggestedId,
    string SuggestedName,
    int DefaultContextSize,
    VramEstimate Estimate,
    VramFitAnalysis Fit,
    GpuSnapshot Gpu);

/// <summary>Persisted document in &lt;data&gt;\local-models.json.</summary>
internal sealed record LocalLlamaDocument
{
    public LocalLlamaGlobalSettings Settings { get; init; } = new();
    public List<LocalLlamaModelConfig> Models { get; init; } = [];
}

/// <summary>Thrown when a requested local GGUF model cannot fit in available GPU memory.</summary>
internal sealed class InsufficientVramException(string modelId, VramFitAnalysis fit, string message) : Exception(message)
{
    public string ModelId { get; } = modelId;
    public VramFitAnalysis Fit { get; } = fit;
}
