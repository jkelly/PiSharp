// Pi 06a466935536f8c9bcacb2d5efc0fc021be1bdff (MIT): packages/agent/src/agent-loop.ts (prepareToolCall) and
// packages/ai/src/utils/validation.ts (validateToolArguments) through the Pi entry: the tool runs with the coerced arguments, a
// failure is the error result whose text is the validation message, and the session keeps the model's arguments.
using System.Text.Json;
using PiSharp.Cli.Mcp;
using PiSharp.Cli.Pi;
using PiSharp.Contracts;
using PiSharp.Extensions.Mcp.Runtime;

internal static partial class Program
{
    /// <summary>A fake MCP server with one tool whose plain JSON schema requires an integer; tools/call echoes its arguments.</summary>
    private sealed class EchoMcpChannel : IMcpAdmittedRequestChannel
    {
        public List<string> Calls { get; } = [];
        public ValueTask StartAsync(CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask ConfigureRootsAsync(JsonData roots, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask NotifyAsync(string method, JsonData? parameters, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask<JsonData> RequestAsync(string method, JsonData? parameters, McpRequestOptions options, CancellationToken token)
        {
            if (method == "initialize")
                return ValueTask.FromResult(JsonData.Parse("{\"protocolVersion\":\"2025-11-25\",\"serverInfo\":{\"name\":\"fixture\",\"version\":\"1\"},\"capabilities\":{\"tools\":{}}}"));
            if (method == "tools/list")
                return ValueTask.FromResult(JsonData.Parse("""
                    {"tools":[{"name":"count","description":"Counts.","inputSchema":{"type":"object","properties":{"n":{"type":"integer"},"flag":{"type":"boolean"}},"required":["n"]}}]}
                    """));
            if (method == "tools/call")
            {
                var arguments = parameters!.Value.GetProperty("arguments").GetRawText();
                lock (Calls) Calls.Add(arguments);
                return ValueTask.FromResult(JsonData.Parse(JsonSerializer.Serialize(new { content = new[] { new { type = "text", text = "got " + arguments } } })));
            }
            return ValueTask.FromException<JsonData>(new IOException("Unexpected MCP request " + method));
        }
        public Task CloseAsync() => Task.CompletedTask;
    }

    /// <summary>The tool_result block the model received in <paramref name="request"/>'s last message: its text and is_error.</summary>
    private static (string Text, bool IsError) ToolResultBlock(Seen request)
    {
        var messages = request.Json.GetProperty("messages");
        var block = messages[messages.GetArrayLength() - 1].GetProperty("content").EnumerateArray().First(item => item.GetProperty("type").GetString() == "tool_result");
        var content = block.GetProperty("content");
        var text = content.ValueKind == JsonValueKind.String ? content.GetString()!
            : string.Concat(content.EnumerateArray().Where(item => item.GetProperty("type").GetString() == "text").Select(item => item.GetProperty("text").GetString()));
        return (text, block.TryGetProperty("is_error", out var error) && error.GetBoolean());
    }

    private static IEnumerable<(string, Func<Task>)> ValidationCases() =>
    [
        ("validation.read-runs-with-coerced-arguments-and-the-session-keeps-the-model-arguments", async () =>
        {
            using var sandbox = new Sandbox("validation-coerce");
            sandbox.UseFullAnthropicTranscript();
            var file = sandbox.Write(Path.Combine(sandbox.Cwd, "lines.txt"), "one\ntwo\nthree\nfour");
            sandbox.Respond = (_, index) => index == 0 ? AnthropicToolCall("read", new { path = file, offset = "2", limit = "2" }) : AnthropicText("done");
            var (code, stdout, stderr) = await sandbox.Run("-p", "--provider", "anthropic", "--model", "claude-haiku-4-5", "read it");
            Equal(0, code, "exit; " + stderr);
            Equal("done\n", stdout, "answer");
            var (text, isError) = ToolResultBlock(sandbox.Requests[1]);
            Equal(false, isError, "coerced read is not an error: " + text);
            Equal("two\nthree\n\n[1 more lines in file. Use offset=4 to continue.]", text, "read received offset 2 and limit 2 as numbers");
            // The persisted assistant message (and the request replaying it) keeps the model's string arguments.
            var replayed = sandbox.Requests[1].Json.GetProperty("messages").EnumerateArray().SelectMany(message => message.GetProperty("content").ValueKind == JsonValueKind.Array
                ? message.GetProperty("content").EnumerateArray() : []).First(block => block.GetProperty("type").GetString() == "tool_use");
            Equal("\"2\"", replayed.GetProperty("input").GetProperty("limit").GetRawText(), "replayed tool_use input");
            var session = File.ReadAllLines(sandbox.SessionFiles().Single()).Select(line => JsonDocument.Parse(line).RootElement)
                .Where(entry => entry.GetProperty("type").GetString() == "message" && entry.GetProperty("message").GetProperty("role").GetString() == "assistant")
                .SelectMany(entry => entry.GetProperty("message").GetProperty("content").EnumerateArray())
                .First(block => block.GetProperty("type").GetString() == "toolCall");
            Equal("\"2\"", session.GetProperty("arguments").GetProperty("offset").GetRawText(), "persisted toolCall arguments");
        }),
        ("validation.read-without-path-returns-the-upstream-validation-error-result", async () =>
        {
            using var sandbox = new Sandbox("validation-missing");
            sandbox.Respond = (_, index) => index == 0 ? AnthropicToolCall("read", new { limit = "ten" }) : AnthropicText("done");
            var (code, _, stderr) = await sandbox.Run("-p", "--provider", "anthropic", "--model", "claude-haiku-4-5", "read it");
            Equal(0, code, "exit; " + stderr);
            var (text, isError) = ToolResultBlock(sandbox.Requests[1]);
            Equal(true, isError, "validation failure is an error result");
            // Pi v1.5.0: pi-schema's messages.
            Equal("Validation failed for tool \"read\":\n  - path: missing\n  - limit: expected number, got string\n\nReceived arguments:\n{\n  \"limit\": \"ten\"\n}",
                text, "upstream validation message");
        }),
        ("validation.mcp-tool-plain-json-schema-coerces-and-rejects-before-calling-the-server", async () =>
        {
            using var sandbox = new Sandbox("validation-mcp");
            sandbox.Write(Path.Combine(sandbox.Cwd, ".pi", "mcp.json"), """{"mcpServers":{"proj":{"command":"proj-server","exposure":"direct"}}}""");
            var channel = new EchoMcpChannel();
            sandbox.Respond = (_, index) => index switch
            {
                0 => AnthropicToolCall("mcp__proj__count", new { n = "5", flag = "true", extra = (string?)null }, "toolu_c1"),
                1 => AnthropicToolCall("mcp__proj__count", new { n = "five" }, "toolu_c2"),
                _ => AnthropicText("done")
            };
            using var stdout = new StringWriter(); using var stderr = new StringWriter();
            var host = sandbox.Host(stdout, stderr, null) with
            {
                CreateMcpHost = agentDir => new McpSessionHost(agentDir, sandbox.Home, () => [])
                { CreateChannel = entry => (actual, token) => ValueTask.FromResult<IMcpAdmittedRequestChannel>(channel) }
            };
            var code = await PiCommand.RunAsync(["-p", "--provider", "anthropic", "--model", "claude-haiku-4-5", "count"], host, CancellationToken.None);
            Equal(0, code, "exit; " + stderr);
            // pi-schema coercion: "5" -> 5 and "true" -> true; the unknown null property is kept (only declared optional nulls are dropped).
            Equal("{\"n\":5,\"flag\":true,\"extra\":null}", channel.Calls.Single(), "the server received the coerced arguments");
            var (text, isError) = ToolResultBlock(sandbox.Requests[1]);
            Equal(false, isError, "coerced call succeeded: " + text);
            (text, isError) = ToolResultBlock(sandbox.Requests[2]);
            Equal(true, isError, "invalid MCP arguments are an error result");
            Equal("Validation failed for tool \"mcp__proj__count\":\n  - n: expected integer, got string\n\nReceived arguments:\n{\n  \"n\": \"five\"\n}", text, "upstream validation message");
        }),
        // rpc-mode.ts "bash" -> executeBash: no command length limit of its own (the native cap was 12,000 characters); the operating
        // system's spawn limit fails as Node's spawn error, which the response carries.
        ("validation.rpc-user-bash-runs-long-commands", async () =>
        {
            using var sandbox = new Sandbox("validation-rpc-bash");
            sandbox.Vars["PI_OFFLINE"] = "1";
            var commands = new[] { "echo " + new string('y', 20_000), "echo " + new string('z', 40_000) };
            var lines = string.Concat(commands.Select((command, index) =>
                System.Text.Json.JsonSerializer.Serialize(new { id = "b" + index, type = "bash", command }) + "\n"));
            var gate = new GatedInput(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(lines)));
            using var output = new SignalingStream("\"id\":\"b1\"", gate.Release);
            using var stdout = new StringWriter(); using var stderr = new StringWriter();
            var host = sandbox.Host(stdout, stderr, null, rpcInput: gate, rpcOutput: output) with { StdoutIsTty = false };
            Equal(0, await PiCommand.RunAsync(["--mode", "rpc", "--provider", "anthropic", "--model", "claude-haiku-4-5"], host, CancellationToken.None), "exit; " + stderr);
            var responses = System.Text.Encoding.UTF8.GetString(output.ToArray()).Split('\n')
                .Where(line => line.Contains("\"command\":\"bash\"", StringComparison.Ordinal)).Select(line => JsonDocument.Parse(line).RootElement).ToArray();
            var first = responses.Single(response => response.GetProperty("id").GetString() == "b0");
            Check(first.GetProperty("success").GetBoolean() && first.GetProperty("data").GetProperty("output").GetString()!.StartsWith("yyyy", StringComparison.Ordinal),
                "20k user command runs: " + first.GetRawText()[..Math.Min(300, first.GetRawText().Length)]);
            var second = responses.Single(response => response.GetProperty("id").GetString() == "b1");
            // With v1.8.0 PI_BASH_COMMAND transport, 40k commands fit within the Unicode Windows environment block without hitting the 32 KiB argv cap.
            Check(second.GetProperty("success").GetBoolean(),
                "40k user command: " + second.GetRawText()[..Math.Min(300, second.GetRawText().Length)]);
        }),
        // rpc-mode.ts "bash" -> executeBash -> spawn: a NUL byte fails as Node's argument error (captured from Pi 1.1.0 on Windows,
        // where the shell's arguments are ["-c", command]).
        ("validation.rpc-user-bash-nul-is-the-spawn-argument-error", async () =>
        {
            using var sandbox = new Sandbox("validation-rpc-nul");
            sandbox.Vars["PI_OFFLINE"] = "1";
            // Node's spawn validation runs before anything is spawned on every platform; on Linux and macOS posix_spawn's C strings
            // would otherwise cut the command at the NUL and run `touch nul-marker`.
            var line = System.Text.Json.JsonSerializer.Serialize(new { id = "n0", type = "bash", command = "touch nul-marker\0b" }) + "\n";
            var gate = new GatedInput(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(line)));
            using var output = new SignalingStream("\"command\":\"bash\"", gate.Release);
            using var stdout = new StringWriter(); using var stderr = new StringWriter();
            var host = sandbox.Host(stdout, stderr, null, rpcInput: gate, rpcOutput: output) with { StdoutIsTty = false };
            Equal(0, await PiCommand.RunAsync(["--mode", "rpc", "--provider", "anthropic", "--model", "claude-haiku-4-5"], host, CancellationToken.None), "exit; " + stderr);
            var response = JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(output.ToArray()).Split('\n')
                .First(text => text.Contains("\"command\":\"bash\"", StringComparison.Ordinal))).RootElement;
            Equal(false, response.GetProperty("success").GetBoolean(), "NUL command fails: " + response.GetRawText());
            var expectedRpcNul = OperatingSystem.IsWindows()
                ? "The property 'options.env['PI_BASH_COMMAND']' must be a string without null bytes. Received 'touch nul-marker\\x00b'"
                : "The argument 'args[1]' must be a string without null bytes. Received 'touch nul-marker\\x00b'";
            Equal(expectedRpcNul, response.GetProperty("error").GetString(), "spawn error");
            Check(!File.Exists(Path.Combine(sandbox.Cwd, "nul-marker")), "the command ran cut at the NUL (posix_spawn truncation)");
            // The model's bash tool refuses the same way (bash.ts spawn), and nothing runs.
            using var model = new Sandbox("validation-model-nul");
            model.Respond = (_, index) => index == 0 ? AnthropicToolCall("bash", new { command = "touch model-marker\0b" }, "toolu_nul") : AnthropicText("done");
            var (code, _, modelError) = await model.Run("-p", "--tools", "bash", "--provider", "anthropic", "--model", "claude-haiku-4-5", "run it");
            Equal(0, code, "model run; " + modelError);
            var messages = model.Requests[1].Json.GetProperty("messages");
            var result = messages[messages.GetArrayLength() - 1].GetProperty("content")[0];
            Check(result.GetProperty("is_error").GetBoolean(), "the model's NUL command is an error result");
            var expectedModelNul = OperatingSystem.IsWindows()
                ? "The property 'options.env['PI_BASH_COMMAND']' must be a string without null bytes. Received 'touch model-marker\\x00b'"
                : "The argument 'args[1]' must be a string without null bytes. Received 'touch model-marker\\x00b'";
            Equal(expectedModelNul,
                result.GetProperty("content").GetString(), "model bash spawn error");
            Check(!File.Exists(Path.Combine(model.Cwd, "model-marker")), "the model's command ran cut at the NUL");
            // child_process.spawn's normalizeSpawnArguments order and texts (Node 22): file, args[N], options.cwd, options.env.
            Equal("The argument 'file' must be a string without null bytes. Received 'sh\\x00x'",
                PiSharp.Tools.NodeArgumentErrors.SpawnNullBytes("sh\0x", ["-c", "echo a\0b"], "/tmp\0x", null), "file first");
            Equal("The argument 'args[1]' must be a string without null bytes. Received 'echo a\\x00b'",
                PiSharp.Tools.NodeArgumentErrors.SpawnNullBytes("sh", ["-c", "echo a\0b"], "/tmp\0x", new Dictionary<string, string> { ["A"] = "x\0y" }), "args before cwd and env");
            Equal("The property 'options.cwd' must be a string, Uint8Array, or URL without null bytes. Received '/tmp\\x00x'",
                PiSharp.Tools.NodeArgumentErrors.SpawnNullBytes("sh", ["-c", "echo"], "/tmp\0x", new Dictionary<string, string> { ["A"] = "x\0y" }), "cwd before env");
            Equal("The property 'options.env['A']' must be a string without null bytes. Received 'x\\x00y'",
                PiSharp.Tools.NodeArgumentErrors.SpawnNullBytes("sh", ["-c", "echo"], "/tmp", new Dictionary<string, string> { ["A"] = "x\0y" }), "env value");
            Equal("The property 'options.env['K\0']' must be a string without null bytes. Received 'K\\x00'",
                PiSharp.Tools.NodeArgumentErrors.SpawnNullBytes("sh", ["-c", "echo"], "/tmp", new Dictionary<string, string> { ["K\0"] = "v" }), "env key");
        }),
        // rpc-mode.ts "bash" -> executeBash -> createLocalBashOperations exec: getShellConfig runs inside exec (its error is the response),
        // and a shell spawn cannot start answers with Node's spawn error (Node 22: an empty .exe is "spawn EFTYPE" on Windows; a
        // directory is "spawn <dir> ENOENT" on Windows and EACCES on Linux and macOS). Nothing is recorded in the session.
        ("validation.rpc-user-bash-start-failures-are-node-spawn-errors", async () =>
        {
            async Task<JsonElement> Bash(string shellPath, string name)
            {
                using var sandbox = new Sandbox("validation-rpc-shell-" + name);
                sandbox.Vars["PI_OFFLINE"] = "1";
                sandbox.Write(Path.Combine(sandbox.AgentDir, "settings.json"), System.Text.Json.JsonSerializer.Serialize(new { shellPath }));
                var line = System.Text.Json.JsonSerializer.Serialize(new { id = "s0", type = "bash", command = "echo hi" }) + "\n" +
                    System.Text.Json.JsonSerializer.Serialize(new { id = "s1", type = "get_messages" }) + "\n";
                var gate = new GatedInput(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(line)));
                using var output = new SignalingStream("\"command\":\"get_messages\"", gate.Release);
                using var stdout = new StringWriter(); using var stderr = new StringWriter();
                var host = sandbox.Host(stdout, stderr, null, rpcInput: gate, rpcOutput: output) with { StdoutIsTty = false };
                Equal(0, await PiCommand.RunAsync(["--mode", "rpc", "--provider", "anthropic", "--model", "claude-haiku-4-5"], host, CancellationToken.None), "exit; " + stderr);
                var lines = System.Text.Encoding.UTF8.GetString(output.ToArray()).Split('\n');
                var messages = JsonDocument.Parse(lines.First(text => text.Contains("\"command\":\"get_messages\"", StringComparison.Ordinal))).RootElement;
                Equal(0, messages.GetProperty("data").GetProperty("messages").GetArrayLength(), name + ": nothing recorded");
                return JsonDocument.Parse(lines.First(text => text.Contains("\"command\":\"bash\"", StringComparison.Ordinal))).RootElement;
            }
            var root = Directory.CreateTempSubdirectory("pisharp-shells-").FullName;
            try
            {
                var missing = Path.Combine(root, "no-shell");
                var missingResponse = await Bash(missing, "missing");
                Equal(false, missingResponse.GetProperty("success").GetBoolean(), "missing shell fails");
                Equal("Custom shell path not found: " + missing, missingResponse.GetProperty("error").GetString(), "getShellConfig error");
                var directory = Directory.CreateDirectory(Path.Combine(root, "shell-dir")).FullName;
                Equal($"spawn {directory} {(OperatingSystem.IsWindows() ? "ENOENT" : "EACCES")}",
                    (await Bash(directory, "directory")).GetProperty("error").GetString(), "directory shell");
                var empty = Path.Combine(root, OperatingSystem.IsWindows() ? "empty.exe" : "empty");
                await File.WriteAllBytesAsync(empty, []);
                Equal(OperatingSystem.IsWindows() ? "spawn EFTYPE" : $"spawn {empty} EACCES", (await Bash(empty, "empty")).GetProperty("error").GetString(),
                    "empty shell");
                // A text file as the shell (Node 22 on Windows: CreateProcess ERROR_BAD_EXE_FORMAT, thrown as "spawn EFTYPE"; Linux and
                // macOS: not executable, EACCES).
                var text = Path.Combine(root, "shell.txt");
                await File.WriteAllTextAsync(text, "hello\n");
                Equal(OperatingSystem.IsWindows() ? "spawn EFTYPE" : $"spawn {text} EACCES", (await Bash(text, "text")).GetProperty("error").GetString(),
                    "text file shell");
            }
            finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        }),
        // bash.ts createLocalBashOperations: getShellConfig runs inside exec, so with no shell the model's bash tool is still offered (tool
        // list and system prompt) and its command fails with the discovery error; a directory shellPath fails with Node's spawn error.
        ("validation.model-bash-without-a-shell-stays-registered", async () =>
        {
            var root = Directory.CreateTempSubdirectory("pisharp-model-shells-").FullName;
            try
            {
                async Task<(JsonElement First, JsonElement Result)> Run(string shellPath, string name)
                {
                    using var model = new Sandbox("validation-model-shell-" + name);
                    model.Write(Path.Combine(model.AgentDir, "settings.json"), System.Text.Json.JsonSerializer.Serialize(new { shellPath }));
                    model.Respond = (_, index) => index == 0 ? AnthropicToolCall("bash", new { command = "echo hi" }, "toolu_shell") : AnthropicText("done");
                    var (code, _, error) = await model.Run("-p", "--provider", "anthropic", "--model", "claude-haiku-4-5", "run it");
                    Equal(0, code, name + " run; " + error);
                    var messages = model.Requests[1].Json.GetProperty("messages");
                    return (model.Requests[0].Json.Clone(), messages[messages.GetArrayLength() - 1].GetProperty("content")[0].Clone());
                }
                var missing = Path.Combine(root, "no-shell");
                var (first, result) = await Run(missing, "missing");
                Check(first.GetProperty("tools").EnumerateArray().Any(tool => tool.GetProperty("name").GetString() == "bash"), "bash is offered without a shell");
                Check(first.GetProperty("system").GetRawText().Contains("- bash: ", StringComparison.Ordinal), "the system prompt lists bash");
                Check(result.GetProperty("is_error").GetBoolean(), "the command is an error result");
                Equal("Custom shell path not found: " + missing, result.GetProperty("content").GetString(), "getShellConfig error");
                var directory = Directory.CreateDirectory(Path.Combine(root, "shell-dir")).FullName;
                var (_, spawn) = await Run(directory, "directory");
                Equal($"spawn {directory} {(OperatingSystem.IsWindows() ? "ENOENT" : "EACCES")}", spawn.GetProperty("content").GetString(), "directory shell");
            }
            finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        }),
        // bash.ts execute: an empty command runs, resolveTimeoutMs rejects a non-positive timeout and accepts a fractional one, and only
        // the operating system bounds the command length (captured from the installed Pi 1.1.0 bash tool on Windows).
        ("validation.bash-admits-what-the-source-schema-admits", async () =>
        {
            using var sandbox = new Sandbox("validation-bash");
            var long20k = "echo " + new string('x', 20_000);
            var long40k = "echo " + new string('x', 40_000);
            var calls = new (object Input, string? Expected, bool IsError)[]
            {
                (new { command = "" }, "(no output)", false),
                (new { command = "echo hi", timeout = 0 }, "Invalid timeout: must be a finite number of seconds", true),
                (new { command = "echo hi", timeout = -1 }, "Invalid timeout: must be a finite number of seconds", true),
                (new { command = "echo hi", timeout = 0.5 }, "hi\n", false),
                // Runs (the old native cap was 12,000 characters); Git Bash's echo prints its own prefix of the argument, as under Pi.
                (new { command = long20k }, null, false),
                (new { command = long40k }, null, false),
            };
            sandbox.Respond = (_, index) => index < calls.Length ? AnthropicToolCall("bash", calls[index].Input, "toolu_b" + index) : AnthropicText("done");
            var (code, _, stderr) = await sandbox.Run("-p", "--provider", "anthropic", "--model", "claude-haiku-4-5", "run");
            Equal(0, code, "exit; " + stderr);
            for (var index = 0; index < calls.Length; index++)
            {
                var (text, isError) = ToolResultBlock(sandbox.Requests[index + 1]);
                Equal(calls[index].IsError, isError, "bash call " + index + " isError: " + text[..Math.Min(200, text.Length)]);
                if (calls[index].Expected is { } expected) Equal(expected, text, "bash call " + index);
                else Check(text.Length > 1000 && text.TrimEnd('\n').All(character => character == 'x'), "a long command runs: " + text[..Math.Min(80, text.Length)]);
            }
        }),
    ];
}
