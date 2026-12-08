// Multi-host HTTP + SSE reverse proxy for paired Desktop Hosts AND transparent Desk-API adapter for headless `pisharp durable serve` peers.
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace PiSharp.Desktop.Host.Network;

/// <summary>Proxies <c>/v1/desk/network/peers/{peerId}/proxy/{**rest}</c> with pinned TLS and adapts headless durable devices to /v1/desk.</summary>
internal static class PeerProxy
{
    public static async Task<IResult> ForwardAsync(NetworkManager network, string peerId, string rest, HttpContext http)
    {
        var handle = network.GetPeerHandle(peerId);
        var cleanPath = (rest ?? "").TrimStart('/');
        var query = http.Request.QueryString.HasValue ? http.Request.QueryString.Value : "";

        // Headless `pisharp durable serve` instances implement /v1/* directly but not /v1/desk/*.
        if (handle.Peer.Kind == PeerRecord.KindDurableDevice && cleanPath.StartsWith("v1/desk", StringComparison.OrdinalIgnoreCase))
            return await HandleDurableDeviceDeskAsync(handle, cleanPath, http).ConfigureAwait(false);

        return await ForwardRawAsync(handle, cleanPath + query, http).ConfigureAwait(false);
    }

    private static async Task<IResult> ForwardRawAsync(PeerConnectionHandle handle, string relativeUrl, HttpContext http)
    {
        using var req = new HttpRequestMessage(new HttpMethod(http.Request.Method), relativeUrl);
        if (http.Request.Headers.TryGetValue("Idempotency-Key", out var idem) && !string.IsNullOrEmpty(idem))
            req.Headers.TryAddWithoutValidation("Idempotency-Key", idem.ToString());
        if (http.Request.Headers.Accept.Count > 0)
            req.Headers.TryAddWithoutValidation("Accept", http.Request.Headers.Accept.ToString());

        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method) && !HttpMethods.IsDelete(http.Request.Method))
        {
            using var ms = new MemoryStream();
            await http.Request.Body.CopyToAsync(ms, http.RequestAborted).ConfigureAwait(false);
            if (ms.Length > 0)
            {
                req.Content = new ByteArrayContent(ms.ToArray());
                req.Content.Headers.ContentType = MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var ct)
                    ? ct : new MediaTypeHeaderValue("application/json");
            }
        }

        HttpResponseMessage upstream;
        try
        {
            upstream = await handle.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, http.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !http.RequestAborted.IsCancellationRequested)
        {
            throw new DeskException("unavailable", $"Peer \"{handle.Peer.Name}\" is unreachable: {error.Message}");
        }

        using (upstream)
        {
            http.Response.StatusCode = (int)upstream.StatusCode;
            var contentType = upstream.Content.Headers.ContentType?.ToString();
            if (!string.IsNullOrEmpty(contentType)) http.Response.ContentType = contentType;
            var isSse = contentType is not null && contentType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);
            if (isSse)
            {
                http.Response.Headers.CacheControl = "no-cache";
                http.Response.Headers["X-Accel-Buffering"] = "no";
            }

            await http.Response.StartAsync(http.RequestAborted).ConfigureAwait(false);
            await using var stream = await upstream.Content.ReadAsStreamAsync(http.RequestAborted).ConfigureAwait(false);
            var buffer = new byte[isSse ? 4096 : 16384];
            int read;
            while ((read = await stream.ReadAsync(buffer, http.RequestAborted).ConfigureAwait(false)) > 0)
            {
                await http.Response.Body.WriteAsync(buffer.AsMemory(0, read), http.RequestAborted).ConfigureAwait(false);
                if (isSse) await http.Response.Body.FlushAsync(http.RequestAborted).ConfigureAwait(false);
            }
            return Results.Empty;
        }
    }

    // ─── Desk-API Adapter for Headless `pisharp durable serve` Peers ────────

    private static async Task<IResult> HandleDurableDeviceDeskAsync(PeerConnectionHandle handle, string cleanPath, HttpContext http)
    {
        var sub = cleanPath["v1/desk".Length..].TrimStart('/');
        var method = http.Request.Method;
        var ct = http.RequestAborted;

        if (HttpMethods.IsGet(method))
        {
            return sub switch
            {
                "status" => DeskRoutes.JsonResult(await BuildDurableStatusAsync(handle, ct).ConfigureAwait(false)),
                "projects" => DeskRoutes.JsonResult(await BuildDurableProjectsAsync(handle, ct).ConfigureAwait(false)),
                "threads" => DeskRoutes.JsonResult(await BuildDurableThreadsAsync(handle, ct).ConfigureAwait(false)),
                "approvals" => DeskRoutes.JsonResult(Array.Empty<DeskApproval>()),
                "models" => DeskRoutes.JsonResult(new DeskModels([], null)),
                "accounts" => DeskRoutes.JsonResult(Array.Empty<DeskAccount>()),
                "local-models" => DeskRoutes.JsonResult(new JsonObject
                {
                    ["settings"] = new JsonObject(),
                    ["binary"] = new JsonObject { ["found"] = false, ["error"] = "Headless durable device (no local-models API)." },
                    ["gpu"] = new JsonObject { ["source"] = "none", ["available"] = false, ["devices"] = new JsonArray(), ["processes"] = new JsonArray() },
                    ["models"] = new JsonArray(),
                }),
                "events" => await StreamDurableDeskEventsAsync(handle, http).ConfigureAwait(false),
                _ => throw new DeskException("not_found", $"Headless durable device \"{handle.Peer.Name}\" does not implement /v1/desk/{sub}."),
            };
        }

        if (HttpMethods.IsPost(method) && sub == "threads")
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var projectId = (string?)body["projectId"];
            var projects = await BuildDurableProjectsAsync(handle, ct).ConfigureAwait(false);
            var cwd = projects.FirstOrDefault(p => p.Id == projectId)?.Path ?? projects.FirstOrDefault()?.Path ?? ".";
            var createBody = new JsonObject { ["cwd"] = cwd };
            if (body["name"] is JsonValue nameVal) createBody["name"] = nameVal.DeepClone();
            if (body["model"] is JsonObject modelObj) createBody["model"] = modelObj.DeepClone();
            if (body["thinkingLevel"] is JsonValue thVal) createBody["thinkingLevel"] = thVal.DeepClone();

            using var resp = await handle.Http.PostAsync("v1/sessions",
                new StringContent(createBody.ToJsonString(), Encoding.UTF8, "application/json"), ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw new DeskException("invalid", $"Remote session create failed ({(int)resp.StatusCode}): {text}");
            var created = JsonNode.Parse(text) as JsonObject ?? [];
            var sessionId = (string?)created["id"] ?? "";
            if ((string?)body["firstMessage"] is { Length: > 0 } msg && sessionId.Length > 0)
            {
                var sendBody = new JsonObject { ["content"] = msg, ["requestId"] = "desk-first-" + Guid.NewGuid().ToString("N")[..8] };
                using var _ = await handle.Http.PostAsync($"v1/sessions/{Uri.EscapeDataString(sessionId)}/agents/1/messages",
                    new StringContent(sendBody.ToJsonString(), Encoding.UTF8, "application/json"), ct).ConfigureAwait(false);
            }
            var threads = await BuildDurableThreadsAsync(handle, ct).ConfigureAwait(false);
            var found = threads.FirstOrDefault(t => t.SessionId == sessionId)
                ?? new DeskThread(sessionId, 1, ProjectIdOf(cwd), (string?)created["name"] ?? sessionId, cwd, "in-place", null, null, null,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), false, false, null, null, null);
            return DeskRoutes.JsonResult(found);
        }

        if (HttpMethods.IsPatch(method) && sub.StartsWith("threads/", StringComparison.Ordinal))
        {
            var sessionId = Uri.UnescapeDataString(sub["threads/".Length..]);
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            if ((string?)body["name"] is { Length: > 0 } newName)
            {
                using var req = new HttpRequestMessage(HttpMethod.Patch, $"v1/sessions/{Uri.EscapeDataString(sessionId)}")
                {
                    Content = new StringContent(new JsonObject { ["name"] = newName }.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                using var _ = await handle.Http.SendAsync(req, ct).ConfigureAwait(false);
            }
            var threads = await BuildDurableThreadsAsync(handle, ct).ConfigureAwait(false);
            return DeskRoutes.JsonResult(threads.FirstOrDefault(t => t.SessionId == sessionId)
                ?? throw new DeskException("not_found", $"No thread {sessionId}."));
        }

        if (HttpMethods.IsDelete(method) && sub.StartsWith("threads/", StringComparison.Ordinal))
        {
            var sessionId = Uri.UnescapeDataString(sub["threads/".Length..]);
            using var resp = await handle.Http.DeleteAsync($"v1/sessions/{Uri.EscapeDataString(sessionId)}", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw new DeskException("invalid", $"Remote archive failed ({(int)resp.StatusCode}).");
            return Results.NoContent();
        }

        throw new DeskException("not_found", $"Headless durable device \"{handle.Peer.Name}\" does not support {method} /v1/desk/{sub}.");
    }

    private static async Task<DeskStatus> BuildDurableStatusAsync(PeerConnectionHandle handle, CancellationToken ct)
    {
        var dev = await GetJsonAsync(handle, "v1/device", ct).ConfigureAwait(false);
        var threads = await BuildDurableThreadsAsync(handle, ct).ConfigureAwait(false);
        return new DeskStatus(
            (string?)dev?["version"] ?? (string?)dev?["apiVersion"] ?? "durable",
            0,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            (string?)dev?["name"] ?? handle.Peer.Name,
            false,
            false,
            false,
            threads.Count(t => t.Busy),
            0);
    }

    private static async Task<IReadOnlyList<DeskProject>> BuildDurableProjectsAsync(PeerConnectionHandle handle, CancellationToken ct)
    {
        var dev = await GetJsonAsync(handle, "v1/device", ct).ConfigureAwait(false);
        var tree = await GetJsonAsync(handle, "v1/tree", ct).ConfigureAwait(false);
        var paths = new List<string>();
        void AddPath(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            var clean = p.Trim();
            if (!paths.Contains(clean, StringComparer.OrdinalIgnoreCase)) paths.Add(clean);
        }
        if (dev?["startDirs"] is JsonArray starts) foreach (var s in starts) AddPath((string?)s);
        if (tree?["sessions"] is JsonArray sessions) foreach (var s in sessions.OfType<JsonObject>()) AddPath((string?)s["cwd"]);
        if (paths.Count == 0) paths.Add("/");

        return [.. paths.Select(p =>
        {
            var trimmed = p.TrimEnd('/', '\\');
            var label = Path.GetFileName(trimmed);
            if (string.IsNullOrEmpty(label)) label = p;
            return new DeskProject(ProjectIdOf(p), label, p, false, null);
        })];
    }

    private static async Task<IReadOnlyList<DeskThread>> BuildDurableThreadsAsync(PeerConnectionHandle handle, CancellationToken ct)
    {
        var tree = await GetJsonAsync(handle, "v1/tree", ct).ConfigureAwait(false);
        var list = new List<DeskThread>();
        if (tree?["sessions"] is JsonArray sessions)
        {
            foreach (var s in sessions.OfType<JsonObject>())
            {
                var id = (string?)s["id"] ?? "";
                if (id.Length == 0) continue;
                var cwd = (string?)s["cwd"] ?? "/";
                var name = (string?)s["name"] ?? id;
                var created = (long?)s["createdAt"] ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long agentId = 1;
                var busy = false;
                if (s["agents"] is JsonArray agents)
                {
                    var agObjs = agents.OfType<JsonObject>().ToList();
                    if (agObjs.Count > 0)
                    {
                        agentId = (long?)agObjs[0]["id"] ?? 1;
                        busy = agObjs.Any(a => (bool?)a["busy"] == true);
                    }
                }
                DeskModelRef? model = s["model"] is JsonObject m && (string?)m["provider"] is { Length: > 0 } prov && (string?)m["modelId"] is { Length: > 0 } mid
                    ? new DeskModelRef(prov, mid) : null;
                list.Add(new DeskThread(id, agentId, ProjectIdOf(cwd), name, cwd, "in-place", null, null, null, created, busy, false, null, null, model));
            }
        }
        return list;
    }

    private static async Task<IResult> StreamDurableDeskEventsAsync(PeerConnectionHandle handle, HttpContext http)
    {
        var ct = http.RequestAborted;
        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        await http.Response.StartAsync(ct).ConfigureAwait(false);

        async Task EmitSnapshotAsync()
        {
            var threads = await BuildDurableThreadsAsync(handle, ct).ConfigureAwait(false);
            var status = await BuildDurableStatusAsync(handle, ct).ConfigureAwait(false);
            await WriteSseAsync(http, "approvals", new JsonArray(), ct).ConfigureAwait(false);
            await WriteSseAsync(http, "threads", DeskJson.ToNode(threads), ct).ConfigureAwait(false);
            await WriteSseAsync(http, "status", DeskJson.ToNode(status), ct).ConfigureAwait(false);
            await WriteSseAsync(http, "tasks", new JsonObject(), ct).ConfigureAwait(false);
        }

        await EmitSnapshotAsync().ConfigureAwait(false);

        using var req = new HttpRequestMessage(HttpMethod.Get, "v1/events");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        try
        {
            using var resp = await handle.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            await using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(body, Encoding.UTF8);
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) break;
                if (line.StartsWith(": ping", StringComparison.Ordinal))
                {
                    await http.Response.WriteAsync(": ping\n\n", ct).ConfigureAwait(false);
                    await http.Response.Body.FlushAsync(ct).ConfigureAwait(false);
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    var threads = await BuildDurableThreadsAsync(handle, ct).ConfigureAwait(false);
                    var status = await BuildDurableStatusAsync(handle, ct).ConfigureAwait(false);
                    await WriteSseAsync(http, "threads", DeskJson.ToNode(threads), ct).ConfigureAwait(false);
                    await WriteSseAsync(http, "status", DeskJson.ToNode(status), ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        return Results.Empty;
    }

    private static async Task WriteSseAsync(HttpContext http, string kind, JsonNode data, CancellationToken ct)
    {
        var payload = $"event: {kind}\ndata: {data.ToJsonString(DeskJson.Options)}\n\n";
        await http.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(payload), ct).ConfigureAwait(false);
        await http.Response.Body.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<JsonObject?> GetJsonAsync(PeerConnectionHandle handle, string path, CancellationToken ct)
    {
        using var resp = await handle.Http.GetAsync(path, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new DeskException("unavailable", $"Remote durable device returned HTTP {(int)resp.StatusCode} for /{path}.");
        return JsonNode.Parse(text) as JsonObject;
    }

    private static string ProjectIdOf(string path) =>
        "rproj_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.Trim().ToLowerInvariant())))[..10].ToLowerInvariant();
}
