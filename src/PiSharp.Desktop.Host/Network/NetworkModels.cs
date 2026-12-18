// Domain models for networked PiSharp instances: settings, inbound paired clients, outbound peers, LAN discovery beacons, and pairing offers.
namespace PiSharp.Desktop.Host.Network;

/// <summary>Permission scopes granted to paired network clients.</summary>
internal static class NetworkScopes
{
    public const string Observe = "observe";
    public const string Control = "control";
    public const string Delegate = "delegate";
    public const string Gpu = "gpu";

    public static IReadOnlyList<string> All { get; } = [Observe, Control, Delegate, Gpu];

    public static IReadOnlyList<string> Sanitize(IEnumerable<string>? scopes)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (scopes is not null)
        {
            foreach (var s in scopes)
            {
                var trimmed = s?.Trim().ToLowerInvariant();
                if (trimmed is Observe or Control or Delegate or Gpu) set.Add(trimmed);
            }
        }
        if (set.Count == 0) set.Add(Observe);
        return [.. All.Where(set.Contains)];
    }
}

/// <summary>Inbound networking &amp; LAN discovery settings persisted in &lt;data&gt;\network.json.</summary>
internal sealed record NetworkSettings
{
    public const int DefaultHttpsPort = 4796;
    public const int DefaultDiscoveryPort = 4797;

    /// <summary>Whether this host listens on HTTPS for paired network peers (off by default).</summary>
    public bool Enabled { get; init; }
    /// <summary>Friendly name advertised to peers and shown in Host Switcher.</summary>
    public string DisplayName { get; init; } = Environment.MachineName;
    /// <summary>Interface to bind the HTTPS listener on (e.g. "0.0.0.0" or a specific LAN/Tailscale IP).</summary>
    public string BindAddress { get; init; } = "0.0.0.0";
    /// <summary>HTTPS port for peer traffic (separate from loopback HTTP port 4795).</summary>
    public int HttpsPort { get; init; } = DefaultHttpsPort;
    /// <summary>Whether to broadcast and listen for PiSharp UDP multicast LAN beacons.</summary>
    public bool LanDiscoveryEnabled { get; init; } = true;
    /// <summary>UDP multicast port for LAN discovery.</summary>
    public int DiscoveryPort { get; init; } = DefaultDiscoveryPort;
    /// <summary>Allow paired clients with the <c>gpu</c> scope to stream inference through this host's LocalLlamaManager.</summary>
    public bool ShareGpuModels { get; init; } = true;
    /// <summary>Allow paired clients with the <c>delegate</c> scope to run agent delegation against this host.</summary>
    public bool AllowRemoteDelegation { get; init; } = true;
}

/// <summary>One inbound paired remote client allowed to access this host over HTTPS.</summary>
internal sealed record PairedClientRecord
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string? DeviceId { get; init; }
    public string TokenHash { get; init; } = "";
    public string TokenPrefix { get; init; } = "";
    public IReadOnlyList<string> Scopes { get; init; } = [NetworkScopes.Observe];
    public long CreatedAt { get; init; }
    public long? LastSeenAt { get; init; }
    public bool Revoked { get; init; }
    /// <summary>Sessions (and desk threads) this client started, newest last; unpairing it archives them, which stops their work (security
    /// review 2026-12-17, M3). A peer with only the delegate scope may message only these.</summary>
    public IReadOnlyList<string> CreatedSessions { get; init; } = [];
    /// <summary>The certificate fingerprint the client's pairing proof was bound to (compact hex); null for clients paired before M4.</summary>
    public string? ClientFingerprint { get; init; }

    /// <summary>How many <see cref="CreatedSessions"/> are kept.</summary>
    public const int MaxCreatedSessions = 500;
}

/// <summary>Safe API view of an inbound paired client (omits TokenHash).</summary>
internal sealed record PairedClientView(
    string Id,
    string Name,
    string? DeviceId,
    string TokenPrefix,
    IReadOnlyList<string> Scopes,
    long CreatedAt,
    long? LastSeenAt,
    bool Revoked);

