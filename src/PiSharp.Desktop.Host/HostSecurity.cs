// Security review 2026-12-17 (M2, M5): who may do what on the host, beyond the bearer token.
//
// The root token (<data>\token) is a shell for whoever holds it, and the agent runs as the same user, so it can read the token like any other
// file. The token therefore still opens everything a script or an outside MCP client needs (threads, projects, tasks, MCP servers, the CLI),
// but not the decisions that let an agent widen its own permissions:
//   - answering a tool approval, a plan review, a job approval or a harness question (POST /v1/desk/approvals/{id}, /interactions, ...);
//   - a thread's accessMode looser than "ask" (PATCH /v1/desk/threads/{id}, POST /v1/desk/threads), Settings › Tools (approval mode and
//     allow list), the outside-clients switch and computer use's settings and per-thread or per-task choices;
//   - anything written to a paired peer through the host switcher proxy (/v1/desk/network/peers/{id}/proxy/..., any method but GET);
//   - trust and command lines: adding, replacing or patching an MCP server (POST, PUT, PATCH /v1/desk/mcp/servers[/{name}]: a user server
//     is trusted, and so runs its command, as soon as it is saved, and PATCH sets trust and "allow" policies; the trust lives in McpHub, so
//     the gate can't store a token-only add as untrusted and refuses it instead), trusting a script tool (PATCH /v1/desk/script-tools/{name}),
//     trusting a project for external harnesses (PUT /v1/desk/harnesses/trust/{projectId}) and the harness settings, whose binary path and
//     extra arguments are a command line (PUT /v1/desk/settings/harnesses);
//   - an Agent Task whose approvals would be looser than "ask" (mode auto-allow, or any allow rule): POST /v1/tasks with such approvals,
//     and PATCH /v1/tasks/{id} that sets them or changes anything but enabled and name of a task that has them (TaskChangeNeedsAppKey). A
//     task that asks before every write still works with the token alone, and so does running, pausing or deleting any task.
// The same rules hold for an outside client's tools on /v1/desk/mcp (DeskMcpEndpoint), which only the root token opens.
// Round 3 of the review added what runs a program, changes a path or argument that later runs, or hands out a credential:
//   - importing MCP servers (POST /v1/desk/mcp/import): an import into the user scope is trusted and starts at once, and McpHub has no
//     untrusted state for user servers, so a token-only import is refused rather than stored untrusted;
//   - local models: PUT /v1/desk/local-models/settings (serverBinaryPath runs on the next GET /v1/desk/local-models) and POST
//     /v1/desk/local-models (model paths and extraArgs go on llama-server's command line);
//   - provider keys and custom providers: an API key or a models.json value that starts with "!" is a shell command (ConfigValueResolver),
//     and a provider's base URL receives the key: POST /v1/desk/accounts/api-key, POST /v1/desk/custom-providers, its /import, /overrides
//     and /test (a draft) routes;
//   - pairing and peers: POST /v1/desk/network/pair/start (it returns the code; GET /v1/desk/network hides the code without the key), PUT
//     /v1/desk/network/settings (listening, delegation, GPU sharing), PATCH /v1/desk/network/clients/{id} (a client's scopes) and the
//     outbound peers (POST /v1/desk/network/peers/pair and /peers/manual, PATCH /v1/desk/network/peers/{id}: auto-allowed delegation sends
//     work, and remote GPU models send prompts, to that peer);
//   - POST /v1/trigger-credentials (a credential the network listener accepts) and POST /v1/sessions/{s}/judgments/{id}/decision (a
//     person's decision, like an approval).
// Round 4: threads that run tools without asking.
//   - A thread or session made without the app key and without an access mode asks, whatever Settings › Tools says: POST /v1/desk/threads
//     stores "ask" (DeskRoutes), POST /v1/sessions gets "ask" before its answer leaves the host (AfterCreateAsync below), and desk_start_thread
//     over /v1/desk/mcp sends "ask". With the key the app's threads still follow the global mode.
//   - Work sent to a session that runs without asking (Desk.RunsWithoutAsking: its access mode, an active task run's approvals, else the
//     global mode) needs the key with the root token: RunRoutes, the routes that start or continue a run (messages, which also steer and
//     queue follow-ups, jobs, research, source checks, judgments, artifact actions, task signals, an external harness thread's messages).
//     So an agent in an "ask" thread can't hand commands to an "auto" one, and outside MCP clients can't drive Full-access threads. A peer's
//     token is judged by PeerScopes instead.
// Those need the app session key as well, in the X-PiSharp-App-Key header. The key lives only in memory, in the app and in the host (as a
// hash). The host learns it in one of two ways, and neither leaves it in a file:
//   1. The app that starts the host passes --app-key-stdin and writes the key on the host's standard input (HostConnection.LaunchDetached).
//   2. An app that finds a host already running (autostart at sign-in, an app restart) claims a session with POST /v1/desk/app-session
//      {key} and the root token. The host answers only when the caller's process is PiSharp.Desktop.exe from the host's own folder (the
//      published layout): on Windows it looks up the TCP peer's process (GetExtendedTcpTable) and its image path. A claim replaces the
//      previous key. Elsewhere, and in a development layout, claims are refused and the app can still start (or restart) the host itself.
// So a curl or PowerShell call that holds the root token gets 403 forbidden on those routes; the app shows the error and keeps working. A
// paired peer is checked by its scopes instead (Network/PeerScopes.cs); its own host's proxy requires that host's app key.
//
// The root token is refused on the network listener (HTTPS, NetworkSettings.Enabled): devices on the LAN pair and get scoped tokens.
//
// M5: the app no longer sends the token to whatever answers at host.json's address. POST /v1/desk/host-proof {nonce} (no token, loopback
// only) answers HMAC-SHA256(token, "pisharp-desktop-host-proof/v1\n" + nonce + "\n" + the port the request arrived on); the app checks it
// with its own token before it sends the token anywhere. The port binds the proof to the listener, so another account's listener on a stale
// host.json address can't relay the nonce to the real host on another port. The token is not rotated per start: outside MCP clients
// (`claude mcp add ... --header "Authorization: Bearer ..."` from Settings › Tools), shells that export PISHARP_DEVICE_TOKEN and manual peers
// keep a copy and would break at every restart.
using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using PiSharp.Desktop.Host.Network;
using PiSharp.Durable.Client;
using PiSharp.Durable.Hosting;
using PiSharp.Durable.Server;

