// Client methods for /v1/desk/network (docs/desktop-host-api.md, section 9).
using System.Text.Json.Nodes;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.Services;

public sealed partial class DeskClient
{
    /// <summary><c>GET /v1/desk/network</c>: network settings, cert fingerprint, pairing offer, clients, discovered peers, and configured peers.</summary>
    public async Task<NetworkSnapshotDto> NetworkAsync(CancellationToken cancellationToken = default) =>
        DeskJson.Read<NetworkSnapshotDto>(await device.GetAsync("/v1/desk/network", cancellationToken: cancellationToken).ConfigureAwait(false)) ?? new();

    /// <summary><c>PUT /v1/desk/network/settings</c>: updates network listener, LAN discovery, GPU sharing, and delegation settings.</summary>
    public async Task<NetworkSnapshotDto> SaveNetworkSettingsAsync(NetworkSettingsDto settings, CancellationToken cancellationToken = default) =>
        DeskJson.Read<NetworkSnapshotDto>(await device.SendAsync(HttpMethod.Put, "/v1/desk/network/settings", DeskJson.Write(settings), cancellationToken: cancellationToken).ConfigureAwait(false))
        ?? new();

    /// <summary><c>POST /v1/desk/network/pair/start</c>: opens a 5-minute single-use 6-digit pairing offer.</summary>
    public async Task<PairingOfferDto> StartPairingAsync(IReadOnlyList<string> scopes, CancellationToken cancellationToken = default) =>
        DeskJson.Read<PairingOfferDto>(await device.SendAsync(HttpMethod.Post, "/v1/desk/network/pair/start",
            new JsonObject { ["scopes"] = new JsonArray([.. scopes.Select(s => JsonValue.Create(s))]) }, cancellationToken: cancellationToken).ConfigureAwait(false))
        ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no pairing offer.");

    /// <summary><c>POST /v1/desk/network/pair/cancel</c>: closes the active pairing offer.</summary>
    public Task CancelPairingAsync(CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Post, "/v1/desk/network/pair/cancel", new JsonObject(), cancellationToken: cancellationToken);

    /// <summary><c>POST /v1/desk/network/clients/{id}/revoke</c>: revokes an inbound paired client token.</summary>
    public Task RevokeClientAsync(string clientId, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Post, $"/v1/desk/network/clients/{Uri.EscapeDataString(clientId)}/revoke", new JsonObject(), cancellationToken: cancellationToken);

    /// <summary><c>DELETE /v1/desk/network/clients/{id}</c>: removes an inbound paired client entry.</summary>
    public Task DeleteClientAsync(string clientId, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Delete, "/v1/desk/network/clients/" + Uri.EscapeDataString(clientId), cancellationToken: cancellationToken);

    /// <summary><c>POST /v1/desk/network/peers/pair</c>: pairs with another PiSharp Desktop Host using a pairing string or URL + 6-digit code.</summary>
    public async Task<PeerViewDto> PairWithPeerAsync(string urlOrPairString, string? code, string? certFingerprint, string? name,
        bool useRemoteGpuModels = true, bool autoAllowDelegation = false, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject
        {
            ["url"] = urlOrPairString,
            ["useRemoteGpuModels"] = useRemoteGpuModels,
            ["autoAllowDelegation"] = autoAllowDelegation,
        };
        if (!string.IsNullOrWhiteSpace(code)) body["code"] = code.Trim();
        if (!string.IsNullOrWhiteSpace(certFingerprint)) body["certFingerprint"] = certFingerprint.Trim();
        if (!string.IsNullOrWhiteSpace(name)) body["name"] = name.Trim();
        return DeskJson.Read<PeerViewDto>(await device.SendAsync(HttpMethod.Post, "/v1/desk/network/peers/pair", body,
            timeout: TimeSpan.FromSeconds(25), cancellationToken: cancellationToken).ConfigureAwait(false))
            ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no paired peer.");
    }

    /// <summary><c>POST /v1/desk/network/peers/manual</c>: connects to a headless <c>pisharp durable serve</c> or pre-shared token host.</summary>
    public async Task<PeerViewDto> AddManualPeerAsync(string url, string token, string? name, string? tlsMode, string? certFingerprint,
        bool useRemoteGpuModels = true, bool autoAllowDelegation = false, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject
        {
            ["url"] = url.Trim(),
            ["token"] = token.Trim(),
            ["useRemoteGpuModels"] = useRemoteGpuModels,
            ["autoAllowDelegation"] = autoAllowDelegation,
        };
        if (!string.IsNullOrWhiteSpace(name)) body["name"] = name.Trim();
        if (!string.IsNullOrWhiteSpace(tlsMode)) body["tlsMode"] = tlsMode.Trim();
        if (!string.IsNullOrWhiteSpace(certFingerprint)) body["certFingerprint"] = certFingerprint.Trim();
        return DeskJson.Read<PeerViewDto>(await device.SendAsync(HttpMethod.Post, "/v1/desk/network/peers/manual", body,
            timeout: TimeSpan.FromSeconds(25), cancellationToken: cancellationToken).ConfigureAwait(false))
            ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no peer.");
    }

    /// <summary><c>PATCH /v1/desk/network/peers/{id}</c>: updates a configured peer's name or GPU/delegation flags.</summary>
    public async Task<PeerViewDto> UpdatePeerAsync(string peerId, string? name = null, bool? useRemoteGpuModels = null, bool? autoAllowDelegation = null,
        CancellationToken cancellationToken = default)
    {
        var body = new JsonObject();
        if (name is not null) body["name"] = name;
        if (useRemoteGpuModels is { } gpu) body["useRemoteGpuModels"] = gpu;
        if (autoAllowDelegation is { } del) body["autoAllowDelegation"] = del;
        return DeskJson.Read<PeerViewDto>(await device.SendAsync(HttpMethod.Patch, "/v1/desk/network/peers/" + Uri.EscapeDataString(peerId), body, cancellationToken: cancellationToken).ConfigureAwait(false))
            ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no updated peer.");
    }

    /// <summary><c>DELETE /v1/desk/network/peers/{id}</c>: removes a configured peer.</summary>
    public Task RemovePeerAsync(string peerId, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Delete, "/v1/desk/network/peers/" + Uri.EscapeDataString(peerId), cancellationToken: cancellationToken);

    /// <summary><c>POST /v1/desk/network/peers/{id}/test</c>: tests reachability and refreshes remote status &amp; GPU models.</summary>
    public async Task<PeerViewDto> TestPeerAsync(string peerId, CancellationToken cancellationToken = default) =>
        DeskJson.Read<PeerViewDto>(await device.SendAsync(HttpMethod.Post, $"/v1/desk/network/peers/{Uri.EscapeDataString(peerId)}/test", new JsonObject(),
            timeout: TimeSpan.FromSeconds(15), cancellationToken: cancellationToken).ConfigureAwait(false))
        ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no peer status.");
}