/// <summary>One outbound remote PiSharp host (another Desktop Host or headless pisharp durable serve) configured on this PC.</summary>
internal sealed record PeerRecord
{
    public const string KindDesktopHost = "desktop-host";
    public const string KindDurableDevice = "durable-device";

    public const string TlsPinned = "pinned";
    public const string TlsSystemCa = "system-ca";
    public const string TlsPlainHttp = "plain-http";

    public string Id { get; init; } = "";
    public string Slug { get; init; } = "";
    public string Name { get; init; } = "";
    public string Kind { get; init; } = KindDesktopHost;
    public string BaseUrl { get; init; } = "";
    public string TlsMode { get; init; } = TlsPinned;
    public string? CertFingerprint { get; init; }
    /// <summary>Data-Protection (DPAPI) encrypted bearer token; never returned over the API.</summary>
    public string ProtectedToken { get; init; } = "";
    public bool UseRemoteGpuModels { get; init; } = true;
    public bool AutoAllowDelegation { get; init; }
    public IReadOnlyList<string> Scopes { get; init; } = [];
    public long AddedAt { get; init; }
}

/// <summary>Metadata about one local GGUF model hosted on a remote peer.</summary>
internal sealed record PeerRemoteModelInfo(
    string Id,
    string Name,
    string Quantization,
    int ContextSize,
    bool Reasoning,
    bool Vision,
    string RuntimeState,
    long EstimatedVramMiB);

/// <summary>Live runtime status polled from a configured remote peer.</summary>
internal sealed record PeerRuntimeStatus(
    bool Online,
    long CheckedAt,
    string? Version,
    string? Error,
    int ThreadsRunning,
    int ApprovalsWaiting,
    string? GpuSummary,
    long GpuTotalMiB,
    long GpuFreeMiB,
    IReadOnlyList<PeerRemoteModelInfo> LocalModels)
{
    public static PeerRuntimeStatus Offline(string? error = null) =>
        new(false, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null, error, 0, 0, null, 0, 0, []);
}

/// <summary>Safe API view of an outbound peer combining config (no token) and live status.</summary>
internal sealed record PeerView(
    string Id,
    string Slug,
    string Name,
    string Kind,
    string BaseUrl,
    string TlsMode,
    string? CertFingerprint,
    bool UseRemoteGpuModels,
    bool AutoAllowDelegation,
    IReadOnlyList<string> Scopes,
    long AddedAt,
    PeerRuntimeStatus Status);

/// <summary>One PiSharp instance discovered on the local network via UDP multicast beacon.</summary>
internal sealed record DiscoveredPeer(
    string DeviceId,
    string Name,
    string HostName,
    IReadOnlyList<string> Addresses,
    int HttpsPort,
    string Version,
    string CertFingerprint,
    bool PairingOpen,
    string? GpuSummary,
    long LastSeenAt);

/// <summary>Active one-time pairing offer displayed in Settings › Network.</summary>
internal sealed record PairingOfferView(
    string Code,
    long ExpiresAt,
    IReadOnlyList<string> Scopes,
    int AttemptsRemaining,
    string PairString);

/// <summary>Persisted document in &lt;data&gt;\network.json.</summary>
internal sealed record NetworkDocument
{
    public string DeviceId { get; init; } = "";
    public NetworkSettings Settings { get; init; } = new();
    public List<PairedClientRecord> Clients { get; init; } = [];
    public List<PeerRecord> Peers { get; init; } = [];
}

/// <summary>Full GET /v1/desk/network snapshot.</summary>
internal sealed record NetworkSnapshot(
    string DeviceId,
    NetworkSettings Settings,
    bool Listening,
    string? BoundHttpsUrl,
    string CertFingerprint,
    IReadOnlyList<string> LocalAddresses,
    string FirewallCommand,
    bool RestartRequired,
    PairingOfferView? Pairing,
    IReadOnlyList<PairedClientView> Clients,
    IReadOnlyList<DiscoveredPeer> Discovered,
    IReadOnlyList<PeerView> Peers);