namespace PiSharp.Desktop.Host;

/// <summary>The app session key: the credential only the PiSharp Desktop app holds (see the header).</summary>
internal sealed class AppSession
{
    /// <summary>The header that carries the key.</summary>
    public const string Header = "X-PiSharp-App-Key";

    /// <summary>The host argument that reads the key from standard input.</summary>
    public const string LaunchArgument = "--app-key-stdin";

    /// <summary>The app's executable, next to the host's in the published folder.</summary>
    public const string AppExecutable = "PiSharp.Desktop.exe";

    /// <summary>The shortest key accepted (a base64url of 32 random bytes is 43 characters).</summary>
    public const int MinimumLength = 32;

    /// <summary>What a refused caller is told.</summary>
    public const string RequiredMessage = "Only the PiSharp Desktop app can answer approvals or change what an agent may do. If this is the app, restart the host from Settings › Host.";

    private readonly Lock gate = new();
    private byte[]? hash;

    /// <summary>Whether a key is set.</summary>
    public bool HasKey { get { lock (gate) return hash is not null; } }

    /// <summary>Sets (or replaces) the key.</summary>
    /// <exception cref="ArgumentException">A key that is too short or has white space.</exception>
    public void Set(string key)
    {
        if (!IsStrong(key)) throw new ArgumentException($"An app session key needs at least {MinimumLength} characters and no spaces.", nameof(key));
        var next = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        lock (gate) hash = next;
    }

