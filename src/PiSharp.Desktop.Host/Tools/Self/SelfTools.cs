// Decision 0020 (docs/desktop-host-api.md, sections 5.1 and 5.2): the desk extension's tools. They run in the host process against the desk
// and the device's Agent Tasks directly (the same calls the /v1/desk and /v1/tasks routes make), with no HTTP, and answer JSON text:
// - read tools (Allow, never ask): desk_status (plus counts of MCP servers), desk_list_projects, desk_list_threads, desk_read_thread (the
//   active transcript's text, each message cut to 4,000 characters), desk_list_tasks (no trigger credentials), desk_task_runs,
//   desk_list_mcp_servers and search_app_docs;
// - tools that change the app (AlwaysAsk: they ask in every mode, auto and task runs included): desk_create_task, desk_update_task,
//   desk_run_task, desk_pause_task, desk_start_thread, desk_add_mcp_server, desk_update_mcp_server and desk_remove_mcp_server.
// No tool deletes a task or a thread. MCP server tools go through DeskTools.McpAsync (Tools/Mcp); without that area they answer its
// "unavailable" error. A failure is a tool error carrying the desk's message. The same table backs the host's MCP endpoint
// (DeskMcpEndpoint.cs), which calls RunAsync with no session.
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.Desktop.Host.LocalLlama;
using PiSharp.Durable;
using PiSharp.Durable.Client;
using PiSharp.Durable.Hosting;
using PiSharp.Durable.Server;
using Chord = PiSharp.Durable.Chord;

namespace PiSharp.Desktop.Host;

/// <summary>One desk tool: its name, description, JSON Schema and whether it changes the app.</summary>
internal sealed record DeskToolSpec(string Name, string Description, string Schema, bool Writes, bool UnsafeReplay = false);

/// <summary>The <c>desk</c> extension.</summary>
internal static class SelfTools
{
    /// <summary>The extension's name.</summary>
    public const string Name = "desk";

    /// <summary>The longest message text <c>desk_read_thread</c> returns.</summary>
    public const int MessageLength = 4000;

    private const string NoArguments = """{"type":"object","properties":{}}""";

