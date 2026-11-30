using System.Text.Json.Nodes;

// Decision 0020: a stdio MCP server (JSON-RPC, one message per line) for the desktop host's MCP tests. It writes "fixture started pid=<pid>"
// to stderr, sends a notifications/message after notifications/initialized, and offers these tools:
// - echo {text} → "echo: <text>" (readOnlyHint), write_note {text} → "noted: <text>", env {name} → that variable's value or "<unset>",
//   pid → its process id, fail → an isError result, crash → exits at once without answering;
// - grow → adds the tool extra ("extra ran") and sends notifications/tools/list_changed.
// FIXTURE_LOG, when set, names a file that gets one line "call <tool>" per call.
internal static class Program
{
    private static readonly Lock Output = new();
    private static readonly StreamWriter Stdout = new(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { NewLine = "\n" };
    private static bool grown;

    private static int Main()
    {
        Console.Error.WriteLine($"fixture started pid={Environment.ProcessId}");
        Console.Error.Flush();
        var stdin = Console.OpenStandardInput();
        using var reader = new StreamReader(stdin, new System.Text.UTF8Encoding(false));
        while (reader.ReadLine() is { } line)
        {
            if (line.Trim().Length == 0) continue;
            JsonObject message;
            try { message = JsonNode.Parse(line)!.AsObject(); }
            catch (Exception) { continue; }
            var method = (string?)message["method"];
            var id = message["id"]?.DeepClone();
            if (method is null) continue;
            if (id is null)
            {
                if (method == "notifications/initialized")
                    Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/message", ["params"] = new JsonObject { ["level"] = "info", ["data"] = "initialized" } });
                continue;
            }
            switch (method)
            {
                case "initialize":
                    Reply(id, new JsonObject
                    {
                        ["protocolVersion"] = "2025-06-18",
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = true }, ["logging"] = new JsonObject() },
                        ["serverInfo"] = new JsonObject { ["name"] = "desk-fixture", ["version"] = "1.0.0" },
                    });
                    break;
                case "ping":
                    Reply(id, new JsonObject());
                    break;
                case "tools/list":
                    Reply(id, new JsonObject { ["tools"] = Tools() });
                    break;
                case "tools/call":
                    Call(id, message["params"] as JsonObject ?? []);
                    break;
                default:
                    Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found: " + method } });
                    break;
            }
        }
        return 0;
    }

    private static JsonArray Tools()
    {
        static JsonObject Tool(string name, string description, JsonObject? properties = null, JsonObject? annotations = null)
        {
            var tool = new JsonObject
            {
                ["name"] = name,
                ["description"] = description,
                ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = properties ?? new JsonObject() },
            };
            if (annotations is not null) tool["annotations"] = annotations;
            return tool;
        }
        static JsonObject Text(string description) => new() { ["text"] = new JsonObject { ["type"] = "string", ["description"] = description } };
        var tools = new JsonArray
        {
            Tool("echo", "Echoes text.", Text("What to echo."), new JsonObject { ["readOnlyHint"] = true }),
            Tool("write_note", "Writes a note.", Text("The note.")),
            Tool("env", "Reads an environment variable.", new JsonObject { ["name"] = new JsonObject { ["type"] = "string" } }),
            Tool("pid", "The server's process id."),
            Tool("fail", "Always fails."),
            Tool("crash", "Exits the server."),
            Tool("grow", "Adds the tool extra."),
        };
        if (grown) tools.Add(Tool("extra", "Added by grow."));
        return tools;
    }

    private static void Call(JsonNode id, JsonObject parameters)
    {
        var name = (string?)parameters["name"] ?? "";
        var arguments = parameters["arguments"] as JsonObject ?? [];
        if (Environment.GetEnvironmentVariable("FIXTURE_LOG") is { Length: > 0 } log) File.AppendAllText(log, "call " + name + "\n");
        string text;
        var isError = false;
        switch (name)
        {
            case "echo": text = "echo: " + (string?)arguments["text"]; break;
            case "write_note": text = "noted: " + (string?)arguments["text"]; break;
            case "env": text = Environment.GetEnvironmentVariable((string?)arguments["name"] ?? "") ?? "<unset>"; break;
            case "pid": text = "pid=" + Environment.ProcessId; break;
            case "fail": text = "it failed"; isError = true; break;
            case "crash":
                Environment.Exit(3);
                return;
            case "grow":
                grown = true;
                Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/tools/list_changed" });
                text = "grown";
                break;
            case "extra" when grown: text = "extra ran"; break;
            default:
                Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32602, ["message"] = "Unknown tool: " + name } });
                return;
        }
        var result = new JsonObject { ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } } };
        if (isError) result["isError"] = true;
        Reply(id, result);
    }

    private static void Reply(JsonNode id, JsonObject result) => Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });

    private static void Send(JsonObject message)
    {
        lock (Output)
        {
            Stdout.Write(message.ToJsonString() + "\n");
            Stdout.Flush();
        }
    }
}
