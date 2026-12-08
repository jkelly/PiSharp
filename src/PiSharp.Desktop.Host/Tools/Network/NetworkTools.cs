// Agent-to-agent mesh & delegation tools (extension "desk.network"):
// peer_list, peer_status, peer_read_thread, peer_llama_load_model, peer_llama_unload_model,
// peer_start_thread, peer_send_message, peer_run_task.
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.Desktop.Host.Network;
using PiSharp.Durable;
using PiSharp.Durable.Client;
using PiSharp.Durable.Hosting;
using Chord = PiSharp.Durable.Chord;

namespace PiSharp.Desktop.Host;

internal sealed record NetworkToolSpec(string Name, string Description, string Schema, bool IsDelegation, bool UnsafeReplay);

/// <summary>The <c>desk.network</c> extension providing cross-machine agent tools.</summary>
internal static class NetworkTools
{
    public const string ExtensionName = "desk.network";
    private const string NoArguments = """{"type":"object","properties":{}}""";

    public static IReadOnlyList<NetworkToolSpec> Specs { get; } =
    [
        new("peer_list", "List all paired PiSharp instances on the network (Desktop Hosts and headless durable servers) with online/offline status, live GPU VRAM summary, and available remote local GGUF models.",
            NoArguments, IsDelegation: false, UnsafeReplay: false),
        new("peer_status", "Inspect one paired PiSharp peer in detail: status, projects, active threads, and local GPU / GGUF models.",
            """{"type":"object","required":["peer"],"properties":{"peer":{"type":"string","description":"Peer ID, slug, or display name from peer_list."}}}""",
            IsDelegation: false, UnsafeReplay: false),
        new("peer_read_thread", "Read the recent transcript messages (each trimmed to 4,000 characters) of a thread running on a paired PiSharp peer.",
            """{"type":"object","required":["peer","sessionId"],"properties":{"peer":{"type":"string"},"sessionId":{"type":"string"},"last":{"type":"integer","minimum":1,"maximum":100,"description":"How many recent messages (default 20)."}}}""",
            IsDelegation: false, UnsafeReplay: false),
        new("peer_llama_load_model", "Load a configured local GGUF model into GPU memory on a paired PiSharp peer (checks remote GPU VRAM and evicts idle non-pinned models if permitted).",
            """{"type":"object","required":["peer","id"],"properties":{"peer":{"type":"string"},"id":{"type":"string","description":"Local model ID on the peer."},"forceEvict":{"type":"boolean"}}}""",
            IsDelegation: false, UnsafeReplay: true),
        new("peer_llama_unload_model", "Unload a local GGUF model (or all idle unpinned models) on a paired PiSharp peer to free its GPU VRAM.",
            """{"type":"object","required":["peer"],"properties":{"peer":{"type":"string"},"id":{"type":"string"},"allIdle":{"type":"boolean"},"force":{"type":"boolean"}}}""",
            IsDelegation: false, UnsafeReplay: true),
        new("peer_start_thread", "Start a new agent thread on a paired PiSharp peer, optionally sending a first prompt and waiting for the remote agent's answer. Asks the user unless auto-delegation is enabled on the peer.",
            """{"type":"object","required":["peer"],"properties":{"peer":{"type":"string","description":"Peer ID, slug, or name."},"projectId":{"type":"string","description":"Project ID on a Desktop Host peer (optional)."},"cwd":{"type":"string","description":"Working directory on a headless durable device peer (optional)."},"name":{"type":"string"},"model":{"type":"object","properties":{"provider":{"type":"string"},"modelId":{"type":"string"}}},"firstMessage":{"type":"string","description":"Prompt to send to the remote agent."},"waitMs":{"type":"integer","minimum":0,"maximum":240000,"description":"Milliseconds to wait for the first reply (default 0 = return immediately)."}}}""",
            IsDelegation: true, UnsafeReplay: true),
        new("peer_send_message", "Send a follow-up message to an existing thread on a paired PiSharp peer, optionally waiting for the reply. Asks the user unless auto-delegation is enabled on the peer.",
            """{"type":"object","required":["peer","sessionId","content"],"properties":{"peer":{"type":"string"},"sessionId":{"type":"string"},"content":{"type":"string"},"waitMs":{"type":"integer","minimum":0,"maximum":240000,"description":"Milliseconds to wait for the reply (default 60000)."}}}""",
            IsDelegation: true, UnsafeReplay: true),
        new("peer_run_task", "Trigger a configured Agent Task on a paired PiSharp peer immediately. Asks the user unless auto-delegation is enabled on the peer.",
            """{"type":"object","required":["peer","taskId"],"properties":{"peer":{"type":"string"},"taskId":{"type":"string"}}}""",
            IsDelegation: true, UnsafeReplay: true),
    ];