    /// <summary>Every desk tool, read tools first.</summary>
    public static IReadOnlyList<DeskToolSpec> Specs { get; } =
    [
        new("desk_status", "PiSharp Desktop's host status: version, data folder, whether tasks are paused, how many threads run and approvals wait, and how many MCP servers there are.",
            NoArguments, false),
        new("desk_list_projects", "List PiSharp Desktop's projects (the folders threads work in): id, name, path, whether it is a git repository and its branch.",
            NoArguments, false),
        new("desk_list_threads", "List PiSharp Desktop's threads (newest first), without their transcripts. Filter by projectId.",
            """{"type":"object","properties":{"projectId":{"type":"string","description":"Only this project's threads."},"limit":{"type":"integer","minimum":1,"maximum":200,"description":"At most this many (default 50)."}}}""", false),
        new("desk_read_thread", "Read a thread's transcript as text: its last messages (user, assistant and tool results), each cut to 4,000 characters.",
            """{"type":"object","required":["sessionId"],"properties":{"sessionId":{"type":"string","description":"The thread's session id."},"last":{"type":"integer","minimum":1,"maximum":200,"description":"How many of the last messages (default 20)."}}}""", false),
        new("desk_list_tasks", "List PiSharp Desktop's Agent Tasks with their schedules, triggers, approval policies, next run and last run.",
            NoArguments, false),
        new("desk_task_runs", "List an Agent Task's runs, newest first: status, reason, summary, cost, changed files.",
            """{"type":"object","required":["taskId"],"properties":{"taskId":{"type":"string"},"limit":{"type":"integer","minimum":1,"maximum":500,"description":"At most this many (default 20)."}}}""", false),
        new("desk_list_mcp_servers", "List the MCP servers PiSharp Desktop knows: the user's, plus a project's when projectId is given. Secret values are masked.",
            """{"type":"object","properties":{"projectId":{"type":"string"}}}""", false),
        new("search_app_docs", "Search PiSharp Desktop's own documentation (the app, the host and its API, the tools, MCP servers, skills and Agent Tasks). Returns the best matching sections.",
            """{"type":"object","required":["query"],"properties":{"query":{"type":"string","description":"Words to look for."},"limit":{"type":"integer","minimum":1,"maximum":20,"description":"At most this many sections (default 5)."}}}""", false),
        new("desk_gpu_status", "Live GPU VRAM usage (per-GPU total/used/free MiB, system RAM, per-process VRAM) and currently loaded local GGUF llama.cpp models.",
            NoArguments, false),
        new("desk_llama_list_models", "List all configured local GGUF llama.cpp models with their quantization, context size, runtime state, estimated VRAM, and live GPU fit analysis (including which idle models would be evicted if loaded).",
            NoArguments, false),
        new("desk_llama_load_model", "Load a configured local GGUF llama.cpp model into GPU memory after checking free VRAM. Automatically evicts idle non-pinned models if needed and allowed by the eviction policy (or forceEvict: true).",
            """{"type":"object","required":["id"],"properties":{"id":{"type":"string","description":"The configured local model ID."},"forceEvict":{"type":"boolean","description":"Override eviction policy: true allows evicting idle non-pinned models, false forbids eviction."}}}""", false, UnsafeReplay: true),
        new("desk_llama_unload_model", "Unload a loaded local GGUF llama.cpp model to free its GPU VRAM (or pass allIdle: true to unload every idle non-pinned model).",
            """{"type":"object","properties":{"id":{"type":"string","description":"The local model ID to unload (omit when allIdle is true)."},"allIdle":{"type":"boolean","description":"When true, unload all idle non-pinned local models."},"force":{"type":"boolean","description":"Force unload even if requests are active (default false)."}}}""", false, UnsafeReplay: true),
        new("desk_create_task", "Create an Agent Task. The arguments are the task: name, target ({kind: \"prompt\", prompt}), cwd, and optionally projectId, model, schedule, triggers, chain, approvals, workspace, overlap, missed, timeoutMinutes and budgetUsd (docs: search_app_docs \"AgentTask\"). schedule is null or one of {kind: \"cron\", expression (5 fields), timeZone (\"local\" or an IANA/Windows id)}, {kind: \"once\", at} or {kind: \"interval\", everyMinutes, anchorAt}; every time (at, anchorAt) is Unix milliseconds (UTC), not an ISO string. Always asks the user.",
            """{"type":"object","required":["name","target","cwd"],"properties":{"name":{"type":"string"},"target":{"type":"object","description":"{kind: \"prompt\", prompt} or {kind: \"job\", jobId, input}."},"cwd":{"type":"string","description":"An absolute folder."},"projectId":{"type":"string"},"model":{"type":"object","properties":{"provider":{"type":"string"},"modelId":{"type":"string"}}},"thinkingLevel":{"type":"string"},"enabled":{"type":"boolean"},"workspace":{"type":"object"},"schedule":{"type":"object","description":"{kind: \"cron\", expression, timeZone}, {kind: \"once\", at} or {kind: \"interval\", everyMinutes}."},"triggers":{"type":"array","items":{"type":"object"}},"chain":{"type":"object"},"approvals":{"type":"object","description":"{mode: \"auto-allow\" | \"ask\" | \"deny\", allow: [{tool, prefix?}]}."},"overlap":{"type":"string","enum":["skip","queue","parallel"]},"missed":{"type":"string","enum":["run-once","skip"]},"timeoutMinutes":{"type":"integer"},"budgetUsd":{"type":"number"}}}""", true),
        new("desk_update_task", "Change an Agent Task: give taskId and the top-level fields to replace (as PATCH /v1/tasks/{id}). Always asks the user.",
            """{"type":"object","required":["taskId"],"properties":{"taskId":{"type":"string"},"name":{"type":"string"},"target":{"type":"object"},"cwd":{"type":"string"},"projectId":{"type":"string"},"model":{"type":"object"},"thinkingLevel":{"type":"string"},"enabled":{"type":"boolean"},"workspace":{"type":"object"},"schedule":{"type":["object","null"]},"triggers":{"type":"array","items":{"type":"object"}},"chain":{"type":["object","null"]},"approvals":{"type":"object"},"overlap":{"type":"string"},"missed":{"type":"string"},"timeoutMinutes":{"type":["integer","null"]},"budgetUsd":{"type":["number","null"]}}}""", true),
        new("desk_run_task", "Run an Agent Task now (its overlap rule applies). Always asks the user.",
            """{"type":"object","required":["taskId"],"properties":{"taskId":{"type":"string"}}}""", true),
        new("desk_pause_task", "Pause (paused: true) or resume (paused: false) an Agent Task's schedule and triggers. Always asks the user.",
            """{"type":"object","required":["taskId","paused"],"properties":{"taskId":{"type":"string"},"paused":{"type":"boolean"}}}""", true),
        new("desk_start_thread", "Start a new PiSharp Desktop thread in a project, optionally with a first message. Always asks the user.",
            """{"type":"object","required":["projectId"],"properties":{"projectId":{"type":"string"},"workspace":{"type":"string","enum":["in-place","worktree"]},"baseBranch":{"type":"string"},"branch":{"type":"string"},"model":{"type":"object","properties":{"provider":{"type":"string"},"modelId":{"type":"string"}}},"thinkingLevel":{"type":"string"},"accessMode":{"type":"string","enum":["ask","allowList","auto"]},"planMode":{"type":"boolean"},"firstMessage":{"type":"string"},"name":{"type":"string"}}}""", true),
        new("desk_add_mcp_server", "Add an MCP server to PiSharp Desktop: config is {command, args?, env?, cwd?} (stdio) or {url, headers?} (HTTP). Always asks the user.",
            """{"type":"object","required":["name","scope","config"],"properties":{"name":{"type":"string"},"scope":{"type":"string","enum":["user","project"]},"projectId":{"type":"string"},"config":{"type":"object"}}}""", true),
        new("desk_update_mcp_server", "Change an MCP server: enable or disable it, or replace its config. Always asks the user.",
            """{"type":"object","required":["name"],"properties":{"name":{"type":"string"},"projectId":{"type":"string"},"enabled":{"type":"boolean"},"config":{"type":"object"}}}""", true),
        new("desk_remove_mcp_server", "Remove an MCP server from PiSharp Desktop. Always asks the user.",
            """{"type":"object","required":["name"],"properties":{"name":{"type":"string"},"projectId":{"type":"string"}}}""", true),
    ];

