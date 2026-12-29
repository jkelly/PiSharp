// Pi 06a466935536f8c9bcacb2d5efc0fc021be1bdff (MIT): packages/coding-agent/src/core/session-manager.ts.
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Cli.Pi;

// session-manager.ts writes every entry as `${JSON.stringify(entry)}\n`. The SessionFormat/*.scenario.json goldens hold the files the
// installed @earendil-works/pi-coding-agent@1.1.0 (`pi --mode rpc --offline`) wrote for scripted conversations against an offline fake
// provider (the capture root is <ROOT>, Pi's package directory <PIPKG>). The same RPC steps and provider responses are replayed through
// PiSharp's Pi entry and both files are compared entry by entry after only ids, timestamps and durations are replaced by placeholders
// (their formats are checked first; a parent session path keeps only its file name format). Every line must also be byte-identical to
// JSON.stringify of its own value. Each scenario holds its runs (one `pi --mode rpc` process each over the same home and project, the
// RPC commands sent one at a time after the previous one settled), the provider responses in request order, the method and path of each
// request Pi sent (the models.json base URLs point every provider, built-in ones included, at the fake server; PiSharp must send the
// same paths), the project files, extra environment variables and the models.json/settings.json it ran with. Paths are compared with / separators (the goldens were captured on Windows). A scenario with
// "extensions" loads a TypeScript extension and needs the Pi runtime the ExtensionParity suite installs; it is skipped without it.
// SESSFMT_DIR replays another golden directory and SESSFMT_DUMP writes PiSharp's files and RPC output for inspection.
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> SessionFormatCases()
    {
        var directory = Environment.GetEnvironmentVariable("SESSFMT_DIR") is { Length: > 0 } custom ? custom : Path.Combine(AppContext.BaseDirectory, "SessionFormat");
        if (!Directory.Exists(directory)) return [];
        return Directory.GetFiles(directory, "*.scenario.json").Order(StringComparer.Ordinal)
            .Select(file => ("session-format." + Path.GetFileName(file)[..^".scenario.json".Length], (Func<Task>)(() => SessionFormatScenario(file))));
    }

    private static async Task SessionFormatScenario(string file)
    {
        var scenario = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        var name = scenario["name"]!.GetValue<string>();
        // Captured with an earlier catalog, where openrouter ~anthropic/claude-haiku-latest was an openai-completions row. The
        // @earendil-works/pi-ai@1.5.0 openrouter.json makes it anthropic-messages, so the captured /chat/completions exchange no longer
        // applies; it needs a new capture from Pi 1.5.0 (CliSync sync150.openrouter-anthropic-latest-alias-speaks-messages covers the route).
        if (name == "override-openrouter" && Environment.GetEnvironmentVariable("SESSFMT_DIR") is not { Length: > 0 })
            throw new SkipException("override-openrouter was captured before ~anthropic/claude-haiku-latest moved to anthropic-messages (pi-ai 1.5.0)");
        using var sandbox = new Sandbox("sessfmt-" + name);
        foreach (var (relative, text) in scenario["files"]!.AsObject()) sandbox.Write(Path.Combine(sandbox.Cwd, relative), text!.GetValue<string>());
        // The capture pointed the providers at the fake server through models.json base URLs ({base}); the injected handler answers
        // every address here, and the request paths the overrides produce are compared with Pi's.
        var models = JsonNode.Parse(scenario["models"]!.ToJsonString().Replace("{base}", "http://127.0.0.1:9", StringComparison.Ordinal))!.AsObject();
        if (models["providers"] is JsonObject providers && providers["anthropic"] is JsonObject anthropic && !anthropic.ContainsKey("models"))
            anthropic["models"] = JsonNode.Parse("""[{"id":"claude-sonnet-4-5","name":"Claude Sonnet 4.5 (latest)","api":"anthropic-messages","reasoning":true,"input":["text","image"],"cost":{"input":3,"output":15,"cacheRead":0.3,"cacheWrite":3.75},"contextWindow":200000,"maxTokens":64000,"compat":{"supportsStrictTools":true}}]""");
        sandbox.Write(Path.Combine(sandbox.AgentDir, "models.json"), models.ToJsonString());
        if (scenario["settings"] is JsonObject settings) sandbox.Write(Path.Combine(sandbox.AgentDir, "settings.json"), settings.ToJsonString());
        sandbox.Vars["OPENAI_API_KEY"] = "sk-test-key";
        foreach (var (variable, value) in scenario["env"]?.AsObject() ?? []) sandbox.Vars[variable] = value!.GetValue<string>();
        if (scenario["extensions"]?.GetValue<bool>() == true)
        {
            // TypeScript extensions run on the Pi 1.1.0 packages the ExtensionParity suite installs once per machine (PiNodeRuntime).
            var runtime = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "pisharp-ext-parity-pi-runtime", PiSharp.Cli.Extensions.Pi.PiNodeRuntime.PiVersion);
            if (!Directory.Exists(Path.Combine(runtime, "node_modules"))) throw new SkipException("Needs the Pi extension runtime the ExtensionParity suite installs: " + runtime);
            sandbox.Vars["PISHARP_PI_RUNTIME_DIR"] = runtime;
            foreach (var variable in new[] { "PATH", "PATHEXT", "SystemRoot", "PISHARP_NODE" })
                if (Environment.GetEnvironmentVariable(variable) is { } value) sandbox.Vars[variable] = value;
        }
        var responses = scenario["responses"]!.AsArray();
        sandbox.Respond = (_, index) => index < responses.Count
            ? new HttpResponseMessage((HttpStatusCode)responses[index]!["status"]!.GetValue<int>())
            { Content = new StringContent(responses[index]!["body"]!.GetValue<string>(), Encoding.UTF8, responses[index]!["contentType"]!.GetValue<string>()) }
            : AnthropicError(500, "no scripted response " + index);
        // Each run is one `pi --mode rpc` process over the same home, agent directory and project (a later run may --continue).
        var problems = new List<string>(); var next = 0; var events = new List<string>();
        foreach (var run in scenario["runs"]!.AsArray())
        {
            var steps = run!["steps"]!.AsArray().Select(step => step!.AsObject()).ToArray();
            var first = next; var input = new ScriptedInput();
            void Send()
            {
                if (next - first >= steps.Length) { input.Complete(); return; }
                var step = steps[next - first];
                var command = new JsonObject { ["id"] = (++next).ToString(System.Globalization.CultureInfo.InvariantCulture) };
                foreach (var (key, value) in step)
                {
                    // "$fork:N" names the N-th entry id of the last get_fork_messages response.
                    if (value is JsonValue text && text.GetValueKind() == JsonValueKind.String && text.GetValue<string>().StartsWith("$fork:", StringComparison.Ordinal))
                    {
                        string[] seen; lock (events) seen = [.. events];
                        var forks = seen.Select(line => JsonNode.Parse(line)!).Last(line => line["type"]?.GetValue<string>() == "response" &&
                            line["command"]?.GetValue<string>() == "get_fork_messages")["data"]!["messages"]!.AsArray();
                        command[key] = forks[int.Parse(text.GetValue<string>()[6..], System.Globalization.CultureInfo.InvariantCulture)]!["entryId"]!.DeepClone();
                    }
                    else command[key] = value?.DeepClone();
                }
                input.Send(command.ToJsonString());
            }
            using var output = new LineOutput(line =>
            {
                lock (events) events.Add(line.ToJsonString());
                var type = line["type"]?.GetValue<string>();
                var prompt = next > first && steps[next - first - 1]["type"]!.GetValue<string>() == "prompt";
                var current = next.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var answered = type == "response" && line["id"]?.GetValue<string>() == current;
                if (answered && line["success"]?.GetValue<bool>() == false) lock (problems) problems.Add("step " + current + ": " + line["error"]);
                // A prompt the session handles without a run (an extension command) settles with its response.
                var settled = answered && (line["success"]?.GetValue<bool>() == false || line["data"]?["disposition"]?.GetValue<string>() == "handled");
                if (prompt ? type == "agent_settled" || settled : answered) Send();
            });
            using var stdout = new StringWriter(); using var stderr = new StringWriter();
            var host = sandbox.Host(stdout, stderr, null, rpcInput: input, rpcOutput: output) with { StdoutIsTty = false };
            Send();
            var code = await PiCommand.RunAsync(["--mode", "rpc", "--offline", .. run["args"]!.AsArray().Select(arg => arg!.GetValue<string>())], host, CancellationToken.None);
            if (Environment.GetEnvironmentVariable("SESSFMT_DUMP") is { Length: > 0 } eventsDump)
            { Directory.CreateDirectory(eventsDump); File.WriteAllLines(Path.Combine(eventsDump, name + ".events.jsonl"), events); File.WriteAllText(Path.Combine(eventsDump, name + ".stderr.txt"), stderr.ToString()); }
            Equal(0, code, "rpc exit; " + stderr);
        }
        var expected = scenario["expected"]!.AsArray().Select(lines => lines!.AsArray().Select(line => line!.GetValue<string>()).ToArray()).ToArray();
        // Files in creation order: by their header's timestamp, then name.
        var files = sandbox.SessionFiles().OrderBy(path => JsonNode.Parse(File.ReadLines(path).First())!["timestamp"]!.GetValue<string>(), StringComparer.Ordinal)
            .ThenBy(path => path, StringComparer.Ordinal).ToArray();
        var actual = files.Select(path => File.ReadAllText(path)).ToArray();
        if (Environment.GetEnvironmentVariable("SESSFMT_DUMP") is { Length: > 0 } dump)
        {
            Directory.CreateDirectory(dump);
            for (var index = 0; index < actual.Length; index++)
                File.WriteAllText(Path.Combine(dump, name + (actual.Length > 1 ? "." + index : "") + ".jsonl"), Scrub(actual[index], sandbox.Root), new UTF8Encoding(false));
        }
        Equal(expected.Length, actual.Length, "session file count");
        for (var index = 0; index < actual.Length; index++)
        {
            Check(actual[index].EndsWith('\n'), "every entry line ends with LF");
            var lines = actual[index].Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
                if (PiSharp.AI.StreamingJson.JsonReformat(line) != line) problems.Add("not JSON.stringify(entry): " + line);
            var want = NormalizeSession(FollowPi191(FollowReviewedThinkingCheckpoint(expected[index].Select(FollowPi120).Select(FollowPi150).Select(FollowPi190), name)), "pi + authored C13 delta", problems);
            var have = NormalizeSession(lines.Select(line => Scrub(line, sandbox.Root)), "pisharp", problems);
            for (var line = 0; line < Math.Max(want.Count, have.Count); line++)
            {
                var left = line < want.Count ? want[line] : "<missing>"; var right = line < have.Count ? have[line] : "<missing>";
                if (left != right) problems.Add($"file {index} line {line + 1}:\n  pi:      {left}\n  pisharp: {right}");
            }
        }
        if (scenario["requests"] is JsonArray requests)
        {
            var want = requests.Select(request => request!["method"]!.GetValue<string>() + " " + request["url"]!.GetValue<string>()).ToArray();
            var have = sandbox.Requests.Select(request => request.Method + " " + new Uri(request.Url).PathAndQuery).ToArray();
            if (!want.SequenceEqual(have, StringComparer.Ordinal)) problems.Add("requests:\n  pi:      " + string.Join(", ", want) + "\n  pisharp: " + string.Join(", ", have));
        }
        Check(problems.Count == 0, string.Join("\n", problems));
    }

    // Authored delta, never a recapture: C13 at upstream 7860ff52 (frozen audit 7d073328) records the effective live thinking
    // selection on the destination branch before its next prompt. Preserve every original captured line and field except the
    // second user's new checkpoint parent and the subsequently restored third response's thinkingLevel. Compare the added
    // checkpoint byte-for-byte after the same identity/time normalization as every other entry; no actual record is ignored.
    private static IEnumerable<string> FollowReviewedThinkingCheckpoint(IEnumerable<string> captured, string scenario)
    {
        if (scenario is not ("resume" or "resumemodel")) return captured;
        var lines = captured.Select(line => JsonNode.Parse(line)!.AsObject()).ToList();
        var user = lines.Single(line => line["type"]?.GetValue<string>() == "message" && line["message"]?["role"]?.GetValue<string>() == "user" &&
            line["message"]?["content"]?[0]?["text"]?.GetValue<string>() == "second");
        const string checkpointId = "f0000001";
        Check(lines.All(line => line["id"]?.GetValue<string>() != checkpointId), "authored checkpoint identity must be fresh");
        var level = scenario == "resume" ? "low" : "high";
        var checkpoint = new JsonObject
        {
            ["type"] = "thinking_level_change", ["id"] = checkpointId, ["parentId"] = user["parentId"]!.DeepClone(),
            ["timestamp"] = user["timestamp"]!.DeepClone(), ["thinkingLevel"] = level
        };
        user["parentId"] = checkpointId;
        lines.Insert(lines.IndexOf(user), checkpoint);
        if (scenario == "resumemodel")
        {
            var third = lines.Single(line => line["message"]?["responseId"]?.GetValue<string>() == "msg_3")["message"]!;
            Equal("low", third["thinkingLevel"]!.GetValue<string>(), "historical third turn used the uncheckpointed level");
            third["thinkingLevel"] = "high"; // --continue now restores the acknowledged high checkpoint.
        }
        return lines.Select(line => line.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    /// <summary>The sandbox root becomes &lt;ROOT&gt; and the application directory (where the docs the system prompt names live) Pi's
    /// package directory, as in the goldens.</summary>
    private static string Scrub(string text, string root)
    {
        static string Escaped(string value) => JsonSerializer.Serialize(value, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })[1..^1];
        var application = Path.Combine(root, "app");
        var package = Path.Combine("<PIPKG>", "@earendil-works", "pi-coding-agent");
        // The codemode description names the docs next to the running binaries.
        var binaries = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return text.Replace(Escaped(application), Escaped(package), StringComparison.Ordinal).Replace(Escaped(binaries), Escaped(package), StringComparison.Ordinal)
            .Replace(Escaped(root), "<ROOT>", StringComparison.Ordinal).Replace(root.Replace('\\', '/'), "<ROOT>", StringComparison.Ordinal);
    }

    private static readonly Regex IsoTimestamp = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", RegexOptions.CultureInvariant);
    private static readonly Regex EntryId = new("^[0-9a-f]{8}$", RegexOptions.CultureInvariant);
    private static readonly Regex SessionFileName = new(@"^\d{4}-\d{2}-\d{2}T\d{2}-\d{2}-\d{2}-\d{3}Z_[0-9a-f]{8}-[0-9a-f]{4}-7[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}\.jsonl$", RegexOptions.CultureInvariant);
    private static readonly Regex SessionId = new("^[0-9a-f]{8}-[0-9a-f]{4}-7[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", RegexOptions.CultureInvariant);

    /// <summary>Replaces ids (consistently, in order of appearance), ISO and epoch timestamps and durations after checking their formats.</summary>
    /// <summary>Authored, not captured: the Pi 1.2.0 texts that replace texts of the 1.1.0 captures (decision 0006: oracle fixtures are
    /// not recaptured). Each pair is a change in the pinned 1.2.0 source, applied to the golden line before the comparison.</summary>
    private static readonly (string Old, string New)[] Pi120TextChanges =
    [
        // extensions/codemode/tool.ts DESCRIPTION_INTRO: a tool that declares an object result resolves on failure too.
        ("and rejects with an Error on failure. Calls still running when the script ends are cancelled.",
            "and rejects with an Error on failure. A tool whose declaration returns an object resolves on failure too when it returned that object; check its fields. Calls still running when the script ends are cancelled."),
    ];

    /// <summary>Authored, not captured: the Pi 1.5.0 texts that replace texts of the captures, applied after the 1.2.0 ones. They are
    /// the default prompt texts (core/system-prompt.ts and tools/edit.ts editToolSystemPromptContribution at the 1.5.0 pin), as they
    /// appear JSON-escaped in the golden lines (no golden lists skills), and pi-schema's tool argument errors.</summary>
    private static readonly (string Old, string New)[] Pi150TextChanges =
    [
        ("You are an expert coding assistant operating inside pi, a coding agent harness. You help users by reading files, executing commands, editing code, and writing new files.",
            "You are a coding assistant running inside pi, a coding agent harness. Help users inspect files, run commands, and modify code."),
        ("In addition to the tools above, you may have access to other custom tools depending on the project.", "Additional tools may be available."),
        ("- Use edit for precise changes (edits[].oldText must match exactly)\\n- When changing multiple separate locations in one file, use one edit call with multiple entries in edits[] instead of multiple edit calls\\n- Each edits[].oldText is matched against the original file, not after earlier edits are applied. Do not emit overlapping or nested edits. Merge nearby changes into one edit.\\n- Keep edits[].oldText as small as possible while still being unique in the file. Do not pad with large unchanged regions.",
            "- Use edit for targeted changes. Batch changes to one file in a single call.\\n- Each edits[].oldText must exactly and uniquely match the original file. Keep matches short and non-overlapping; merge nearby changes without including large unchanged regions."),
        ("read only when the user asks about pi itself,", "read only when the user asks about the harness itself,"),
        ("adding models (docs/models.md), pi packages (docs/packages.md)", "adding models (docs/models.md), packages (docs/packages.md)"),
        ("\\n- When working on pi topics, read the docs and examples, and follow .md cross-references before implementing\\n- Always read pi .md files completely and follow links to related docs (e.g., tui.md for TUI API details)",
            "\\n- Before implementing harness changes, read the relevant docs and examples in full, following related cross-references."),
        // ai/src/utils/validation.ts: validateToolArguments reports pi-schema's errors, a missing property at its own path.
        ("  - path: must have required properties path", "  - path: missing"),
    ];

    /// <summary>Authored, not captured: the Pi 1.6.0 texts (faac585884ae2c013a6b1400f3e9e77f10b34bac) that replace texts of the
    /// captures, applied after the 1.5.0 ones: the find <c>pattern</c> and grep <c>glob</c> parameter descriptions of
    /// core/tools/find.ts and core/tools/grep.ts (#12066), as the tool declarations carry them.</summary>
    private static readonly (string Old, string New)[] Pi160TextChanges =
    [
        ("Glob pattern to match files, e.g. '*.ts', '**/*.json', or 'src/**/*.spec.ts'",
            "Glob pattern relative to the search directory, e.g. 'src/**/*.ts'. Without '/', e.g. '*.ts', it matches file names at any depth"),
        ("Filter files by glob pattern, e.g. '*.ts' or '**/*.spec.ts'",
            "Filter files by glob pattern relative to path, e.g. 'src/**/*.ts'. Without '/', e.g. '*.ts', it matches file names at any depth"),
    ];

    private static string FollowPi120(string line)
    {
        foreach (var (old, replacement) in Pi120TextChanges) line = line.Replace(old, replacement, StringComparison.Ordinal);
        foreach (var (old, replacement) in Pi150TextChanges) line = line.Replace(old, replacement, StringComparison.Ordinal);
        foreach (var (old, replacement) in Pi160TextChanges) line = line.Replace(old, replacement, StringComparison.Ordinal);
        // Pi 1.7.0 core/tools/bash.ts adds the optional spill failure to its generated tool declaration.
        return line.Replace("full_output_path?, exit_code, wall_time_seconds", "full_output_path?, full_output_error?, exit_code, wall_time_seconds", StringComparison.Ordinal);
    }

    /// <summary>Authored, not captured: Pi f9a26365 (1.5.0) models.ts calculateCost ends with <c>usage.cost.totalFromProvider = false</c>,
    /// so every cost it prices gains that field after <c>total</c>. The captures predate it; this adds it to each five-field cost. The
    /// one error message here (retry: an HTTP 500 before any response) is never priced: the provider's catch keeps its initial usage.</summary>
    private static readonly Regex CalculatedCost =
        new(@"(""cost"":\{""input"":[^,{}]+,""output"":[^,{}]+,""cacheRead"":[^,{}]+,""cacheWrite"":[^,{}]+,""total"":[^,{}]+)\}", RegexOptions.CultureInvariant);

    private static string FollowPi150(string line) => line.Contains("\"stopReason\":\"error\"", StringComparison.Ordinal) ? line
        : CalculatedCost.Replace(line, "$1,\"totalFromProvider\":false}");

    /// <summary>Authored Pi 1.9.0 codemode deltas over captured v1.2.0 scenarios: direct tools resolving to text (edit, write) omit
    /// their Codemode suffix, and the codemode tool carries the 1.9.0 api() description.</summary>
    private static string FollowPi190(string line)
    {
        if (!line.Contains("\"toolsAdded\"", StringComparison.Ordinal)) return line;
        var root = JsonNode.Parse(line)!.AsObject();
        if (root["message"]?["toolsAdded"] is not JsonArray tools) return line;
        var changed = false;
        foreach (var item in tools.OfType<JsonObject>())
        {
            var name = item["name"]?.GetValue<string>();
            var description = item["description"]?.GetValue<string>();
            if (description is null) continue;
            if (name is "edit" or "write")
            {
                var suffix = $"\n\nCodemode: `tools.{name}(args)` resolves to a string.";
                if (description.EndsWith(suffix, StringComparison.Ordinal))
                {
                    item["description"] = description[..^suffix.Length];
                    changed = true;
                }
            }
            else if (name == "codemode")
            {
                var docsMatch = Regex.Match(description, @"Read (.+?) first\.$", RegexOptions.CultureInvariant);
                if (docsMatch.Success)
                {
                    item["description"] =
                        "Run JavaScript in a sandbox: the input is the raw body of an async function (not JSON, no code fence). Tools are `await tools.<name>(args)`: the tools you are offered, and the tools and namespaces in the `codemode` section. Calls resolve to JSON values, or text for tools without an output type, and reject on failure, unless a tool with an output type resolves with a value reporting it (check its fields). Only what you `return` or `text()` comes back, so filter, join and count inside the script. The sandbox is plain JavaScript without Node or browser APIs (no `process`, `require`, `fs`, `fetch` or timers): reach files, commands and the network through tools.\n" +
                        "Before first use, `return await api(...)` shows APIs: a namespace (signatures, or its tool names when it is large), tools by name (with their whole documentation), or `{ query: \"what you want to do\", namespace? }` to search. Ask for everything you need in one call; \"\u2026\" marks text cut short.\n" +
                        "Also: `console.log()`, `image(dataUrlOrImageBlock)`, `exit()`, `store(key, value)`/`load(key)` across calls, an optional first line `// @options: {\"max_output_tokens\": 10000, \"timeout_ms\": 60000}`.\n" +
                        "`models`: classifiers and image generation, described in the same file. When a script does not work as described: " + docsMatch.Groups[1].Value + ".";
                    changed = true;
                }
            }
        }
        return changed ? root.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) : line;
    }

    /// <summary>Authored Pi 1.9.1 delta over captured v1.2.0 scenarios: system prompt sections insert <c>model</c> before <c>cwd</c>
    /// on full section writes and compaction snapshots, and emit <c>{ sections: { model } }</c> before the next user prompt after a
    /// mid-session <c>model_change</c>.</summary>
    private static IEnumerable<string> FollowPi191(IEnumerable<string> lines)
    {
        string? provider = null, modelId = null, lastRenderedModel = null, pendingModelDelta = null, prevId = null, rewireFrom = null, rewireTo = null;
        var hasSystemPrompt = false;
        var syntheticCounter = 0;
        var jsonOptions = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        string RenderModelSection(string p, string m)
        {
            var name = m;
            if (PiSharp.AI.Catalogs.CurrentModelCatalog.Get(p) is { } currentCatalog &&
                currentCatalog.TryGetModel(PiSharp.AI.Catalogs.CatalogModelType.Chat, m, out var currentModel) &&
                currentModel!.Raw.Value.TryGetProperty("name", out var currentRawName))
                name = currentRawName.GetString()!;
            else if (PiSharp.Cli.Models.BuiltinModelCatalog.ShardHashes.ContainsKey(p) &&
                PiSharp.Cli.Models.BuiltinModelCatalog.Get(p) is { } builtinCatalog &&
                builtinCatalog.TryGetModel(PiSharp.AI.Catalogs.CatalogModelType.Chat, m, out var builtinModel) &&
                builtinModel!.Raw.Value.TryGetProperty("name", out var builtinRawName))
                name = builtinRawName.GetString()!;
            var details = name == m ? $"provider: {p}" : $"id: {m}, provider: {p}";
            return $"<model>\nYou are powered by the model {name} ({details}).\n</model>";
        }

        static bool PatchSections(JsonObject container, string rendered)
        {
            if (container["sections"] is not JsonObject sections || !sections.ContainsKey("cwd") || sections.ContainsKey("model"))
                return false;
            var updated = new JsonObject();
            foreach (var pair in sections)
            {
                if (pair.Key == "cwd") updated["model"] = rendered;
                updated[pair.Key] = pair.Value?.DeepClone();
            }
            container["sections"] = updated;
            return true;
        }

        var parsed = lines.Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
        for (var i = 0; i < parsed.Count; i++)
        {
            var root = parsed[i];
            var entryType = root["type"]?.GetValue<string>();

            if (entryType == "message" && root["message"]?["role"]?.GetValue<string>() == "user" && hasSystemPrompt && pendingModelDelta is null)
            {
                for (var j = i + 1; j < parsed.Count; j++)
                {
                    if (parsed[j]["type"]?.GetValue<string>() == "message" && parsed[j]["message"]?["role"]?.GetValue<string>() == "assistant")
                    {
                        var ap = parsed[j]["message"]?["provider"]?.GetValue<string>();
                        var am = parsed[j]["message"]?["model"]?.GetValue<string>();
                        if (ap is not null && am is not null)
                        {
                            var nextRendered = RenderModelSection(ap, am);
                            if (nextRendered != lastRenderedModel)
                            {
                                pendingModelDelta = nextRendered;
                                lastRenderedModel = nextRendered;
                            }
                        }
                        break;
                    }
                }
            }

            if (pendingModelDelta is not null && entryType == "message" && root["message"]?["role"]?.GetValue<string>() == "user")
            {
                var synId = (++syntheticCounter).ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
                var ts = root["timestamp"]?.DeepClone() ?? JsonValue.Create("1970-01-01T00:00:00.000Z");
                var msgTs = root["message"]!["timestamp"]?.DeepClone() ?? JsonValue.Create(0);
                var syn = new JsonObject
                {
                    ["type"] = "message",
                    ["id"] = synId,
                    ["parentId"] = prevId,
                    ["timestamp"] = ts,
                    ["message"] = new JsonObject
                    {
                        ["role"] = "system",
                        ["content"] = "",
                        ["sections"] = new JsonObject { ["model"] = pendingModelDelta },
                        ["timestamp"] = msgTs
                    }
                };
                yield return syn.ToJsonString(jsonOptions);
                rewireFrom = prevId;
                rewireTo = synId;
                prevId = synId;
                pendingModelDelta = null;
            }

            if (rewireFrom is not null && root["parentId"]?.GetValue<string>() == rewireFrom)
            {
                root["parentId"] = rewireTo;
                rewireFrom = null;
                rewireTo = null;
            }

            if (entryType == "model_change")
            {
                provider = root["provider"]?.GetValue<string>();
                modelId = root["modelId"]?.GetValue<string>();
                if (hasSystemPrompt && provider is not null && modelId is not null)
                {
                    var nextRendered = RenderModelSection(provider, modelId);
                    if (nextRendered != lastRenderedModel)
                    {
                        pendingModelDelta = nextRendered;
                        lastRenderedModel = nextRendered;
                    }
                }
            }
            else if (provider is not null && modelId is not null)
            {
                var rendered = RenderModelSection(provider, modelId);
                if (root["message"] is JsonObject msg && PatchSections(msg, rendered))
                {
                    hasSystemPrompt = true;
                    lastRenderedModel = rendered;
                    pendingModelDelta = null;
                }
                if (root["systemMessage"] is JsonObject sysMsg)
                    PatchSections(sysMsg, rendered);
            }

            if (root["id"]?.GetValue<string>() is { } id) prevId = id;
            yield return root.ToJsonString(jsonOptions);
        }
    }

    private static List<string> NormalizeSession(IEnumerable<string> lines, string side, List<string> problems)
    {
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var result = new List<string>();
        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        string Id(string value)
        {
            if (!EntryId.IsMatch(value)) problems.Add($"{side}: entry id '{value}' is not 8 hex characters");
            if (!ids.TryGetValue(value, out var mapped)) ids[value] = mapped = "<id" + (ids.Count + 1) + ">";
            return mapped;
        }
        void Walk(JsonNode? node, bool top, bool header)
        {
            if (node is JsonArray array) { foreach (var item in array) Walk(item, false, false); return; }
            if (node is not JsonObject value) return;
            foreach (var (key, child) in value.ToArray())
            {
                if (child is JsonValue scalar && scalar.GetValueKind() == JsonValueKind.String)
                {
                    var text = scalar.GetValue<string>();
                    if (key == "timestamp")
                    {
                        if (!IsoTimestamp.IsMatch(text)) problems.Add($"{side}: timestamp '{text}' is not Date.toISOString()");
                        value[key] = "<iso>";
                    }
                    else if (top && key == "id" && header)
                    {
                        if (!SessionId.IsMatch(text) && !EntryId.IsMatch(text)) problems.Add($"{side}: session id '{text}' is not a uuidv7");
                        value[key] = "<session>";
                    }
                    else if (top && header && key == "parentSession")
                    {
                        // <agent dir>/sessions/--<encoded cwd>--/<timestamp>_<uuidv7>.jsonl: the encoded directory holds the sandbox path.
                        var name = text.Replace('\\', '/');
                        if (!name.StartsWith("<ROOT>/home/.pi/agent/sessions/--", StringComparison.Ordinal) ||
                            !SessionFileName.IsMatch(name[(name.LastIndexOf('/') + 1)..])) problems.Add($"{side}: parentSession '{text}' is not a session file path");
                        value[key] = "<parent session file>";
                    }
                    else if ((top && key is "id" or "parentId" or "targetId" or "firstKeptEntryId" or "fromId") || (key == "fromId" && ids.ContainsKey(text)))
                        value[key] = Id(text);
                }
                else if (child is JsonValue number && number.GetValueKind() == JsonValueKind.Number && key is "timestamp" or "durationMs")
                {
                    if (!long.TryParse(number.ToJsonString(), out _)) problems.Add($"{side}: {key} {number.ToJsonString()} is not an integer");
                    value[key] = "<" + key + ">";
                }
                else Walk(child, false, false);
            }
        }
        foreach (var line in lines)
        {
            var node = JsonNode.Parse(line)!;
            Walk(node, true, node["type"]?.GetValue<string>() == "session");
            // The goldens were captured on Windows: path separators are compared as /.
            result.Add(node.ToJsonString(options).Replace(@"\\", "/", StringComparison.Ordinal));
        }
        return result;
    }
}
