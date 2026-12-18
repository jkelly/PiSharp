// DTOs for /v1/desk/local-models (docs/desktop-host-api.md, section 8).
namespace PiSharp.Desktop.Services;

public sealed record GpuDeviceDto
{
    public int Index { get; init; }
    public string Name { get; init; } = "";
    public string Vendor { get; init; } = "";
    public string? Uuid { get; init; }
    public long TotalMiB { get; init; }
    public long UsedMiB { get; init; }
    public long FreeMiB { get; init; }
    public int? TemperatureC { get; init; }
    public int? UtilizationPct { get; init; }
}

public sealed record GpuProcessUsageDto
{
    public int Pid { get; init; }
    public int GpuIndex { get; init; }
    public long UsedMiB { get; init; }
    public string? ProcessName { get; init; }
}

public sealed record GpuSnapshotDto
{
    public string Source { get; init; } = "none";
    public bool Available { get; init; }
    public IReadOnlyList<GpuDeviceDto> Devices { get; init; } = [];
    public IReadOnlyList<GpuProcessUsageDto> Processes { get; init; } = [];
    public long TotalRamMiB { get; init; }
    public long AvailableRamMiB { get; init; }
    public DateTimeOffset CapturedAt { get; init; }
    public string? Error { get; init; }
    public long TotalVramMiB => Devices.Sum(d => d.TotalMiB);
    public long UsedVramMiB => Devices.Sum(d => d.UsedMiB);
    public long FreeVramMiB => Devices.Sum(d => d.FreeMiB);
}

public sealed record GgufMetadataDto
{
    public string ModelPath { get; init; } = "";
    public string Name { get; init; } = "";
    public string Architecture { get; init; } = "";
    public string Quantization { get; init; } = "";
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
}

public sealed record LocalLlamaSettingsDto
{
    public string ServerBinaryPath { get; init; } = "";
    public string EvictionPolicy { get; init; } = "auto-evict-idle";
    public long VramReserveMiB { get; init; } = 1024;
    public int IdleUnloadMinutes { get; init; }
    public int StartupTimeoutSeconds { get; init; } = 120;
}

public sealed record LocalLlamaModelConfigDto
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string ModelPath { get; init; } = "";
    public string? MmprojPath { get; init; }
    public GgufMetadataDto? Gguf { get; init; }
    public int ContextSize { get; init; } = 65536;
    public int GpuLayers { get; init; } = -1;
    public string FlashAttention { get; init; } = "on";
    public string KvCacheTypeK { get; init; } = "f16";
    public string KvCacheTypeV { get; init; } = "f16";
    public int ParallelSlots { get; init; } = 1;
    public int BatchSize { get; init; } = 2048;
    public int UbatchSize { get; init; } = 512;
    public int Threads { get; init; }
    public string GpuDevice { get; init; } = "auto";
    public string? TensorSplit { get; init; }
    public bool Jinja { get; init; } = true;
    public bool Reasoning { get; init; }
    public string ReasoningFormat { get; init; } = "auto";
    public string? ChatTemplate { get; init; }
    public bool Mlock { get; init; }
    public bool NoMmap { get; init; }
    public string? ExtraArgs { get; init; }
    public bool Pinned { get; init; }
    public long? LastMeasuredVramMiB { get; init; }
    public string? LastMeasuredSettingsHash { get; init; }
}

public sealed record VramEstimateDto
{
    public long WeightsMiB { get; init; }
    public long MmprojMiB { get; init; }
    public long KvCacheMiB { get; init; }
    public long ComputeOverheadMiB { get; init; }
    public long TotalMiB { get; init; }
    public string Source { get; init; } = "estimated";
    public bool CpuOnly { get; init; }
}

public sealed record VramFitDto
{
    public string Status { get; init; } = "";
    public long NeededMiB { get; init; }
    public long FreeMiB { get; init; }
    public long ReserveMiB { get; init; }
    public long EffectiveFreeMiB { get; init; }
    public long TotalGpuMiB { get; init; }
    public IReadOnlyList<string> WouldEvict { get; init; } = [];
    public string Reason { get; init; } = "";
}

public sealed record LocalLlamaRuntimeDto
{
    public string State { get; init; } = "unloaded";
    public int? Pid { get; init; }
    public int? Port { get; init; }
    public long? ActualVramMiB { get; init; }
    public int ActiveRequests { get; init; }
    public DateTimeOffset? LoadedAt { get; init; }
    public DateTimeOffset? LastUsedAt { get; init; }
    public string? Progress { get; init; }
    public string? Error { get; init; }
}

public sealed record LocalLlamaBinaryDto
{
    public bool Found { get; init; }
    public string? Path { get; init; }
    public string? Version { get; init; }
    public string? Error { get; init; }
    /// <summary>A llama-server the host found on PATH or in a standard folder while none is picked. The host never runs it until the user
    /// picks it.</summary>
    public string? Detected { get; init; }
}

public sealed record LocalLlamaModelStatusDto
{
    public LocalLlamaModelConfigDto Config { get; init; } = new();
    public LocalLlamaRuntimeDto Runtime { get; init; } = new();
    public VramEstimateDto Estimate { get; init; } = new();
    public VramFitDto Fit { get; init; } = new();
}

public sealed record LocalLlamaSnapshotDto
{
    public LocalLlamaSettingsDto Settings { get; init; } = new();
    public LocalLlamaBinaryDto Binary { get; init; } = new();
    public GpuSnapshotDto Gpu { get; init; } = new();
    public IReadOnlyList<LocalLlamaModelStatusDto> Models { get; init; } = [];
}

public sealed record LocalLlamaInspectDto
{
    public GgufMetadataDto Gguf { get; init; } = new();
    public string SuggestedId { get; init; } = "";
    public string SuggestedName { get; init; } = "";
    public int DefaultContextSize { get; init; } = 65536;
    public VramEstimateDto Estimate { get; init; } = new();
    public VramFitDto Fit { get; init; } = new();
    public GpuSnapshotDto Gpu { get; init; } = new();
}

public sealed record LocalLlamaLoadResultDto
{
    public LocalLlamaModelStatusDto Model { get; init; } = new();
    public IReadOnlyList<string> EvictedModels { get; init; } = [];
    public GpuSnapshotDto Gpu { get; init; } = new();
}

public sealed record LocalLlamaUnloadResultDto(bool Unloaded);

public sealed record LocalLlamaUnloadIdleResultDto(IReadOnlyList<string> Unloaded);

public sealed record LocalLlamaLogsDto(IReadOnlyList<string> Lines);