    /// <summary>Whether <paramref name="presented"/> is the key, in constant time.</summary>
    public bool Matches(string? presented)
    {
        byte[]? expected;
        lock (gate) expected = hash;
        return expected is not null && presented is { Length: > 0 } && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(presented)), expected);
    }

    /// <summary>Whether the request carries the key.</summary>
    public bool Verify(HttpContext http) => Matches(http.Request.Headers[Header].ToString());

    public static bool IsStrong(string? key) => key is { Length: >= MinimumLength and <= 512 } && !key.Any(char.IsWhiteSpace);

    /// <summary>Reads the key the launching app wrote on standard input (one line); null when none came within <paramref name="wait"/>.</summary>
    public static string? ReadLaunchKey(TextReader input, TimeSpan wait)
    {
        try
        {
            var line = Task.Run(() => input.ReadLine()).WaitAsync(wait).GetAwaiter().GetResult()?.Trim();
            return IsStrong(line) ? line : null;
        }
        catch (Exception error) when (error is TimeoutException or IOException or ObjectDisposedException) { return null; }
    }

    /// <summary>Whether a claim from the process at <paramref name="clientImage"/> may set the key: only the app beside the host
    /// (<paramref name="hostDirectory"/>\PiSharp.Desktop.exe).</summary>
    public static bool MayClaim(string? clientImage, string hostDirectory)
    {
        if (string.IsNullOrWhiteSpace(clientImage) || string.IsNullOrWhiteSpace(hostDirectory)) return false;
        string expected, actual;
        try
        {
            expected = Path.GetFullPath(Path.Join(hostDirectory, AppExecutable));
            actual = Path.GetFullPath(clientImage);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        return string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>POST /v1/desk/app-session: sets the key when the caller is the app (see the header).</summary>
    public void Claim(HttpContext http, string? key)
    {
        if (!IsStrong(key)) throw new DeskException(DurableErrorCodes.Invalid, $"key must be at least {MinimumLength} characters with no spaces.");
        if (HostGate.IsNetwork(http)) throw new DeskException(DurableErrorCodes.Forbidden, "An app session can only be claimed on this PC.");
        string? image = null;
        if (OperatingSystem.IsWindows() && http.Connection.RemoteIpAddress is { } remote && http.Connection.LocalIpAddress is { } local)
            image = LoopbackClients.ImagePathOf(new IPEndPoint(remote, http.Connection.RemotePort), new IPEndPoint(local, http.Connection.LocalPort));
        if (!MayClaim(image, AppContext.BaseDirectory))
            throw new DeskException(DurableErrorCodes.Forbidden,
                "Only the PiSharp Desktop app next to this host can claim an app session. Restart the host from the app (Settings › Host) instead.");
        Set(key!);
    }
}

/// <summary>The host's proof that it holds the token (M5, see the header).</summary>
internal static class HostProof
{
    /// <summary>The proof for <paramref name="nonce"/> on a listener at <paramref name="port"/>, base64url.</summary>
    public static string Compute(string token, string nonce, int port)
    {
        var data = Encoding.UTF8.GetBytes($"pisharp-desktop-host-proof/v1\n{nonce}\n{port.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        return Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(token), data)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}

/// <summary>The checks that run before every endpoint (see the header).</summary>
internal static class HostGate
{
    /// <summary>HttpContext.Items key: the request presented the root token.</summary>
    public const string RootItem = "pisharp.desk.root";

    /// <summary>HttpContext.Items key: the <see cref="PairedClientRecord"/> whose token the request presented.</summary>
    public const string PeerItem = "pisharp.desk.peer";

    // Route keys (RouteKey) that need the app key when the root token opened them.
    private static readonly HashSet<string> AppKeyRoutes = new(StringComparer.Ordinal)
    {
        "POST /v1/desk/approvals/{}",
        "PUT /v1/desk/settings/tools",
        "PUT /v1/desk/settings/outside-clients",
        "PUT /v1/desk/computer/settings",
        "PUT /v1/desk/computer/threads/{}",
        "PUT /v1/desk/computer/tasks/{}",
        "PATCH /v1/desk/threads/{}/plan-mode",
        "PATCH /v1/desk/threads/{}/config",
        "POST /v1/desk/threads/{}/interactions/{}",
        "POST /v1/sessions/{}/agents/{}/interactions/{}",
        "POST /v1/sessions/{}/agents/{}/jobs/{}/approval",
        "POST /v1/sessions/{}/agents/{}/demo/jobs/{}/approval",
        "PATCH /v1/sessions/{}/agents/{}/plan-mode",
        "POST /v1/desk/mcp/servers",
        "PUT /v1/desk/mcp/servers/{}",
        "PATCH /v1/desk/mcp/servers/{}",
        "PATCH /v1/desk/script-tools/{}",
        "PUT /v1/desk/harnesses/trust/{}",
        "PUT /v1/desk/settings/harnesses",
        "POST /v1/desk/mcp/import",
        "PUT /v1/desk/local-models/settings",
        "POST /v1/desk/local-models",
        "POST /v1/desk/accounts/api-key",
        "POST /v1/desk/custom-providers",
        "POST /v1/desk/custom-providers/import",
        "POST /v1/desk/custom-providers/overrides",
        "POST /v1/desk/custom-providers/test",
        "POST /v1/desk/network/pair/start",
        "PUT /v1/desk/network/settings",
        "PATCH /v1/desk/network/clients/{}",
        "POST /v1/desk/network/peers/pair",
        "POST /v1/desk/network/peers/manual",
        "PATCH /v1/desk/network/peers/{}",
        "POST /v1/trigger-credentials",
        "POST /v1/sessions/{}/judgments/{}/decision",
    };

    // Round 4: routes that start or continue a run in a session, with the route value naming it; the root token needs the app key for them
    // when the session runs without asking.
    private static readonly Dictionary<string, string> RunRoutes = new(StringComparer.Ordinal)
    {
        ["POST /v1/sessions/{}/agents/{}/messages"] = "s",
        ["POST /v1/sessions/{}/agents/{}/jobs"] = "s",
        ["POST /v1/sessions/{}/agents/{}/demo/jobs"] = "s",
        ["POST /v1/sessions/{}/research"] = "s",
        ["POST /v1/sessions/{}/source-checks"] = "s",
        ["POST /v1/sessions/{}/judgments"] = "s",
        ["POST /v1/sessions/{}/artifacts/{}/actions/{}"] = "s",
        ["POST /v1/sessions/{}/tasks/{}/signals"] = "s",
        ["POST /v1/desk/threads/{}/messages"] = "sessionId",
    };

    /// <summary>The route value naming the session a run route works in, or null for other routes.</summary>
    public static string? RunSessionValue(string? routeKey) => routeKey is not null && RunRoutes.TryGetValue(routeKey, out var name) ? name : null;

    // Route keys whose body decides whether the root token needs the app key (Agent Tasks' approvals).
    private const string CreateTaskRoute = "POST /v1/tasks";
    private const string UpdateTaskRoute = "PATCH /v1/tasks/{}";

    // Task fields a token-only change may set on a task whose approvals are looser than "ask": they don't change what its runs do.
    private static readonly HashSet<string> HarmlessTaskFields = new(StringComparer.Ordinal) { "enabled", "name" };

    // The largest task body the gate reads; a larger one needs the app key (the device itself takes at most 256 KB).
    private const int MaxTaskBodyBytes = 1024 * 1024;

    private const string ProxyPrefix = "/v1/desk/network/peers/{}/proxy";

    /// <summary>Whether the request came over the network listener (HTTPS, or any address but loopback).</summary>
    public static bool IsNetwork(HttpContext http)
    {
        if (http.Request.IsHttps) return true;
        var remote = http.Connection.RemoteIpAddress;
        if (remote is null) return false;
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        return !IPAddress.IsLoopback(remote);
    }

    /// <summary>The bearer token the request presents (Authorization: Bearer, else X-DPI-Token), or "".</summary>
    public static string Presented(HttpContext http) =>
        http.Request.Headers.Authorization.ToString() is { Length: > 7 } header && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header[7..].Trim() : http.Request.Headers["X-DPI-Token"].ToString();

    /// <summary>The matched endpoint as "METHOD /path/{}/with/{**}" (lower case, parameters unnamed), or null before routing or for none.</summary>
    public static string? RouteKey(HttpContext http)
    {
        if (http.GetEndpoint() is not RouteEndpoint endpoint) return null;
        var builder = new StringBuilder(http.Request.Method.ToUpperInvariant()).Append(' ');
        foreach (var segment in endpoint.RoutePattern.PathSegments)
        {
            builder.Append('/');
            foreach (var part in segment.Parts)
                builder.Append(part switch
                {
                    RoutePatternLiteralPart literal => literal.Content.ToLowerInvariant(),
                    RoutePatternSeparatorPart separator => separator.Content,
                    RoutePatternParameterPart parameter => parameter.IsCatchAll ? "{**}" : "{}",
                    _ => "",
                });
        }
        if (endpoint.RoutePattern.PathSegments.Count == 0) builder.Append('/');
        return builder.ToString();
    }

    /// <summary>The path part of a route key.</summary>
    public static string PathOf(string routeKey) => routeKey[(routeKey.IndexOf(' ', StringComparison.Ordinal) + 1)..];

    /// <summary>Whether the root token alone may not call <paramref name="routeKey"/> (it needs the app key too).</summary>
    public static bool NeedsAppKey(string? routeKey)
    {
        if (routeKey is null) return false;
        if (AppKeyRoutes.Contains(routeKey)) return true;
        var space = routeKey.IndexOf(' ', StringComparison.Ordinal);
        var method = routeKey[..space];
        var path = routeKey[(space + 1)..];
        return path.StartsWith(ProxyPrefix, StringComparison.Ordinal) && method is not ("GET" or "HEAD");
    }

    /// <summary>Whether task approvals JSON (an <c>approvals</c> value; null or absent is "ask") is looser than "ask": anything but mode
    /// "ask" or "deny" with no allow rules. Invalid approvals count as loose (the device refuses them anyway).</summary>
    public static bool LooseApprovals(JsonNode? approvals) => approvals switch
    {
        null => false,
        JsonObject policy => !(policy["mode"] is JsonValue mode && mode.TryGetValue<string>(out var text) && text is "ask" or "deny"
            && policy["allow"] is null or JsonArray { Count: 0 }),
        _ => true,
    };

    /// <summary>Whether a stored task's approvals are looser than "ask" (mode auto-allow, or any allow rule).</summary>
    public static bool LooseApprovals(TaskApprovalPolicy policy) => policy.Mode is not ("ask" or "deny") || policy.Allow.Count > 0;

    /// <summary>Whether a task create (<paramref name="stored"/> null) or a PATCH of a task with <paramref name="stored"/> approvals needs the
    /// app key: the task's approvals after the change are looser than "ask" and the change touches more than enabled and name.</summary>
    public static bool TaskChangeNeedsAppKey(JsonObject body, TaskApprovalPolicy? stored)
    {
        var loose = body.ContainsKey("approvals") ? LooseApprovals(body["approvals"]) : stored is not null && LooseApprovals(stored);
        return loose && body.Any(pair => !HarmlessTaskFields.Contains(pair.Key));
    }

    /// <summary>A change that loosens what an agent may do (a thread's accessMode looser than "ask"): the app key with the root token, the
    /// control scope with a peer token.</summary>
    public static void RequireAccessChange(HttpContext http, AppSession session)
    {
        if (http.Items.ContainsKey(RootItem))
        {
            if (!session.Verify(http)) throw new DeskException(DurableErrorCodes.Forbidden, AppSession.RequiredMessage);
            return;
        }
        // A peer with the control scope: a new thread of its own, or one it started (round 3: never the host's own threads).
        if (http.Items[PeerItem] is PairedClientRecord peer && peer.Scopes.Contains(NetworkScopes.Control, StringComparer.Ordinal)
            && (http.Request.RouteValues["sessionId"] is not string threadId || PeerScopes.Started(peer, threadId)))
            return;
        throw new DeskException(DurableErrorCodes.Forbidden,
            "Only the PiSharp Desktop app, or a paired device with the control scope in a thread it started, may change what a thread's agent may do.");
    }

    /// <summary>Adds the checks: the root token is refused on the network listener; app-key routes need the key; sessions a peer creates are
    /// recorded so unpairing it can stop them (M3).</summary>
    public static void UseHostGate(this WebApplication app, string token, AppSession session, Desk desk)
    {
        var network = desk.Network;
        Func<string, TaskApprovalPolicy?> storedApprovals = id => desk.Host.AgentTask(id)?.Approvals;
        var rootHash = DeviceTokens.Hash(token);
        app.Use(async (http, next) =>
        {
            var presented = Presented(http);
            var isRoot = DeviceTokens.Matches(presented, rootHash);
            if (isRoot && IsNetwork(http))
            {
                await WriteErrorAsync(http, DurableErrorCodes.Unauthorized,
                    "This host's own token is not accepted over the network. Pair the device in Settings › Network instead.").ConfigureAwait(false);
                return;
            }
            var route = RouteKey(http);
            if (isRoot)
            {
                http.Items[RootItem] = true;
                if (NeedsAppKey(route) && !session.Verify(http))
                {
                    await WriteErrorAsync(http, DurableErrorCodes.Forbidden, AppSession.RequiredMessage).ConfigureAwait(false);
                    return;
                }
                if (route is CreateTaskRoute or UpdateTaskRoute && !session.Verify(http)
                    && await TaskNeedsAppKeyAsync(http, route == UpdateTaskRoute ? storedApprovals : null).ConfigureAwait(false))
                {
                    await WriteErrorAsync(http, DurableErrorCodes.Forbidden,
                        "Only the PiSharp Desktop app can let an Agent Task run tools without asking (approvals auto-allow or allow rules). Make the task ask, or change it in the app.")
                        .ConfigureAwait(false);
                    return;
                }
                if (RunSessionValue(route) is { } runValue && http.Request.RouteValues[runValue] is string runSession
                    && !session.Verify(http) && desk.RunsWithoutAsking(runSession))
                {
                    await WriteErrorAsync(http, DurableErrorCodes.Forbidden,
                        "This thread runs tools without asking, so only the PiSharp Desktop app can send it work. Use a thread that asks, or the app.")
                        .ConfigureAwait(false);
                    return;
                }
            }
            if (route is "POST /v1/sessions" or "POST /v1/desk/threads" && (!isRoot || !session.Verify(http)))
            {
                await AfterCreateAsync(http, next, network, route == "POST /v1/sessions" ? desk : null).ConfigureAwait(false);
                return;
            }
            await next(http).ConfigureAwait(false);
        });
    }

    // Reads a task create or update body (rewound for the endpoint) and applies TaskChangeNeedsAppKey. A body the device can't parse either
    // passes (the device answers 400); one too large to read needs the key.
    private static async Task<bool> TaskNeedsAppKeyAsync(HttpContext http, Func<string, TaskApprovalPolicy?>? storedApprovals)
    {
        if (http.Request.ContentLength > MaxTaskBodyBytes) return true;
        http.Request.EnableBuffering();
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await http.Request.Body.ReadAsync(chunk, http.RequestAborted).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxTaskBodyBytes) return true;
            buffer.Write(chunk, 0, read);
        }
        http.Request.Body.Position = 0;
        if (buffer.Length == 0) return false;
        JsonObject body;
        try
        {
            if (JsonNode.Parse(buffer.ToArray()) is not JsonObject parsed) return false;
            body = parsed;
            _ = body.Count; // Materializes the properties, so a duplicate name fails here as it would for the device.
        }
        catch (System.Text.Json.JsonException) { return false; }
        catch (ArgumentException) { return true; }
        TaskApprovalPolicy? stored = null;
        if (storedApprovals is not null)
        {
            if (http.Request.RouteValues["id"] is not string id) return true;
            stored = storedApprovals(id);
        }
        return TaskChangeNeedsAppKey(body, stored);
    }

    // Buffers the (small, JSON) answer of a session or thread create made without the app key, so its id can be read: a peer's is recorded
    // (M3), and a raw session (<paramref name="askOnly"/>) is set to ask before the caller learns its id (round 4).
    private static async Task AfterCreateAsync(HttpContext http, RequestDelegate next, NetworkManager network, Desk? askOnly)
    {
        var original = http.Response.Body;
        using var buffer = new MemoryStream();
        http.Response.Body = buffer;
        try
        {
            await next(http).ConfigureAwait(false);
        }
        finally
        {
            http.Response.Body = original;
        }
        string? sessionId = null;
        if (http.Response.StatusCode is >= 200 and < 300 && buffer.Length > 0)
        {
            try
            {
                if (JsonNode.Parse(buffer.ToArray()) is JsonObject created && ((string?)created["sessionId"] ?? (string?)created["id"]) is { Length: > 0 } id)
                    sessionId = id;
            }
            catch (System.Text.Json.JsonException) { /* Not an object: nothing to record. */ }
            catch (InvalidOperationException) { /* A non-string id. */ }
        }
        if (sessionId is not null)
        {
            if (http.Items[PeerItem] is PairedClientRecord peer) network.RecordPeerSession(peer.Id, sessionId);
            // If this fails the session follows Settings › Tools, and RunRoutes still keep the token out of it while that is looser than ask.
            if (askOnly is not null)
            {
                try { await askOnly.SetAccessModeAsync(sessionId, "ask", http.RequestAborted).ConfigureAwait(false); }
                catch (Exception error) when (error is DeskException or HostNotFoundException or HostAmbiguousException) { }
            }
        }
        buffer.Position = 0;
        await buffer.CopyToAsync(original, http.RequestAborted).ConfigureAwait(false);
    }

    private static Task WriteErrorAsync(HttpContext http, string code, string message)
    {
        http.Response.StatusCode = DurableErrorCodes.Status(code);
        http.Response.ContentType = "application/json; charset=utf-8";
        return http.Response.WriteAsync(new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }.ToJsonString());
    }
}

/// <summary>The process at the other end of a loopback TCP connection (Windows: GetExtendedTcpTable, then QueryFullProcessImageName).</summary>
[SupportedOSPlatform("windows")]
internal static partial class LoopbackClients
{
    private const int AfInet = 2;
    private const int TcpTableOwnerPidConnections = 4;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int RowSize = 24;

    /// <summary>The image path of the process whose socket is <paramref name="client"/> connected to <paramref name="server"/>, or null.</summary>
    public static string? ImagePathOf(IPEndPoint client, IPEndPoint server)
    {
        var pid = OwnerOf(client, server);
        return pid is { } id ? ImagePath(id) : null;
    }

    private static int? OwnerOf(IPEndPoint client, IPEndPoint server)
    {
        var clientAddress = client.Address.IsIPv4MappedToIPv6 ? client.Address.MapToIPv4() : client.Address;
        var serverAddress = server.Address.IsIPv4MappedToIPv6 ? server.Address.MapToIPv4() : server.Address;
        if (clientAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || serverAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return null;
        var size = 0;
        _ = GetExtendedTcpTable(0, ref size, false, AfInet, TcpTableOwnerPidConnections, 0);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            size += 16 * RowSize;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var result = GetExtendedTcpTable(buffer, ref size, false, AfInet, TcpTableOwnerPidConnections, 0);
                if (result == 122) continue; // ERROR_INSUFFICIENT_BUFFER: the table grew.
                if (result != 0) return null;
                var bytes = new byte[size];
                Marshal.Copy(buffer, bytes, 0, size);
                return Find(bytes, clientAddress.GetAddressBytes(), client.Port, serverAddress.GetAddressBytes(), server.Port);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        return null;
    }

    /// <summary>The owner of the row whose local end is the client and remote end the server, in a MIB_TCPTABLE_OWNER_PID.</summary>
    internal static int? Find(ReadOnlySpan<byte> table, ReadOnlySpan<byte> clientAddress, int clientPort, ReadOnlySpan<byte> serverAddress, int serverPort)
    {
        if (table.Length < 4) return null;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(table);
        for (var index = 0; index < count; index++)
        {
            var offset = 4 + index * RowSize;
            if (offset + RowSize > table.Length) break;
            var row = table.Slice(offset, RowSize);
            // dwLocalAddr and dwRemoteAddr are in network order; each port is in network order in the low 16 bits of its DWORD.
            var localPort = (row[8] << 8) | row[9];
            var remotePort = (row[16] << 8) | row[17];
            if (localPort == clientPort && remotePort == serverPort && row.Slice(4, 4).SequenceEqual(clientAddress) && row.Slice(12, 4).SequenceEqual(serverAddress))
                return (int)BinaryPrimitives.ReadUInt32LittleEndian(row[20..]);
        }
        return null;
    }

    private static string? ImagePath(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
        if (handle == 0) return null;
        try
        {
            var buffer = new char[32_768];
            var length = buffer.Length;
            unsafe
            {
                fixed (char* name = buffer)
                    return QueryFullProcessImageNameW(handle, 0, name, ref length) ? new string(buffer, 0, length) : null;
            }
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetExtendedTcpTable(nint table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order, int addressFamily, int tableClass, uint reserved);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(nint process, uint flags, char* name, ref int size);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
