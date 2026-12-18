// Central networked-instances manager: owns pinned-TLS peer connections, scoped inbound client authorization,
// pairing lifecycle, LAN discovery coordination, background health/GPU polling, and remote model discovery.
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PiSharp.Desktop.Host.LocalLlama;
using PiSharp.Durable.Server;

namespace PiSharp.Desktop.Host.Network;

/// <summary>Live cached connection resources for one configured outbound peer.</summary>
internal sealed class PeerConnectionHandle : IDisposable
{
    public PeerConnectionHandle(PeerRecord peer, string plainToken, SocketsHttpHandler handler)
    {
        Peer = peer;
        PlainToken = plainToken;
        Handler = handler;
        Http = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = new Uri(peer.BaseUrl.TrimEnd('/') + "/"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", plainToken);
    }

    public PeerRecord Peer { get; }
    public string PlainToken { get; }
    public SocketsHttpHandler Handler { get; }
    public HttpClient Http { get; }

    public void Dispose()
    {
        Http.Dispose();
        Handler.Dispose();
    }
}

/// <summary>Coordinates inbound peer auth/pairing, LAN discovery, outbound peer health, and shared remote GPU models.</summary>
internal sealed partial class NetworkManager : IAsyncDisposable
{
    private readonly NetworkStore store;
    private readonly NetworkCertStore certs;
    private readonly PairingService pairing;
    private readonly ILanDiscovery discovery;
    private readonly LocalLlamaManager localLlama;
    private readonly ILogger<NetworkManager>? log;

    private readonly ConcurrentDictionary<string, PeerConnectionHandle> handles = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PeerRuntimeStatus> statuses = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> clientLastSeen = new(StringComparer.Ordinal);
    private readonly Timer pollTimer;
    private int disposed;

    private bool listening;
    private string? boundHttpsUrl;
    private int boundHttpsPort;
    private string? bootBindAddress;
    private int bootHttpsPort;
    private bool bootEnabled;