    /// <summary>The read tools (Allow).</summary>
    public static IReadOnlySet<string> Reads { get; } = Specs.Where(spec => !spec.Writes).Select(spec => spec.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>The tools that change the app (AlwaysAsk).</summary>
    public static IReadOnlySet<string> Writes { get; } = Specs.Where(spec => spec.Writes).Select(spec => spec.Name).ToHashSet(StringComparer.Ordinal);

    public static Extension CreateExtension(Desk desk, string sessionId) => Define.Extension(new Extension
    {
        Name = Name,
        Tools = [.. Specs.Select(spec => Define.Tool(new ToolRegistration
        {
            Name = spec.Name,
            Description = spec.Description,
            Parameters = (Chord.JsonObjectValue)Chord.JsonValue.Parse(spec.Schema),
            // A read can run again after a restart; a change or model load/unload must not happen twice.
            Replay = spec.Writes || spec.UnsafeReplay ? ToolReplay.Unsafe : ToolReplay.Safe,
            Execute = async (arguments, _, context) =>
            {
                var input = JsonNode.Parse(arguments.ToJson()) as JsonObject ?? [];
                try
                {
                    return Result(await RunAsync(desk, spec.Name, input, sessionId, context.CancellationToken).ConfigureAwait(false), false);
                }
                catch (Exception error) when (IsDeskFailure(error))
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

    /// <summary>Failures that are answered with their message (the routes' error kinds).</summary>
    internal static bool IsDeskFailure(Exception error) => error is DeskException or DurableHostException or InsufficientVramException or KeyNotFoundException
        or FileNotFoundException or ArgumentException or FormatException or JsonException or InvalidOperationException or InvalidDataException
        or IOException or UnauthorizedAccessException;

    /// <summary>Runs desk tool <paramref name="name"/> with <paramref name="arguments"/> and answers its JSON text. <paramref name="sessionId"/>
    /// is the calling session, or null for an outside MCP client.</summary>
    /// <exception cref="DeskException">An unknown tool, bad arguments, or the desk's own errors.</exception>
    public static async Task<string> RunAsync(Desk desk, string name, JsonObject arguments, string? sessionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        JsonNode? result = name switch
        {
            "desk_status" => await StatusAsync(desk, cancellationToken).ConfigureAwait(false),
            "desk_list_projects" => DeskJson.ToNode(await desk.ProjectsAsync(cancellationToken).ConfigureAwait(false)),
            "desk_list_threads" => await ThreadsAsync(desk, arguments, cancellationToken).ConfigureAwait(false),
            "desk_read_thread" => await ReadThreadAsync(desk, arguments, cancellationToken).ConfigureAwait(false),
            "desk_list_tasks" => new JsonArray([.. desk.Host.Tasks().Select(task => (JsonNode)Scrub(task.ToJson()))]),
            "desk_task_runs" => TaskRuns(desk, arguments),
            "desk_list_mcp_servers" => await DeskTools.McpAsync(desk, "list", Pick(arguments, "projectId"), cancellationToken).ConfigureAwait(false),
            "search_app_docs" => SearchDocs(arguments),
            "desk_gpu_status" => await GpuStatusAsync(desk, cancellationToken).ConfigureAwait(false),
            "desk_llama_list_models" => await ListLocalModelsAsync(desk, cancellationToken).ConfigureAwait(false),
            "desk_llama_load_model" => await LoadLocalModelAsync(desk, arguments, cancellationToken).ConfigureAwait(false),
            "desk_llama_unload_model" => await UnloadLocalModelAsync(desk, arguments, cancellationToken).ConfigureAwait(false),
            "desk_create_task" => Scrub((await desk.Host.CreateTaskAsync(Without(arguments), cancellationToken).ConfigureAwait(false)).ToJson()),
            "desk_update_task" => Scrub((await desk.Host.UpdateTaskAsync(Required(arguments, "taskId"), Without(arguments, "taskId"), null, cancellationToken)
                .ConfigureAwait(false)).ToJson()),
            "desk_run_task" => (await desk.Host.RunTaskNowAsync(Required(arguments, "taskId"), cancellationToken).ConfigureAwait(false)).ToJson(),
            "desk_pause_task" => Scrub((await desk.Host.SetTaskEnabledAsync(Required(arguments, "taskId"), !(Bool(arguments, "paused")
                ?? throw new DeskException("invalid", "paused must be true or false.")), cancellationToken).ConfigureAwait(false)).ToJson()),
            "desk_start_thread" => DeskJson.ToNode(await desk.CreateThreadAsync(arguments.Deserialize<NewThread>(DeskJson.Options) ?? new NewThread(),
                cancellationToken).ConfigureAwait(false)),
            "desk_add_mcp_server" => await DeskTools.McpAsync(desk, "add", Pick(arguments, "name", "scope", "projectId", "config"), cancellationToken).ConfigureAwait(false),
            "desk_update_mcp_server" => await DeskTools.McpAsync(desk, "update", Pick(arguments, "name", "projectId", "enabled", "config"), cancellationToken)
                .ConfigureAwait(false),
            "desk_remove_mcp_server" => await DeskTools.McpAsync(desk, "remove", Pick(arguments, "name", "projectId"), cancellationToken).ConfigureAwait(false),
            _ => throw new DeskException("not_found", $"No desk tool {name}."),
        };
        return result?.ToJsonString(DeskJson.Options) ?? "null";
    }

    private static async Task<JsonNode> StatusAsync(Desk desk, CancellationToken cancellationToken)
    {
        var status = DeskJson.ToNode(await desk.StatusAsync(cancellationToken).ConfigureAwait(false)).AsObject();
        // The MCP servers: the user's and every project's, counted once each; left out without the MCP area.
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            var servers = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            void Add(JsonNode? list)
            {
                foreach (var server in (list as JsonArray ?? []).OfType<JsonObject>())
                    servers.TryAdd($"{(string?)server["scope"]}|{(string?)server["projectId"]}|{(string?)server["name"]}", server);
            }
            Add(await DeskTools.McpAsync(desk, "list", [], limit.Token).ConfigureAwait(false));
            foreach (var project in desk.Store.Projects())
                Add(await DeskTools.McpAsync(desk, "list", new JsonObject { ["projectId"] = project.Id }, limit.Token).ConfigureAwait(false));
            status["mcpServers"] = servers.Count;
            status["mcpServersConnected"] = servers.Values.Count(server => (string?)server["state"] == "connected");
        }
        catch (Exception error) when (IsDeskFailure(error) || error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // No MCP area, or it failed: the status without the counts.
        }
        return status;
    }

    private static async Task<JsonNode> ThreadsAsync(Desk desk, JsonObject arguments, CancellationToken cancellationToken)
    {
        var projectId = String(arguments, "projectId");
        var limit = Integer(arguments, "limit", 1, 200) ?? 50;
        var threads = (await desk.ThreadsAsync(cancellationToken).ConfigureAwait(false))
            .Where(thread => projectId is null || thread.ProjectId == projectId).Take(limit).ToList();
        return DeskJson.ToNode(threads);
    }

    private static async Task<JsonNode> ReadThreadAsync(Desk desk, JsonObject arguments, CancellationToken cancellationToken)
    {
        var session = desk.Host.ResolveSession(Required(arguments, "sessionId"));
        var last = Integer(arguments, "last", 1, 200) ?? 20;
        var thread = await desk.ThreadAsync(session, cancellationToken).ConfigureAwait(false);
        var messages = new List<JsonObject>();
        if (session.IsAvailable)
        {
            foreach (var item in Transcript.Build(await AgentFrames.ActiveEntriesAsync(session, thread.AgentId, cancellationToken).ConfigureAwait(false)))
            {
                switch (item)
                {
                    case UserItem user:
                        messages.Add(Message("user", user.Text));
                        break;
                    case AssistantItem assistant:
                        var text = string.Join("\n\n", assistant.Blocks.OfType<TextBlockView>().Select(block => block.Text));
                        if (text.Length == 0 && assistant.Error is { } error) text = "(error) " + error;
                        if (text.Length > 0) messages.Add(Message("assistant", text));
                        foreach (var call in assistant.Blocks.OfType<ToolBlockView>().Select(block => block.Call))
                            messages.Add(Message("tool", $"{call.Name}: {call.Result ?? "(no result yet)"}"));
                        break;
                    case ToolResultItem result:
                        messages.Add(Message("tool", $"{result.Name}: {result.Text}"));
                        break;
                }
            }
        }
        return new JsonObject
        {
            ["thread"] = DeskJson.ToNode(thread),
            ["messages"] = new JsonArray([.. messages.Skip(Math.Max(0, messages.Count - last))]),
        };
    }

    private static JsonObject Message(string role, string text) => new() { ["role"] = role, ["text"] = DeskContext.Trim(text, MessageLength) };

    private static JsonNode TaskRuns(Desk desk, JsonObject arguments)
    {
        var taskId = Required(arguments, "taskId");
        if (desk.Host.AgentTask(taskId) is null) throw new DeskException("not_found", $"No task {taskId}.");
        var limit = Integer(arguments, "limit", 1, 500) ?? 20;
        return new JsonArray([.. desk.Host.TaskRuns(new TaskRunQuery(limit, TaskId: taskId)).Select(run => (JsonNode)run.ToJson())]);
    }

    private static JsonNode SearchDocs(JsonObject arguments)
    {
        var query = Required(arguments, "query");
        var limit = Integer(arguments, "limit", 1, 20) ?? 5;
        return new JsonArray([.. AppDocs.Search(query, limit).Select(section => (JsonNode)new JsonObject
        {
            ["doc"] = section.Doc, ["heading"] = section.Heading, ["text"] = section.Text,
        })]);
    }

    private static async Task<JsonNode> GpuStatusAsync(Desk desk, CancellationToken cancellationToken)
    {
        var snap = await desk.LocalLlama.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        return new JsonObject
        {
            ["gpu"] = DeskJson.ToNode(snap.Gpu),
            ["binary"] = DeskJson.ToNode(snap.Binary),
            ["settings"] = DeskJson.ToNode(snap.Settings),
            ["loadedModels"] = new JsonArray([.. snap.Models
                .Where(m => m.Runtime.State is "loaded" or "loading")
                .Select(m => (JsonNode)new JsonObject
                {
                    ["id"] = m.Config.Id,
                    ["name"] = m.Config.Name,
                    ["state"] = m.Runtime.State,
                    ["actualVramMiB"] = m.Runtime.ActualVramMiB,
                    ["estimatedVramMiB"] = m.Estimate.TotalMiB,
                    ["activeRequests"] = m.Runtime.ActiveRequests,
                    ["pinned"] = m.Config.Pinned,
                })]),
        };
    }

    private static async Task<JsonNode> ListLocalModelsAsync(Desk desk, CancellationToken cancellationToken)
    {
        var snap = await desk.LocalLlama.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        return DeskJson.ToNode(snap);
    }

    private static async Task<JsonNode> LoadLocalModelAsync(Desk desk, JsonObject arguments, CancellationToken cancellationToken)
    {
        var id = Required(arguments, "id");
        var forceEvict = Bool(arguments, "forceEvict");
        var loaded = await desk.LocalLlama.LoadModelAsync(id, forceEvict, cancellationToken).ConfigureAwait(false);
        return DeskJson.ToNode(loaded);
    }

    private static async Task<JsonNode> UnloadLocalModelAsync(Desk desk, JsonObject arguments, CancellationToken cancellationToken)
    {
        if (Bool(arguments, "allIdle") == true)
        {
            var unloaded = await desk.LocalLlama.UnloadIdleModelsAsync(cancellationToken).ConfigureAwait(false);
            return new JsonObject { ["unloaded"] = new JsonArray([.. unloaded.Select(id => JsonValue.Create(id))]) };
        }
        var id = Required(arguments, "id");
        var force = Bool(arguments, "force") == true;
        var ok = await desk.LocalLlama.UnloadModelAsync(id, force, cancellationToken).ConfigureAwait(false);
        return new JsonObject { ["id"] = id, ["unloaded"] = ok };
    }

    /// <summary>A task's JSON without anything that looks like a credential (tasks hold none; trigger credentials are issued separately).</summary>
    private static JsonObject Scrub(JsonObject json)
    {
        foreach (var key in json.Select(pair => pair.Key).ToList())
        {
            var value = json[key];
            if (key.Contains("token", StringComparison.OrdinalIgnoreCase) || key.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
                value is JsonValue text && text.TryGetValue<string>(out var s) && s.StartsWith("dpi_", StringComparison.Ordinal))
                json.Remove(key);
            else if (value is JsonObject inner) Scrub(inner);
            else if (value is JsonArray items) foreach (var item in items.OfType<JsonObject>()) Scrub(item);
        }
        return json;
    }

    private static JsonObject Without(JsonObject arguments, params string[] names)
    {
        var copy = (JsonObject)arguments.DeepClone();
        foreach (var name in names) copy.Remove(name);
        return copy;
    }

    private static JsonObject Pick(JsonObject arguments, params string[] names)
    {
        var picked = new JsonObject();
        foreach (var name in names)
            if (arguments.TryGetPropertyValue(name, out var value) && value is not null) picked[name] = value.DeepClone();
        return picked;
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