    public static IReadOnlySet<string> Reads { get; } = Specs.Where(s => !s.IsDelegation).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
    public static IReadOnlySet<string> Delegations { get; } = Specs.Where(s => s.IsDelegation).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);

    public static Extension CreateExtension(Desk desk) => Define.Extension(new Extension
    {
        Name = ExtensionName,
        Tools = [.. Specs.Select(spec => Define.Tool(new ToolRegistration
        {
            Name = spec.Name,
            Description = spec.Description,
            Parameters = (Chord.JsonObjectValue)Chord.JsonValue.Parse(spec.Schema),
            Replay = spec.UnsafeReplay ? ToolReplay.Unsafe : ToolReplay.Safe,
            Execute = async (arguments, _, context) =>
            {
                var input = JsonNode.Parse(arguments.ToJson()) as JsonObject ?? [];
                try
                {
                    var json = await RunAsync(desk, spec.Name, input, context.CancellationToken).ConfigureAwait(false);
                    return Result(json, false);
                }
                catch (Exception error) when (SelfTools.IsDeskFailure(error) || error is HttpRequestException)
                {
                    return Result(error.Message, true);
                }
            },
        }))],
    });

    private static ToolExecutionResult Result(string text, bool error) => new()
    {
        Output = Chord.JsonValue.Array([Chord.JsonValue.Object([new("type", "text"), new("text", text)])]),
        IsError = error,
    };

    public static async Task<string> RunAsync(Desk desk, string name, JsonObject args, CancellationToken ct)
    {
        JsonNode result = name switch
        {
            "peer_list" => DeskJson.ToNode(desk.Network.Snapshot().Peers),
            "peer_status" => await PeerStatusAsync(desk, Required(args, "peer"), ct).ConfigureAwait(false),
            "peer_read_thread" => await PeerReadThreadAsync(desk, Required(args, "peer"), Required(args, "sessionId"), Integer(args, "last", 1, 100) ?? 20, ct).ConfigureAwait(false),
            "peer_llama_load_model" => await PeerLlamaLoadAsync(desk, Required(args, "peer"), Required(args, "id"), Bool(args, "forceEvict"), ct).ConfigureAwait(false),
            "peer_llama_unload_model" => await PeerLlamaUnloadAsync(desk, Required(args, "peer"), String(args, "id"), Bool(args, "allIdle") == true, Bool(args, "force") == true, ct).ConfigureAwait(false),
            "peer_start_thread" => await PeerStartThreadAsync(desk, args, ct).ConfigureAwait(false),
            "peer_send_message" => await PeerSendMessageAsync(desk, args, ct).ConfigureAwait(false),
            "peer_run_task" => await PeerRunTaskAsync(desk, Required(args, "peer"), Required(args, "taskId"), ct).ConfigureAwait(false),
            _ => throw new DeskException("not_found", $"Unknown peer tool {name}."),
        };
        return result.ToJsonString(DeskJson.Options);
    }

    private static async Task<JsonNode> PeerStatusAsync(Desk desk, string peerRef, CancellationToken ct)
    {
        var handle = desk.Network.GetPeerHandle(peerRef);
        await desk.Network.PollPeerAsync(handle.Peer, ct).ConfigureAwait(false);
        var root = new JsonObject
        {
            ["peer"] = DeskJson.ToNode(desk.Network.ToPeerView(handle.Peer)),
        };
        if (handle.Peer.Kind == PeerRecord.KindDesktopHost)
        {
            root["projects"] = await TryGetJsonAsync(handle, "v1/desk/projects", ct).ConfigureAwait(false) ?? new JsonArray();
            root["threads"] = await TryGetJsonAsync(handle, "v1/desk/threads", ct).ConfigureAwait(false) ?? new JsonArray();
            root["localModels"] = await TryGetJsonAsync(handle, "v1/desk/local-models", ct).ConfigureAwait(false);
        }
        else
        {
            root["device"] = await TryGetJsonAsync(handle, "v1/device", ct).ConfigureAwait(false);
            root["tree"] = await TryGetJsonAsync(handle, "v1/tree", ct).ConfigureAwait(false);
        }
        return root;
    }

    private static async Task<JsonNode> PeerReadThreadAsync(Desk desk, string peerRef, string sessionId, int last, CancellationToken ct)
    {
        var handle = desk.Network.GetPeerHandle(peerRef);
        var raw = await SendJsonAsync(handle, HttpMethod.Get, $"v1/sessions/{Uri.EscapeDataString(sessionId)}/agents/1/transcript", null, ct).ConfigureAwait(false);
        var messages = new JsonArray();
        if (raw?["entries"] is JsonArray entries)
        {
            var items = entries.OfType<JsonObject>().ToList();
            foreach (var entry in items.Skip(Math.Max(0, items.Count - last)))
            {
                var role = (string?)entry["role"] ?? (string?)entry["type"] ?? "entry";
                var text = ExtractEntryText(entry);
                if (text.Length > 0)
                    messages.Add(new JsonObject { ["role"] = role, ["text"] = DeskContext.Trim(text, SelfTools.MessageLength) });
            }
        }
        return new JsonObject
        {
            ["peer"] = handle.Peer.Name,
            ["sessionId"] = sessionId,
            ["messages"] = messages,
        };
    }

    private static async Task<JsonNode> PeerLlamaLoadAsync(Desk desk, string peerRef, string modelId, bool? forceEvict, CancellationToken ct)
    {
        var handle = desk.Network.GetPeerHandle(peerRef);
        if (handle.Peer.Kind != PeerRecord.KindDesktopHost)
            throw new DeskException("invalid", $"Peer \"{handle.Peer.Name}\" is a headless durable device and does not host local GGUF models.");
        var body = new JsonObject();
        if (forceEvict is { } flag) body["forceEvict"] = flag;
        return await SendJsonAsync(handle, HttpMethod.Post, $"v1/desk/local-models/{Uri.EscapeDataString(modelId)}/load", body, ct).ConfigureAwait(false) ?? new JsonObject();
    }

    private static async Task<JsonNode> PeerLlamaUnloadAsync(Desk desk, string peerRef, string? modelId, bool allIdle, bool force, CancellationToken ct)
    {
        var handle = desk.Network.GetPeerHandle(peerRef);
        if (handle.Peer.Kind != PeerRecord.KindDesktopHost)
            throw new DeskException("invalid", $"Peer \"{handle.Peer.Name}\" is a headless durable device and does not host local GGUF models.");
        if (allIdle)
            return await SendJsonAsync(handle, HttpMethod.Post, "v1/desk/local-models/unload-idle", new JsonObject(), ct).ConfigureAwait(false) ?? new JsonObject();
        if (string.IsNullOrWhiteSpace(modelId))
            throw new DeskException("invalid", "id is required unless allIdle is true.");
        return await SendJsonAsync(handle, HttpMethod.Post, $"v1/desk/local-models/{Uri.EscapeDataString(modelId)}/unload",
            new JsonObject { ["force"] = force }, ct).ConfigureAwait(false) ?? new JsonObject();
    }

    private static async Task<JsonNode> PeerStartThreadAsync(Desk desk, JsonObject args, CancellationToken ct)
    {
        var handle = desk.Network.GetPeerHandle(Required(args, "peer"));
        var firstMessage = String(args, "firstMessage");
        var waitMs = Integer(args, "waitMs", 0, 240_000) ?? 0;

        string sessionId;
        JsonNode created;
        if (handle.Peer.Kind == PeerRecord.KindDesktopHost)
        {
            var projectId = String(args, "projectId");
            if (string.IsNullOrWhiteSpace(projectId))
            {
                var projects = await TryGetJsonAsync(handle, "v1/desk/projects", ct).ConfigureAwait(false) as JsonArray;
                projectId = (string?)projects?.OfType<JsonObject>().FirstOrDefault()?["id"]
                    ?? throw new DeskException("invalid", $"Peer \"{handle.Peer.Name}\" has no projects configured; pass projectId or add a project on that host.");
            }
            var req = new JsonObject { ["projectId"] = projectId };
            if (String(args, "name") is { Length: > 0 } name) req["name"] = name;
            if (args["model"] is JsonObject model) req["model"] = model.DeepClone();
            if (!string.IsNullOrWhiteSpace(firstMessage) && waitMs == 0) req["firstMessage"] = firstMessage;
            created = await SendJsonAsync(handle, HttpMethod.Post, "v1/desk/threads", req, ct).ConfigureAwait(false) ?? new JsonObject();
            sessionId = (string?)created["sessionId"] ?? "";
        }
        else
        {
            var cwd = String(args, "cwd");
            if (string.IsNullOrWhiteSpace(cwd))
            {
                var dev = await TryGetJsonAsync(handle, "v1/device", ct).ConfigureAwait(false) as JsonObject;
                cwd = (string?)(dev?["startDirs"] as JsonArray)?.FirstOrDefault() ?? ".";
            }
            var req = new JsonObject { ["cwd"] = cwd };
            if (String(args, "name") is { Length: > 0 } name) req["name"] = name;
            if (args["model"] is JsonObject model) req["model"] = model.DeepClone();
            created = await SendJsonAsync(handle, HttpMethod.Post, "v1/sessions", req, ct).ConfigureAwait(false) ?? new JsonObject();
            sessionId = (string?)created["id"] ?? "";
        }

        JsonNode? reply = null;
        if (!string.IsNullOrWhiteSpace(firstMessage) && sessionId.Length > 0 && (waitMs > 0 || handle.Peer.Kind == PeerRecord.KindDurableDevice))
        {
            var sendBody = new JsonObject
            {
                ["content"] = firstMessage,
                ["requestId"] = "peer-" + Guid.NewGuid().ToString("N")[..10],
            };
            if (waitMs > 0) sendBody["waitMs"] = waitMs;
            reply = await SendJsonAsync(handle, HttpMethod.Post, $"v1/sessions/{Uri.EscapeDataString(sessionId)}/agents/1/messages", sendBody, ct).ConfigureAwait(false);
        }

        var result = new JsonObject
        {
            ["peer"] = handle.Peer.Name,
            ["sessionId"] = sessionId,
            ["thread"] = created.DeepClone(),
        };
        if (reply is not null) result["reply"] = reply;
        return result;
    }

    private static async Task<JsonNode> PeerSendMessageAsync(Desk desk, JsonObject args, CancellationToken ct)
    {
        var handle = desk.Network.GetPeerHandle(Required(args, "peer"));
        var sessionId = Required(args, "sessionId");
        var content = Required(args, "content");
        var waitMs = Integer(args, "waitMs", 0, 240_000) ?? 60_000;
        var body = new JsonObject
        {
            ["content"] = content,
            ["requestId"] = "peer-" + Guid.NewGuid().ToString("N")[..10],
        };
        if (waitMs > 0) body["waitMs"] = waitMs;
        return await SendJsonAsync(handle, HttpMethod.Post, $"v1/sessions/{Uri.EscapeDataString(sessionId)}/agents/1/messages", body, ct).ConfigureAwait(false) ?? new JsonObject();
    }

    private static async Task<JsonNode> PeerRunTaskAsync(Desk desk, string peerRef, string taskId, CancellationToken ct)
    {
        var handle = desk.Network.GetPeerHandle(peerRef);
        return await SendJsonAsync(handle, HttpMethod.Post, $"v1/tasks/{Uri.EscapeDataString(taskId)}/run", new JsonObject(), ct).ConfigureAwait(false) ?? new JsonObject();
    }

    private static async Task<JsonNode?> TryGetJsonAsync(PeerConnectionHandle handle, string path, CancellationToken ct)
    {
        try { return await SendJsonAsync(handle, HttpMethod.Get, path, null, ct).ConfigureAwait(false); }
        catch { return null; }
    }

    private static async Task<JsonNode?> SendJsonAsync(PeerConnectionHandle handle, HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, path);
        if (body is not null)
            req.Content = new StringContent(body.ToJsonString(DeskJson.Options), Encoding.UTF8, "application/json");
        using var resp = await handle.Http.SendAsync(req, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string? msg = null;
            try { msg = (string?)(JsonNode.Parse(text)?["error"]?["message"]); } catch { }
            throw new DeskException(resp.StatusCode == System.Net.HttpStatusCode.Conflict ? "conflict" : "unavailable",
                msg ?? $"Peer \"{handle.Peer.Name}\" returned HTTP {(int)resp.StatusCode}.");
        }
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    private static string ExtractEntryText(JsonObject entry)
    {
        if (entry["content"] is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        if (entry["text"] is JsonValue tv && tv.TryGetValue<string>(out var ts)) return ts;
        if (entry["content"] is JsonArray arr)
        {
            var sb = new StringBuilder();
            foreach (var part in arr.OfType<JsonObject>())
            {
                if ((string?)part["text"] is { Length: > 0 } t)
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(t);
                }
            }
            return sb.ToString();
        }
        if (entry["message"] is JsonObject nested) return ExtractEntryText(nested);
        return "";
    }

    private static string Required(JsonObject arguments, string name) =>
        String(arguments, name) is { Length: > 0 } text ? text : throw new DeskException("invalid", $"{name} is required.");

    private static string? String(JsonObject arguments, string name) => arguments[name] switch
    {
        null => null,
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => throw new DeskException("invalid", $"{name} must be a string."),
    };

    private static bool? Bool(JsonObject arguments, string name) => arguments[name] switch
    {
        null => null,
        JsonValue value when value.TryGetValue<bool>(out var flag) => flag,
        _ => throw new DeskException("invalid", $"{name} must be true or false."),
    };

    private static int? Integer(JsonObject arguments, string name, int minimum, int maximum)
    {
        if (arguments[name] is null) return null;
        if (arguments[name] is JsonValue value && value.TryGetValue<double>(out var number) && number == Math.Floor(number) && number >= minimum && number <= maximum)
            return (int)number;
        throw new DeskException("invalid", $"{name} must be an integer from {minimum} to {maximum}.");
    }
}
