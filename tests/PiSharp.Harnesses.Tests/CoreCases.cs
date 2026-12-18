// Decision 0022: core tests for BinaryDiscovery, StdioJsonRpcClient, and FauxHarnessAdapter.
using System.Text.Json.Nodes;
using PiSharp.Harnesses;
using PiSharp.Harnesses.Faux;

internal static partial class Program
{
    private static async Task<int> RunMockServerAsync(string kind, string[] extraArgs) => kind switch
    {
        "echo-rpc" => await RunEchoRpcServerAsync().ConfigureAwait(false),
        "acp-v2" => await RunMockAcpServerAsync(v2: true).ConfigureAwait(false),
        "acp-v1" => await RunMockAcpServerAsync(v2: false).ConfigureAwait(false),
        "codex" => await RunMockCodexServerAsync().ConfigureAwait(false),
        "claude" => await RunMockClaudeServerAsync(extraArgs).ConfigureAwait(false),
        _ => 2,
    };

    private static async Task<int> RunEchoRpcServerAsync()
    {
        string? line;
        while ((line = await Console.In.ReadLineAsync().ConfigureAwait(false)) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var msg = JsonNode.Parse(line) as JsonObject;
            if (msg is null) continue;
            var method = msg["method"]?.GetValue<string>();
            var id = msg["id"];
            if (method == "ping" && id is not null)
            {
                await Console.Out.WriteLineAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id.DeepClone(),
                    ["result"] = new JsonObject { ["pong"] = true, ["echo"] = msg["params"]?["value"]?.DeepClone() },
                }.ToJsonString()).ConfigureAwait(false);
                await Console.Out.FlushAsync().ConfigureAwait(false);
            }
            else if (method == "trigger-callback" && id is not null)
            {
                // Server initiates a request back to the client before completing the original request!
                await Console.Out.WriteLineAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 99,
                    ["method"] = "client/ask",
                    ["params"] = new JsonObject { ["question"] = "allow?" },
                }.ToJsonString()).ConfigureAwait(false);
                await Console.Out.FlushAsync().ConfigureAwait(false);

                var answerLine = await Console.In.ReadLineAsync().ConfigureAwait(false);
                var answer = answerLine is null ? null : JsonNode.Parse(answerLine) as JsonObject;
                await Console.Out.WriteLineAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id.DeepClone(),
                    ["result"] = new JsonObject { ["callbackAnswer"] = answer?["result"]?["ok"]?.DeepClone() },
                }.ToJsonString()).ConfigureAwait(false);
                await Console.Out.FlushAsync().ConfigureAwait(false);
            }
        }
        return 0;
    }

    // Placeholders until H2/H4/H5 mock servers are added in their dedicated files.
    private static partial Task<int> RunMockAcpServerAsync(bool v2);
    private static partial Task<int> RunMockCodexServerAsync();
    private static partial Task<int> RunMockClaudeServerAsync(string[] extraArgs);

    private static IEnumerable<(string, Func<Task>)> CoreCases()
    {
        yield return Case("core.ids", () =>
        {
            Check(HarnessIds.IsKnown(HarnessIds.PiSharp), "pisharp known");
            Check(!HarnessIds.IsExternal(HarnessIds.PiSharp), "pisharp not external");
            Check(HarnessIds.IsExternal(HarnessIds.Antigravity), "antigravity external");
            Check(HarnessIds.IsExternal(HarnessIds.Codex), "codex external");
            Check(HarnessIds.IsExternal(HarnessIds.Claude), "claude external");
            Check(!HarnessIds.IsKnown("unknown"), "unknown rejected");
        });

        // Security review 2026-12-17 (H2): a .cmd shim runs through a fully qualified COMSPEC or System32's cmd.exe, never a bare cmd.exe
        // (found in the current folder first), with cmd's own lookups kept off the working folder; relative PATH entries are skipped.
        yield return Case("core.binary-discovery-never-uses-the-current-folder", () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "pisharp-harness-test-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(tempDir);
            var previous = (ComSpec: Environment.GetEnvironmentVariable("COMSPEC"), Path: Environment.GetEnvironmentVariable("PATH"), Cwd: Environment.CurrentDirectory);
            try
            {
                File.WriteAllText(Path.Combine(tempDir, OperatingSystem.IsWindows() ? "pi-h2-harness.exe" : "pi-h2-harness"), "planted");
                Environment.CurrentDirectory = tempDir;
                Environment.SetEnvironmentVariable("PATH", "." + Path.PathSeparator + previous.Path);
                Equal(null, BinaryDiscovery.Resolve(null, "pi-h2-harness"), "a relative PATH entry is not the current folder");
                if (!OperatingSystem.IsWindows()) return;
                var system = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
                Environment.SetEnvironmentVariable("COMSPEC", "cmd.exe");
                var shim = BinaryDiscovery.CreateStartInfo(Path.Combine(tempDir, "tool.cmd"), ["x"]);
                Equal(system, shim.FileName, "a bare COMSPEC is not trusted");
                Equal("1", shim.Environment["NoDefaultCurrentDirectoryInExePath"], "cmd.exe looks programs up on PATH only");
                Environment.SetEnvironmentVariable("COMSPEC", null);
                Equal(system, BinaryDiscovery.CreateStartInfo(Path.Combine(tempDir, "tool.cmd"), []).FileName, "no COMSPEC");
                Environment.SetEnvironmentVariable("COMSPEC", system);
                Equal(system, BinaryDiscovery.CreateStartInfo(Path.Combine(tempDir, "tool.bat"), []).FileName, "a fully qualified COMSPEC is used");
            }
            finally
            {
                Environment.CurrentDirectory = previous.Cwd;
                Environment.SetEnvironmentVariable("COMSPEC", previous.ComSpec);
                Environment.SetEnvironmentVariable("PATH", previous.Path);
                Directory.Delete(tempDir, recursive: true);
            }
        });

        yield return Case("core.binary-discovery-override", () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "pisharp-harness-test-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(tempDir);
            try
            {
                var fake = Path.Combine(tempDir, OperatingSystem.IsWindows() ? "tool.cmd" : "tool");
                File.WriteAllText(fake, "@echo 1.2.3\n");
                Equal(Path.GetFullPath(fake), BinaryDiscovery.Resolve(fake, "nonexistent"), "exact override");
                if (OperatingSystem.IsWindows())
                    Equal(Path.GetFullPath(fake), BinaryDiscovery.Resolve(Path.Combine(tempDir, "tool"), "nonexistent"), "extensionless override");
                Equal(null, BinaryDiscovery.Resolve(Path.Combine(tempDir, "missing"), "nonexistent"), "missing override");
            }
            finally
            {
                Directory.Delete(tempDir, recursive: true);
            }
        });

        yield return Case("core.stdio-jsonrpc-roundtrip-and-callback", async () =>
        {
            var (exe, prefix) = SelfMock("echo-rpc");
            var psi = BinaryDiscovery.CreateStartInfo(exe, prefix);
            await using var rpc = StdioJsonRpcClient.Start(
                psi,
                onRequest: (method, parameters, _) =>
                {
                    Equal("client/ask", method, "callback method");
                    Equal("allow?", parameters?["question"]?.GetValue<string>(), "callback param");
                    return Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
                });

            var pong = await rpc.RequestAsync("ping", new JsonObject { ["value"] = "hello" }).ConfigureAwait(false);
            Equal(true, pong?["pong"]?.GetValue<bool>(), "pong");
            Equal("hello", pong?["echo"]?.GetValue<string>(), "echo");

            var cb = await rpc.RequestAsync("trigger-callback").ConfigureAwait(false);
            Equal(true, cb?["callbackAnswer"]?.GetValue<bool>(), "callback answer echoed");
        });

        yield return Case("core.faux-harness-stream-and-approval", async () =>
        {
            var adapter = new FauxHarnessAdapter(HarnessIds.Antigravity, "Antigravity", "ACP");
            var probe = await adapter.ProbeAsync(null, CancellationToken.None).ConfigureAwait(false);
            Check(probe.Available, "faux available");
            Check(probe.Models.Count >= 2, "faux models");

            var asked = false;
            await using var session = await adapter.StartSessionAsync(new HarnessSessionOptions
            {
                WorkingDirectory = Path.GetTempPath(),
                OnPermissionRequest = (req, _) =>
                {
                    asked = true;
                    Equal("execute", req.Tool, "tool name (ACP's shell kind)");
                    return Task.FromResult(new HarnessPermissionResponse(HarnessPermissionChoice.AllowOnce));
                },
            }, CancellationToken.None).ConfigureAwait(false);

            await session.SendPromptAsync("Please run [[tool]]", CancellationToken.None).ConfigureAwait(false);
            var text = "";
            var completed = false;
            while (await session.Events.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                while (session.Events.TryRead(out var ev))
                {
                    if (ev is HarnessTextDeltaEvent delta) text += delta.Delta;
                    if (ev is HarnessTurnCompletedEvent done)
                    {
                        Equal("end_turn", done.StopReason, "stop reason");
                        completed = true;
                    }
                }
                if (completed) break;
            }
            Check(asked, "permission callback invoked");
            Check(text.Contains("hello-from-faux", StringComparison.Ordinal), "tool output reflected in reply");
        });

        // Security review 2026-12-17 (L1): a missing permission callback means deny; the faux harness names its shell tool as the real
        // harness does (Claude Code's Bash, ACP's execute) and can ask for any command.
        yield return Case("core.faux-harness-denies-without-a-callback-and-names-shell-tools", async () =>
        {
            var claude = new FauxHarnessAdapter(HarnessIds.Claude, "Claude Code", "stream-json");
            Equal("Bash", claude.ShellToolName, "Claude Code's shell tool");
            Equal("execute", new FauxHarnessAdapter(HarnessIds.Antigravity, "Antigravity", "ACP").ShellToolName, "ACP's shell kind");
            Equal("bash", new FauxHarnessAdapter(HarnessIds.Codex, "Codex", "JSON-RPC").ShellToolName, "Codex's shell tool");

            await using (var unattended = await claude.StartSessionAsync(new HarnessSessionOptions { WorkingDirectory = Path.GetTempPath() }, CancellationToken.None))
                Check((await FauxReplyAsync(unattended, "Please run [[tool]]")).Contains("Tool call denied", StringComparison.Ordinal), "no callback means deny");

            string? command = null;
            await using var session = await claude.StartSessionAsync(new HarnessSessionOptions
            {
                WorkingDirectory = Path.GetTempPath(),
                OnPermissionRequest = (req, _) =>
                {
                    command = req.Arguments["command"]?.GetValue<string>();
                    return Task.FromResult(new HarnessPermissionResponse(HarnessPermissionChoice.Deny, "no"));
                },
            }, CancellationToken.None);
            await FauxReplyAsync(session, "Please run [[tool:rm -rf build]]");
            Equal("rm -rf build", command, "the asked command");
        });
    }

    private static async Task<string> FauxReplyAsync(IHarnessSession session, string prompt)
    {
        await session.SendPromptAsync(prompt, CancellationToken.None).ConfigureAwait(false);
        var text = "";
        while (await session.Events.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            while (session.Events.TryRead(out var ev))
            {
                if (ev is HarnessTextDeltaEvent delta) text += delta.Delta;
                if (ev is HarnessTurnCompletedEvent) return text;
            }
        return text;
    }
}
