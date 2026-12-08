// Desktop Host /v1/desk/network routes (docs/desktop-host-api.md, section 9):
// Network settings, one-time 6-digit pairing handshake, inbound paired client management, LAN discovery, outbound peer CRUD, and multi-host proxy.
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using PiSharp.Desktop.Host.Network;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.Host;

/// <summary>Maps <c>/v1/desk/network</c>.</summary>
internal static class DeskNetwork
{
    public static void Map(Desk desk, RouteGroupBuilder deskGroup)
    {
        var group = deskGroup.MapGroup("/network");
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context).ConfigureAwait(false);
        });

        group.MapGet("", () => Json(desk.Network.Snapshot()));

        group.MapPut("/settings", async Task<IResult> (HttpContext http) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var settings = body.Deserialize<NetworkSettings>(DeskJson.Options)
                ?? throw new DeskException(DurableErrorCodes.Invalid, "Send a network settings JSON object.");
            return Json(desk.Network.UpdateSettings(settings));
        });

        // Pairing host side (root-token only).
        group.MapPost("/pair/start", async Task<IResult> (HttpContext http) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var scopes = (body["scopes"] as JsonArray)?.Select(n => n?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList();
            return Json(desk.Network.StartPairing(scopes));
        });
        group.MapPost("/pair/cancel", () =>
        {
            desk.Network.CancelPairing();
            return Results.NoContent();
        });

        // Pairing public handshake (allowed without bearer token by DeskRoutes filter; guarded by single-use 6-digit code).
        group.MapPost("/pair", async Task<IResult> (HttpContext http) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var code = ReadString(body, "code") ?? throw new DeskException(DurableErrorCodes.Invalid, "code is required.");
            var clientName = ReadString(body, "clientName") ?? "Remote PiSharp";
            var deviceId = ReadString(body, "deviceId");
            var requestedScopes = (body["requestedScopes"] as JsonArray)?.Select(n => n?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList();
            return Json(desk.Network.RedeemPairing(code, clientName, deviceId, requestedScopes));
        });

        // Inbound paired clients.
        group.MapPatch("/clients/{id}", async Task<IResult> (HttpContext http, string id) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var scopes = (body["scopes"] as JsonArray)?.Select(n => n?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList()
                ?? throw new DeskException(DurableErrorCodes.Invalid, "scopes array is required.");
            return Json(desk.Network.UpdateClientScopes(id, scopes));
        });
        group.MapPost("/clients/{id}/revoke", (string id) =>
        {
            desk.Network.RevokeClient(id);
            return Results.NoContent();
        });
        group.MapDelete("/clients/{id}", (string id) =>
        {
            desk.Network.DeleteClient(id);
            return Results.NoContent();
        });

        // Outbound peers.
        group.MapPost("/peers/pair", async Task<IResult> (HttpContext http) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var urlOrPair = ReadString(body, "pairString") ?? ReadString(body, "url")
                ?? throw new DeskException(DurableErrorCodes.Invalid, "url or pairString is required.");
            var code = ReadString(body, "code");
            var fp = ReadString(body, "certFingerprint");
            var name = ReadString(body, "name");
            var useGpu = ReadBool(body, "useRemoteGpuModels") ?? true;
            var autoDel = ReadBool(body, "autoAllowDelegation") ?? false;
            return Json(await desk.Network.PairWithPeerAsync(urlOrPair, code, fp, name, useGpu, autoDel, http.RequestAborted).ConfigureAwait(false));
        });

        group.MapPost("/peers/manual", async Task<IResult> (HttpContext http) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var url = ReadString(body, "url") ?? throw new DeskException(DurableErrorCodes.Invalid, "url is required.");
            var token = ReadString(body, "token") ?? throw new DeskException(DurableErrorCodes.Invalid, "token is required.");
            var name = ReadString(body, "name");
            var tlsMode = ReadString(body, "tlsMode");
            var fp = ReadString(body, "certFingerprint");
            var useGpu = ReadBool(body, "useRemoteGpuModels") ?? true;
            var autoDel = ReadBool(body, "autoAllowDelegation") ?? false;
            return Json(await desk.Network.AddManualPeerAsync(url, token, name, tlsMode, fp, useGpu, autoDel, http.RequestAborted).ConfigureAwait(false));
        });

        group.MapPatch("/peers/{id}", async Task<IResult> (HttpContext http, string id) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            return Json(desk.Network.UpdatePeer(id, ReadString(body, "name"), ReadBool(body, "useRemoteGpuModels"), ReadBool(body, "autoAllowDelegation")));
        });

        group.MapDelete("/peers/{id}", (string id) =>
        {
            desk.Network.RemovePeer(id);
            return Results.NoContent();
        });

        group.MapPost("/peers/{id}/test", async Task<IResult> (HttpContext http, string id) =>
            Json(await desk.Network.TestPeerAsync(id, http.RequestAborted).ConfigureAwait(false)));

        // Multi-host HTTP + SSE proxy (root-token only; uses DPAPI-stored peer token & pinned TLS).
        group.Map("/peers/{id}/proxy/{**rest}", async Task<IResult> (HttpContext http, string id, string? rest) =>
            await PeerProxy.ForwardAsync(desk.Network, id, rest ?? "", http).ConfigureAwait(false));
    }

    private static string? ReadString(JsonObject body, string name) =>
        body[name] switch
        {
            null => null,
            JsonValue value when value.TryGetValue<string>(out var text) => text,
            _ => throw new DeskException(DurableErrorCodes.Invalid, $"{name} must be a string."),
        };

    private static bool? ReadBool(JsonObject body, string name) =>
        body[name] switch
        {
            null => null,
            JsonValue value when value.TryGetValue<bool>(out var flag) => flag,
            _ => throw new DeskException(DurableErrorCodes.Invalid, $"{name} must be true or false."),
        };

    private static IResult Json<T>(T value, int status = 200) => Results.Json(value, DeskJson.Options, statusCode: status);
}