    public NetworkManager(NetworkStore store, NetworkCertStore certs, PairingService pairing, ILanDiscovery discovery,
        LocalLlamaManager localLlama, ILogger<NetworkManager>? log = null)
    {
        this.store = store;
        this.certs = certs;
        this.pairing = pairing;
        this.discovery = discovery;
        this.localLlama = localLlama;
        this.log = log;
        this.discovery.Changed += () => NetworkChanged?.Invoke();
        pollTimer = new Timer(_ => _ = PollAllPeersAsync(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(15));
    }

    public event Action? NetworkChanged;
    public event Action? CatalogChanged;

    public NetworkDocument Document => store.Current;
    public bool IsListening => listening;
    public string? BoundHttpsUrl => boundHttpsUrl;
    public string CertFingerprint => certs.Fingerprint;

    /// <summary>Called once by Program.cs after Kestrel binds its endpoints.</summary>
    public void SetListenerState(bool isListening, string? httpsUrl, int actualPort, bool configuredEnabled, string configuredBind, int configuredPort)
    {
        listening = isListening;
        boundHttpsUrl = httpsUrl;
        boundHttpsPort = actualPort;
        bootEnabled = configuredEnabled;
        bootBindAddress = configuredBind;
        bootHttpsPort = configuredPort;
        ReconfigureDiscovery();
    }

    public void ReconfigureDiscovery()
    {
        var doc = store.Current;
        var s = doc.Settings;
        var discoverOn = s.LanDiscoveryEnabled && (listening || doc.Peers.Count > 0 || s.Enabled);
        discovery.Configure(doc.DeviceId, BuildBeacon, enabled: discoverOn, broadcast: listening && s.LanDiscoveryEnabled, port: s.DiscoveryPort);
    }

    private DiscoveredPeer BuildBeacon()
    {
        var doc = store.Current;
        var localIps = NetworkCertStore.LocalIpAddresses();
        string? gpuSummary = null;
        try
        {
            var snap = localLlama.SnapshotAsync().WaitAsync(TimeSpan.FromMilliseconds(400)).GetAwaiter().GetResult();
            if (snap.Gpu.Devices.Count > 0)
            {
                var d = snap.Gpu.Devices[0];
                gpuSummary = $"{d.Name} ({d.FreeMiB / 1024.0:0.#}/{d.TotalMiB / 1024.0:0.#} GB free)";
            }
        }
        catch { /* Omit GPU summary if probe is slow. */ }

        return new DiscoveredPeer(
            doc.DeviceId,
            string.IsNullOrWhiteSpace(doc.Settings.DisplayName) ? Environment.MachineName : doc.Settings.DisplayName,
            Environment.MachineName,
            localIps,
            boundHttpsPort > 0 ? boundHttpsPort : doc.Settings.HttpsPort,
            DataFolder.Version,
            certs.Fingerprint,
            pairing.IsOpen,
            gpuSummary,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public bool RestartRequired
    {
        get
        {
            var s = store.Current.Settings;
            if (s.Enabled != bootEnabled) return true;
            if (!s.Enabled) return false;
            return !string.Equals(s.BindAddress, bootBindAddress, StringComparison.OrdinalIgnoreCase) || s.HttpsPort != bootHttpsPort;
        }
    }

    /// <summary>Full GET /v1/desk/network snapshot.</summary>
    public NetworkSnapshot Snapshot()
    {
        var doc = store.Current;
        var ips = NetworkCertStore.LocalIpAddresses();
        var port = doc.Settings.HttpsPort > 0 ? doc.Settings.HttpsPort : NetworkSettings.DefaultHttpsPort;
        var discPort = doc.Settings.DiscoveryPort > 0 ? doc.Settings.DiscoveryPort : NetworkSettings.DefaultDiscoveryPort;
        var fwCmd = $"New-NetFirewallRule -DisplayName \"PiSharp Desktop Network\" -Direction Inbound -Protocol TCP -LocalPort {port} -Profile Private -Action Allow; " +
                    $"New-NetFirewallRule -DisplayName \"PiSharp Desktop LAN Discovery\" -Direction Inbound -Protocol UDP -LocalPort {discPort} -Profile Private -Action Allow";

        var clients = doc.Clients.Select(c => new PairedClientView(
            c.Id, c.Name, c.DeviceId, c.TokenPrefix, c.Scopes, c.CreatedAt,
            clientLastSeen.TryGetValue(c.Id, out var seen) ? seen : c.LastSeenAt,
            c.Revoked)).ToList();

        var peers = doc.Peers.Select(ToPeerView).ToList();
        return new NetworkSnapshot(
            doc.DeviceId,
            doc.Settings,
            listening,
            boundHttpsUrl,
            certs.Fingerprint,
            ips,
            fwCmd,
            RestartRequired,
            pairing.CurrentOffer(),
            clients,
            discovery.Discovered,
            peers);
    }

    public PeerView ToPeerView(PeerRecord peer) => new(
        peer.Id,
        peer.Slug,
        peer.Name,
        peer.Kind,
        peer.BaseUrl,
        peer.TlsMode,
        peer.CertFingerprint,
        peer.UseRemoteGpuModels,
        peer.AutoAllowDelegation,
        peer.Scopes,
        peer.AddedAt,
        statuses.GetValueOrDefault(peer.Id) ?? PeerRuntimeStatus.Offline());

    public PeerRuntimeStatus StatusOf(string peerId) =>
        statuses.GetValueOrDefault(peerId) ?? PeerRuntimeStatus.Offline();

    // ─── Inbound Peer Token Authorization ───────────────────────────────────

    /// <summary>Authorizes a peer token for a /v1 durable device route by its scope (Network/PeerScopes.cs; security review 2026-12-17, M3).</summary>
    public bool AuthorizeDurableApi(string presentedToken, HttpContext http) =>
        AuthorizePeer(presentedToken, http, PeerScopes.ForDurable(HostGate.RouteKey(http)), sessionValue: "s");

    /// <summary>Authorizes a peer token for a /v1/desk route by its scope (Network/PeerScopes.cs). Owner-only routes always return false.</summary>
    public bool AuthorizeDeskRoute(string presentedToken, HttpContext http) =>
        AuthorizePeer(presentedToken, http, PeerScopes.ForDesk(HostGate.RouteKey(http)), sessionValue: null);

    private bool AuthorizePeer(string presentedToken, HttpContext http, PeerNeed need, string? sessionValue)
    {
        if (string.IsNullOrWhiteSpace(presentedToken) || need == PeerNeed.Owner) return false;
        var client = FindClient(presentedToken);
        var settings = store.Current.Settings;
        if (client is null || !PeerScopes.Allows(need, client.Scopes, settings)) return false;
        // A peer with only the delegate scope works in the sessions it started, not the owner's.
        if (need == PeerNeed.Delegate && sessionValue is not null && !client.Scopes.Contains(NetworkScopes.Control, StringComparer.Ordinal) &&
            PeerScopes.IsSessionScoped(HostGate.RouteKey(http)) &&
            (http.Request.RouteValues[sessionValue] as string is not { } sessionId || !client.CreatedSessions.Contains(sessionId, StringComparer.Ordinal)))
            return false;
        // Not even the control scope decides in the host's own sessions: approvals, questions and plan reviews there are the person's.
        if (PeerScopes.IsDecision(HostGate.RouteKey(http), http.Request.RouteValues, out var decided) && !PeerScopes.Started(client, decided))
            return false;
        clientLastSeen[client.Id] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        http.Items[HostGate.PeerItem] = client;
        return true;
    }

    private PairedClientRecord? FindClient(string presentedToken)
    {
        var presentedHash = DeviceTokens.Hash(presentedToken);
        foreach (var client in store.Current.Clients)
        {
            if (client.Revoked || string.IsNullOrEmpty(client.TokenHash)) continue;
            byte[] storedBytes;
            try { storedBytes = Convert.FromHexString(client.TokenHash); }
            catch { continue; }
            if (storedBytes.Length == presentedHash.Length && CryptographicOperations.FixedTimeEquals(presentedHash, storedBytes)) return client;
        }
        return null;
    }

    /// <summary>Remembers that paired client <paramref name="clientId"/> started session <paramref name="sessionId"/>, so unpairing it can
    /// stop that work (security review 2026-12-17, M3). Keeps the newest <see cref="PairedClientRecord.MaxCreatedSessions"/>.</summary>
    public void RecordPeerSession(string clientId, string sessionId)
    {
        store.Update(doc => doc with
        {
            Clients = [.. doc.Clients.Select(c => c.Id != clientId || c.CreatedSessions.Contains(sessionId, StringComparer.Ordinal) ? c
                : c with { CreatedSessions = [.. c.CreatedSessions.Append(sessionId).TakeLast(PairedClientRecord.MaxCreatedSessions)] })],
        });
    }

    // ─── Settings & Pairing ─────────────────────────────────────────────────

    public NetworkSnapshot UpdateSettings(NetworkSettings next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (next.HttpsPort is < 0 or > 65535)
            throw new DeskException("invalid", "HTTPS port must be between 0 and 65535.");
        if (next.DiscoveryPort is < 1024 or > 65535)
            throw new DeskException("invalid", "LAN discovery port must be between 1024 and 65535.");
        var sanitized = next with
        {
            DisplayName = string.IsNullOrWhiteSpace(next.DisplayName) ? Environment.MachineName : next.DisplayName.Trim(),
            BindAddress = string.IsNullOrWhiteSpace(next.BindAddress) ? "0.0.0.0" : next.BindAddress.Trim(),
        };
        store.Update(doc => doc with { Settings = sanitized });
        ReconfigureDiscovery();
        NetworkChanged?.Invoke();
        return Snapshot();
    }

    public PairingOfferView StartPairing(IReadOnlyList<string>? scopes)
    {
        if (!listening)
            throw new DeskException("invalid", "Enable \"Allow network connections\" and restart the host before pairing devices.");
        var doc = store.Current;
        var host = PickAdvertisedHost(bootBindAddress ?? doc.Settings.BindAddress);
        var port = boundHttpsPort > 0 ? boundHttpsPort : doc.Settings.HttpsPort;
        var offer = pairing.StartOffer(scopes ?? NetworkScopes.All, host, port, certs.Fingerprint, doc.Settings.DisplayName);
        NetworkChanged?.Invoke();
        return offer;
    }

    public void CancelPairing()
    {
        pairing.CancelOffer();
        NetworkChanged?.Invoke();
    }

    /// <summary>Public handshake called by a remote PiSharp instance proving it knows the 6-digit pairing code (PairingService.cs, M4).
    /// <paramref name="overHttps"/>: the request came over the TLS listener, so the proof must name this host's certificate.</summary>
    public JsonObject RedeemPairing(PairingRequest request, bool overHttps)
    {
        var (record, plainToken, serverProof) = pairing.Redeem(request, overHttps ? certs.Fingerprint : "");
        store.Update(doc => doc with { Clients = [.. doc.Clients, record] });
        NetworkChanged?.Invoke();
        var doc = store.Current;
        return new JsonObject
        {
            ["token"] = plainToken,
            ["clientId"] = record.Id,
            ["deviceId"] = doc.DeviceId,
            ["name"] = doc.Settings.DisplayName,
            ["version"] = DataFolder.Version,
            ["kind"] = PeerRecord.KindDesktopHost,
            ["scopes"] = new JsonArray([.. record.Scopes.Select(s => JsonValue.Create(s))]),
            ["serverProof"] = serverProof,
            ["pairingVersion"] = PairingProof.Version,
        };
    }

    /// <summary>Revokes a paired client; returns the sessions it started, for the caller to stop (M3).</summary>
    public IReadOnlyList<string> RevokeClient(string clientId)
    {
        PairedClientRecord? found = null;
        store.Update(doc =>
        {
            var list = doc.Clients.Select(c =>
            {
                if (c.Id != clientId) return c;
                found = c;
                return c with { Revoked = true };
            }).ToList();
            return doc with { Clients = list };
        });
        if (found is null) throw new DeskException("not_found", $"No paired client {clientId}.");
        NetworkChanged?.Invoke();
        return found.CreatedSessions;
    }

    /// <summary>Forgets a paired client; returns the sessions it started, for the caller to stop (M3).</summary>
    public IReadOnlyList<string> DeleteClient(string clientId)
    {
        var record = store.Current.Clients.FirstOrDefault(c => c.Id == clientId);
        var before = store.Current.Clients.Count;
        store.Update(doc => doc with { Clients = doc.Clients.Where(c => c.Id != clientId).ToList() });
        if (store.Current.Clients.Count == before) throw new DeskException("not_found", $"No paired client {clientId}.");
        NetworkChanged?.Invoke();
        return record?.CreatedSessions ?? [];
    }

    public PairedClientView UpdateClientScopes(string clientId, IReadOnlyList<string> scopes)
    {
        var clean = NetworkScopes.Sanitize(scopes);
        PairedClientRecord? updated = null;
        store.Update(doc =>
        {
            var list = doc.Clients.Select(c =>
            {
                if (c.Id != clientId) return c;
                updated = c with { Scopes = clean };
                return updated;
            }).ToList();
            return doc with { Clients = list };
        });
        if (updated is null) throw new DeskException("not_found", $"No paired client {clientId}.");
        NetworkChanged?.Invoke();
        return new PairedClientView(updated.Id, updated.Name, updated.DeviceId, updated.TokenPrefix, updated.Scopes, updated.CreatedAt, updated.LastSeenAt, updated.Revoked);
    }

    // ─── Outbound Peer Management ───────────────────────────────────────────

    public PeerRecord? FindPeer(string idOrSlugOrName)
    {
        if (string.IsNullOrWhiteSpace(idOrSlugOrName)) return null;
        var key = idOrSlugOrName.Trim();
        var peers = store.Current.Peers;
        return peers.FirstOrDefault(p => p.Id == key)
            ?? peers.FirstOrDefault(p => string.Equals(p.Slug, key, StringComparison.OrdinalIgnoreCase))
            ?? peers.FirstOrDefault(p => string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase));
    }

    public PeerConnectionHandle GetPeerHandle(string peerId)
    {
        var peer = FindPeer(peerId) ?? throw new DeskException("not_found", $"No peer \"{peerId}\".");
        return handles.GetOrAdd(peer.Id, _ =>
        {
            var plainToken = store.UnprotectToken(peer.ProtectedToken);
            var handler = NetworkCertStore.CreateHandler(peer.TlsMode, peer.CertFingerprint);
            return new PeerConnectionHandle(peer, plainToken, handler);
        });
    }

    /// <summary>Pairs with a remote PiSharp Desktop Host using a pairing string or URL + 6-digit code.</summary>
    public async Task<PeerView> PairWithPeerAsync(string urlOrPairString, string? code, string? certFingerprint, string? nameOverride,
        bool useRemoteGpuModels, bool autoAllowDelegation, CancellationToken cancellationToken)
    {
        string baseUrl;
        string effectiveCode;
        string? effectiveFp = certFingerprint;
        string? suggestedName = nameOverride;

        if (PairingService.TryParsePairString(urlOrPairString, out var parsed) && parsed is not null)
        {
            baseUrl = parsed.BaseUrl;
            effectiveCode = string.IsNullOrWhiteSpace(code) ? parsed.Code : code.Trim();
            if (string.IsNullOrWhiteSpace(effectiveFp)) effectiveFp = parsed.CertFingerprint;
            if (string.IsNullOrWhiteSpace(suggestedName)) suggestedName = parsed.Name;
        }
        else
        {
            baseUrl = NormalizeBaseUrl(urlOrPairString);
            effectiveCode = (code ?? "").Trim();
        }
        if (string.IsNullOrWhiteSpace(effectiveCode))
            throw new DeskException("invalid", "Enter the 6-digit pairing code shown on the remote PiSharp instance.");

        var uri = new Uri(baseUrl);
        var tlsMode = string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? PeerRecord.TlsPinned : PeerRecord.TlsPlainHttp;
        if (tlsMode == PeerRecord.TlsPinned && string.IsNullOrWhiteSpace(effectiveFp))
            effectiveFp = await NetworkCertStore.ProbeFingerprintAsync(uri, cancellationToken).ConfigureAwait(false);

        // Security review 2026-12-17 (M4): send a proof bound to both certificates, never the code, and check the host's proof before keeping
        // the token (PairingService.cs). Hosts pair only over their HTTPS network listener, so there is always a server certificate to bind.
        if (tlsMode != PeerRecord.TlsPinned || NetworkCertStore.NormalizeFingerprint(effectiveFp ?? "").Length != 64)
            throw new DeskException("invalid", "Pair over the other host's https:// address (Settings › Network there shows it); plain http:// can't be paired.");
        var serverFp = effectiveFp!;
        var clientFp = certs.Fingerprint;
        var nonce = PairingProof.NewNonce();
        var key = PairingProof.Key(effectiveCode, serverFp, clientFp, nonce);

        using var handler = NetworkCertStore.CreateHandler(tlsMode, effectiveFp);
        using var http = new HttpClient(handler) { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(15) };
        var reqBody = new JsonObject
        {
            ["pairingVersion"] = PairingProof.Version,
            ["nonce"] = nonce,
            ["clientFingerprint"] = NetworkCertStore.NormalizeFingerprint(clientFp),
            ["proof"] = PairingProof.Client(key),
            ["clientName"] = store.Current.Settings.DisplayName,
            ["deviceId"] = store.Current.DeviceId,
            ["requestedScopes"] = new JsonArray([.. NetworkScopes.All.Select(s => JsonValue.Create(s))]),
        };
        using var resp = await http.PostAsync("v1/desk/network/pair",
            new StringContent(reqBody.ToJsonString(), Encoding.UTF8, "application/json"), cancellationToken).ConfigureAwait(false);
        var respText = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var errMsg = TryExtractErrorMessage(respText) ?? $"Pairing failed with HTTP {(int)resp.StatusCode}.";
            throw new DeskException(resp.StatusCode == System.Net.HttpStatusCode.Unauthorized ? "unauthorized" : "invalid", errMsg);
        }

        var answer = JsonNode.Parse(respText) as JsonObject ?? throw new DeskException("internal", "Remote host returned an empty pairing response.");
        if (!PairingProof.Same(PairingProof.Server(key), (string?)answer["serverProof"]))
            throw new DeskException("forbidden",
                "The remote host did not prove it knows the pairing code for this certificate. It may run an older PiSharp (update both PCs), or something between the two PCs answered for it.");
        var token = (string?)answer["token"] ?? throw new DeskException("internal", "Remote host returned no token.");
        var remoteName = !string.IsNullOrWhiteSpace(suggestedName) ? suggestedName.Trim() : ((string?)answer["name"] ?? uri.Host);
        var grantedScopes = (answer["scopes"] as JsonArray)?.Select(n => n?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList()
            ?? [.. NetworkScopes.All];

        var record = BuildNewPeer(remoteName, PeerRecord.KindDesktopHost, baseUrl, tlsMode,
            effectiveFp is null ? null : FormatCompactOrColon(effectiveFp), token, useRemoteGpuModels, autoAllowDelegation, grantedScopes);

        store.Update(doc => doc with { Peers = [.. doc.Peers, record] });
        await PollPeerAsync(record, cancellationToken).ConfigureAwait(false);
        ReconfigureDiscovery();
        NetworkChanged?.Invoke();
        CatalogChanged?.Invoke();
        return ToPeerView(record);
    }

    /// <summary>Adds a headless <c>pisharp durable serve</c> or token-authenticated Desktop Host manually.</summary>
    public async Task<PeerView> AddManualPeerAsync(string url, string token, string? name, string? tlsMode, string? certFingerprint,
        bool useRemoteGpuModels, bool autoAllowDelegation, CancellationToken cancellationToken)
    {
        var baseUrl = NormalizeBaseUrl(url);
        if (string.IsNullOrWhiteSpace(token))
            throw new DeskException("invalid", "A bearer token is required.");

        var uri = new Uri(baseUrl);
        var effectiveTls = string.IsNullOrWhiteSpace(tlsMode)
            ? (string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                ? (string.IsNullOrWhiteSpace(certFingerprint) ? PeerRecord.TlsSystemCa : PeerRecord.TlsPinned)
                : PeerRecord.TlsPlainHttp)
            : tlsMode.Trim().ToLowerInvariant();

        var effectiveFp = certFingerprint;
        if (effectiveTls == PeerRecord.TlsPinned && string.IsNullOrWhiteSpace(effectiveFp))
            effectiveFp = await NetworkCertStore.ProbeFingerprintAsync(uri, cancellationToken).ConfigureAwait(false);

        using var handler = NetworkCertStore.CreateHandler(effectiveTls, effectiveFp);
        using var http = new HttpClient(handler) { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());

        // Probe /v1/device first (supported by BOTH Desktop Host and headless pisharp durable serve).
        string detectedKind;
        string? remoteName = name?.Trim();
        using (var devResp = await http.GetAsync("v1/device", cancellationToken).ConfigureAwait(false))
        {
            var text = await devResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!devResp.IsSuccessStatusCode)
            {
                var msg = TryExtractErrorMessage(text) ?? $"Connection check failed (HTTP {(int)devResp.StatusCode}).";
                throw new DeskException(devResp.StatusCode == System.Net.HttpStatusCode.Unauthorized ? "unauthorized" : "unavailable", msg);
            }
            if (string.IsNullOrWhiteSpace(remoteName) && JsonNode.Parse(text) is JsonObject devObj)
                remoteName = (string?)devObj["name"];
        }

        // Probe /v1/desk/status to distinguish Desktop Host vs headless pisharp durable serve.
        using (var deskResp = await http.GetAsync("v1/desk/status", cancellationToken).ConfigureAwait(false))
        {
            detectedKind = deskResp.IsSuccessStatusCode ? PeerRecord.KindDesktopHost : PeerRecord.KindDurableDevice;
        }

        var record = BuildNewPeer(
            string.IsNullOrWhiteSpace(remoteName) ? uri.Host : remoteName!,
            detectedKind,
            baseUrl,
            effectiveTls,
            effectiveFp is null ? null : FormatCompactOrColon(effectiveFp),
            token.Trim(),
            useRemoteGpuModels && detectedKind == PeerRecord.KindDesktopHost,
            autoAllowDelegation,
            [.. NetworkScopes.All]);

        store.Update(doc => doc with { Peers = [.. doc.Peers, record] });
        await PollPeerAsync(record, cancellationToken).ConfigureAwait(false);
        NetworkChanged?.Invoke();
        CatalogChanged?.Invoke();
        return ToPeerView(record);
    }

    public PeerView UpdatePeer(string peerId, string? name, bool? useRemoteGpuModels, bool? autoAllowDelegation)
    {
        PeerRecord? updated = null;
        store.Update(doc =>
        {
            var list = doc.Peers.Select(p =>
            {
                if (p.Id != peerId) return p;
                updated = p with
                {
                    Name = string.IsNullOrWhiteSpace(name) ? p.Name : name.Trim(),
                    UseRemoteGpuModels = useRemoteGpuModels ?? p.UseRemoteGpuModels,
                    AutoAllowDelegation = autoAllowDelegation ?? p.AutoAllowDelegation,
                };
                return updated;
            }).ToList();
            return doc with { Peers = list };
        });
        if (updated is null) throw new DeskException("not_found", $"No peer \"{peerId}\".");
        InvalidateHandle(peerId);
        NetworkChanged?.Invoke();
        CatalogChanged?.Invoke();
        return ToPeerView(updated);
    }

    public void RemovePeer(string peerId)
    {
        var before = store.Current.Peers.Count;
        store.Update(doc => doc with { Peers = doc.Peers.Where(p => p.Id != peerId).ToList() });
        if (store.Current.Peers.Count == before) throw new DeskException("not_found", $"No peer \"{peerId}\".");
        InvalidateHandle(peerId);
        statuses.TryRemove(peerId, out _);
        NetworkChanged?.Invoke();
        CatalogChanged?.Invoke();
    }

    public async Task<PeerView> TestPeerAsync(string peerId, CancellationToken cancellationToken)
    {
        var peer = FindPeer(peerId) ?? throw new DeskException("not_found", $"No peer \"{peerId}\".");
        await PollPeerAsync(peer, cancellationToken).ConfigureAwait(false);
        return ToPeerView(peer);
    }

    // ─── Background Peer Health & Remote GPU Model Polling ──────────────────

    private async Task PollAllPeersAsync()
    {
        if (Volatile.Read(ref disposed) != 0) return;
        var peers = store.Current.Peers;
        if (peers.Count == 0) return;
        foreach (var peer in peers)
        {
            if (Volatile.Read(ref disposed) != 0) return;
            try { await PollPeerAsync(peer, CancellationToken.None).ConfigureAwait(false); }
            catch { /* Best effort periodic poll. */ }
        }
    }

    internal async Task PollPeerAsync(PeerRecord peer, CancellationToken cancellationToken)
    {
        var prev = statuses.GetValueOrDefault(peer.Id);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        PeerRuntimeStatus next;
        try
        {
            var handle = GetPeerHandle(peer.Id);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(6));

            if (peer.Kind == PeerRecord.KindDesktopHost)
            {
                using var statusResp = await handle.Http.GetAsync("v1/desk/status", cts.Token).ConfigureAwait(false);
                if (!statusResp.IsSuccessStatusCode)
                {
                    next = PeerRuntimeStatus.Offline($"HTTP {(int)statusResp.StatusCode}");
                }
                else
                {
                    var sObj = JsonNode.Parse(await statusResp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false)) as JsonObject;
                    var version = (string?)sObj?["version"];
                    var running = (int?)sObj?["threadsRunning"] ?? 0;
                    var waiting = (int?)sObj?["approvalsWaiting"] ?? 0;

                    string? gpuSummary = null;
                    long gpuTotal = 0, gpuFree = 0;
                    var remoteModels = new List<PeerRemoteModelInfo>();
                    try
                    {
                        using var lmResp = await handle.Http.GetAsync("v1/desk/local-models", cts.Token).ConfigureAwait(false);
                        if (lmResp.IsSuccessStatusCode)
                        {
                            var lmObj = JsonNode.Parse(await lmResp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false)) as JsonObject;
                            if (lmObj?["gpu"]?["devices"] is JsonArray devs && devs.Count > 0)
                            {
                                var devObjs = devs.OfType<JsonObject>().ToList();
                                gpuTotal = devObjs.Sum(d => (long?)d["totalMiB"] ?? 0);
                                gpuFree = devObjs.Sum(d => (long?)d["freeMiB"] ?? 0);
                                var firstName = (string?)devObjs[0]["name"] ?? "GPU";
                                gpuSummary = devObjs.Count == 1
                                    ? $"{firstName} ({gpuFree / 1024.0:0.0}/{gpuTotal / 1024.0:0.0} GB free)"
                                    : $"{devObjs.Count} GPUs ({gpuFree / 1024.0:0.0}/{gpuTotal / 1024.0:0.0} GB free)";
                            }
                            if (lmObj?["models"] is JsonArray mArr)
                            {
                                foreach (var item in mArr.OfType<JsonObject>())
                                {
                                    var cfg = item["config"] as JsonObject;
                                    var rt = item["runtime"] as JsonObject;
                                    var est = item["estimate"] as JsonObject;
                                    var id = (string?)cfg?["id"];
                                    if (string.IsNullOrWhiteSpace(id)) continue;
                                    remoteModels.Add(new PeerRemoteModelInfo(
                                        id,
                                        (string?)cfg?["name"] ?? id,
                                        (string?)cfg?["gguf"]?["quantization"] ?? "GGUF",
                                        (int?)cfg?["contextSize"] ?? 65536,
                                        (bool?)cfg?["reasoning"] ?? false,
                                        !string.IsNullOrWhiteSpace((string?)cfg?["mmprojPath"]),
                                        (string?)rt?["state"] ?? "unloaded",
                                        (long?)est?["totalMiB"] ?? 0));
                                }
                            }
                        }
                    }
                    catch { /* Optional GPU telemetry. */ }

                    next = new PeerRuntimeStatus(true, now, version, null, running, waiting, gpuSummary, gpuTotal, gpuFree, remoteModels);
                }
            }
            else
            {
                using var devResp = await handle.Http.GetAsync("v1/device", cts.Token).ConfigureAwait(false);
                if (!devResp.IsSuccessStatusCode)
                {
                    next = PeerRuntimeStatus.Offline($"HTTP {(int)devResp.StatusCode}");
                }
                else
                {
                    var dObj = JsonNode.Parse(await devResp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false)) as JsonObject;
                    var version = (string?)dObj?["version"] ?? (string?)dObj?["apiVersion"];
                    var running = 0;
                    try
                    {
                        using var treeResp = await handle.Http.GetAsync("v1/tree", cts.Token).ConfigureAwait(false);
                        if (treeResp.IsSuccessStatusCode && JsonNode.Parse(await treeResp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false)) is JsonObject treeObj &&
                            treeObj["sessions"] is JsonArray sessArr)
                        {
                            foreach (var sess in sessArr.OfType<JsonObject>())
                            {
                                if (sess["agents"] is JsonArray ags && ags.OfType<JsonObject>().Any(a => (bool?)a["busy"] == true))
                                    running++;
                            }
                        }
                    }
                    catch { /* Optional tree count. */ }
                    next = new PeerRuntimeStatus(true, now, version, null, running, 0, null, 0, 0, []);
                }
            }
        }
        catch (Exception error)
        {
            next = PeerRuntimeStatus.Offline(error.Message);
        }

        statuses[peer.Id] = next;
        var modelsChanged = !ModelsEqual(prev?.LocalModels, next.LocalModels);
        var stateChanged = prev is null || prev.Online != next.Online || prev.ThreadsRunning != next.ThreadsRunning ||
            prev.ApprovalsWaiting != next.ApprovalsWaiting || prev.GpuSummary != next.GpuSummary || modelsChanged;
        if (stateChanged) NetworkChanged?.Invoke();
        if (modelsChanged) CatalogChanged?.Invoke();
    }

    private static bool ModelsEqual(IReadOnlyList<PeerRemoteModelInfo>? a, IReadOnlyList<PeerRemoteModelInfo>? b)
    {
        var la = a ?? [];
        var lb = b ?? [];
        if (la.Count != lb.Count) return false;
        for (var i = 0; i < la.Count; i++)
        {
            if (la[i].Id != lb[i].Id || la[i].Name != lb[i].Name || la[i].ContextSize != lb[i].ContextSize ||
                la[i].Reasoning != lb[i].Reasoning || la[i].Vision != lb[i].Vision)
                return false;
        }
        return true;
    }

    private PeerRecord BuildNewPeer(string name, string kind, string baseUrl, string tlsMode, string? certFingerprint,
        string plainToken, bool useRemoteGpuModels, bool autoAllowDelegation, IReadOnlyList<string> scopes)
    {
        var existingSlugs = store.Current.Peers.Select(p => p.Slug).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var baseSlug = Slugify(name);
        var slug = baseSlug;
        var n = 2;
        while (existingSlugs.Contains(slug)) slug = $"{baseSlug}-{n++}";

        return new PeerRecord
        {
            Id = "peer_" + Guid.NewGuid().ToString("N")[..10],
            Slug = slug,
            Name = name,
            Kind = kind,
            BaseUrl = baseUrl,
            TlsMode = tlsMode,
            CertFingerprint = certFingerprint,
            ProtectedToken = store.ProtectToken(plainToken),
            UseRemoteGpuModels = useRemoteGpuModels,
            AutoAllowDelegation = autoAllowDelegation,
            Scopes = scopes,
            AddedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
    }

    private void InvalidateHandle(string peerId)
    {
        if (handles.TryRemove(peerId, out var old)) old.Dispose();
    }

    private static string PickAdvertisedHost(string bindAddress)
    {
        if (!string.IsNullOrWhiteSpace(bindAddress) && bindAddress is not ("0.0.0.0" or "::" or "*" or "+"))
            return bindAddress;
        return NetworkCertStore.LocalIpAddresses().FirstOrDefault() ?? "127.0.0.1";
    }

    private static string NormalizeBaseUrl(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) throw new DeskException("invalid", "A peer URL is required.");
        var text = raw.Trim();
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(uri.Host))
            throw new DeskException("invalid", $"\"{raw}\" is not a valid http:// or https:// URL.");
        return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    private static string FormatCompactOrColon(string fp)
    {
        var hex = NetworkCertStore.NormalizeFingerprint(fp);
        if (hex.Length < 2) return hex;
        return string.Join(':', Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(i * 2, 2)));
    }

    private static string? TryExtractErrorMessage(string body)
    {
        try
        {
            if (JsonNode.Parse(body) is JsonObject obj && obj["error"] is JsonObject err && (string?)err["message"] is { Length: > 0 } msg)
                return msg;
        }
        catch { }
        return null;
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonSlugChars();

    private static string Slugify(string name)
    {
        var s = NonSlugChars().Replace((name ?? "peer").Trim().ToLowerInvariant(), "-").Trim('-');
        if (s.Length == 0) s = "peer";
        return s.Length > 28 ? s[..28].TrimEnd('-') : s;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await pollTimer.DisposeAsync().ConfigureAwait(false);
        discovery.Dispose();
        foreach (var (_, handle) in handles) handle.Dispose();
        handles.Clear();
        certs.Dispose();
    }
}
