// DTOs for /v1/desk/network (docs/desktop-host-api.md, section 9).
namespace PiSharp.Desktop.Services;

public sealed record NetworkSettingsDto
{
    public bool Enabled { get; init; }
    public string DisplayName { get; init; } = Environment.MachineName;
    public string BindAddress { get; init; } = "0.0.0.0";
    public int HttpsPort { get; init; } = 4796;
    public bool LanDiscoveryEnabled { get; init; } = true;
    public int DiscoveryPort { get; init; } = 4797;
    public bool ShareGpuModels { get; init; } = true;
    public bool AllowRemoteDelegation { get; init; } = true;
}

public sealed record PairedClientDto
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string? DeviceId { get; init; }
    public string TokenPrefix { get; init; } = "";
    public IReadOnlyList<string> Scopes { get; init; } = [];
    public long CreatedAt { get; init; }
    public long? LastSeenAt { get; init; }
    public bool Revoked { get; init; }
}

public sealed record PeerRemoteModelDto
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Quantization { get; init; } = "";
    public int ContextSize { get; init; }
    public bool Reasoning { get; init; }
    public bool Vision { get; init; }
    public string RuntimeState { get; init; } = "unloaded";
    public long EstimatedVramMiB { get; init; }
}

public sealed record PeerRuntimeStatusDto
{
    public bool Online { get; init; }
    public long CheckedAt { get; init; }
    public string? Version { get; init; }
    public string? Error { get; init; }
    public int ThreadsRunning { get; init; }
    public int ApprovalsWaiting { get; init; }
    public string? GpuSummary { get; init; }
    public long GpuTotalMiB { get; init; }
    public long GpuFreeMiB { get; init; }
    public IReadOnlyList<PeerRemoteModelDto> LocalModels { get; init; } = [];
}

public sealed record PeerViewDto
{
    public string Id { get; init; } = "";
    public string Slug { get; init; } = "";
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "desktop-host";
    public string BaseUrl { get; init; } = "";
    public string TlsMode { get; init; } = "pinned";
    public string? CertFingerprint { get; init; }
    public bool UseRemoteGpuModels { get; init; } = true;
    public bool AutoAllowDelegation { get; init; }
    public IReadOnlyList<string> Scopes { get; init; } = [];
    public long AddedAt { get; init; }
    public PeerRuntimeStatusDto Status { get; init; } = new();
}

public sealed record DiscoveredPeerDto
{
    public string DeviceId { get; init; } = "";
    public string Name { get; init; } = "";
    public string HostName { get; init; } = "";
    public IReadOnlyList<string> Addresses { get; init; } = [];
    public int HttpsPort { get; init; }
    public string Version { get; init; } = "";
    public string CertFingerprint { get; init; } = "";
    public bool PairingOpen { get; init; }
    public string? GpuSummary { get; init; }
    public long LastSeenAt { get; init; }
}

public sealed record PairingOfferDto
{
    public string Code { get; init; } = "";
    public long ExpiresAt { get; init; }
    public IReadOnlyList<string> Scopes { get; init; } = [];
    public int AttemptsRemaining { get; init; }
    public string PairString { get; init; } = "";
}

public sealed record NetworkSnapshotDto
{
    public string DeviceId { get; init; } = "";
    public NetworkSettingsDto Settings { get; init; } = new();
    public bool Listening { get; init; }
    public string? BoundHttpsUrl { get; init; }
    public string CertFingerprint { get; init; } = "";
    public IReadOnlyList<string> LocalAddresses { get; init; } = [];
    public string FirewallCommand { get; init; } = "";
    public bool RestartRequired { get; init; }
    public PairingOfferDto? Pairing { get; init; }
    public IReadOnlyList<PairedClientDto> Clients { get; init; } = [];
    public IReadOnlyList<DiscoveredPeerDto> Discovered { get; init; } = [];
    public IReadOnlyList<PeerViewDto> Peers { get; init; } = [];
}
