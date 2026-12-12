// Pi 85d8aa1104042064da11f68c1f77cbd931dbb769 (MIT): v1.9.1 system prompt <model> section before <cwd>,
// and dynamic model section updates on mid-session model switches and custom system prompts.
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.Cli.Prompts;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> Sync191Cases() =>
    [
        ("sync191.system-prompt-model-before-cwd-and-dynamic-switch", Sync191SystemPromptModel),
        ("sync191.system-prompt-builder-model-formats-and-validation", Sync191SystemPromptBuilderModel),
    ];

    private static Task Sync191SystemPromptBuilderModel()
    {
        var workDir = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "sync191-work"));
        var docs = new OriginalPromptDocumentation("/readme", "/docs", "/examples");
        var sameSnapshot = OriginalSystemPromptBuilder.Capture(new OriginalSystemPromptAdmission
        {
            Model = new("gpt-5", "gpt-5", "openai"),
            Documentation = docs,
        }, workDir, ["read"]);
        var sameSections = OriginalSystemPromptBuilder.Sections(sameSnapshot);
        var modelIdx = sameSections.ToList().FindIndex(s => s.Key == "model");
        var cwdIdx = sameSections.ToList().FindIndex(s => s.Key == "cwd");
        Check(modelIdx >= 0 && cwdIdx == modelIdx + 1, "model section precedes cwd section");
        Equal("<model>\nYou are powered by the model gpt-5 (provider: openai).\n</model>",
            sameSections[modelIdx].Value, "when id == name, omits id field");

        var namedSnapshot = OriginalSystemPromptBuilder.Capture(new OriginalSystemPromptAdmission
        {
            Model = new("claude-haiku-4-5", "Claude Haiku 4.5 (latest)", "anthropic"),
            Documentation = docs,
        }, workDir, ["read"]);
        var namedSections = OriginalSystemPromptBuilder.Sections(namedSnapshot);
        Equal("<model>\nYou are powered by the model Claude Haiku 4.5 (latest) (id: claude-haiku-4-5, provider: anthropic).\n</model>",
            namedSections.Single(s => s.Key == "model").Value, "when id != name, includes id and provider");

        var optionsModel = OriginalSystemPromptBuilder.Options(namedSnapshot).Value.GetProperty("model");
        Equal("claude-haiku-4-5", optionsModel.GetProperty("id").GetString(), "options model.id");
        Equal("Claude Haiku 4.5 (latest)", optionsModel.GetProperty("name").GetString(), "options model.name");
        Equal("anthropic", optionsModel.GetProperty("provider").GetString(), "options model.provider");

        Throws<ArgumentException>(() => OriginalSystemPromptBuilder.Capture(new OriginalSystemPromptAdmission
        {
            Model = new(null!, "Name", "provider"),
            Documentation = docs,
        }, workDir, ["read"]), "null model id");

        Throws<ArgumentException>(() => OriginalSystemPromptBuilder.Capture(new OriginalSystemPromptAdmission
        {
            Model = new("id", "Name", null!),
            Documentation = docs,
        }, workDir, ["read"]), "null model provider");

        return Task.CompletedTask;
    }

    private static async Task Sync191SystemPromptModel()
    {
        static string SystemText(Seen seen)
        {
            var system = seen.Json.GetProperty("system");
            return system.ValueKind == JsonValueKind.String
                ? system.GetString()!
                : string.Join("\n", system.EnumerateArray().Select(part => part.GetProperty("text").GetString()));
        }

        // Default system prompt via RPC starts on haiku, then switches to sonnet and updates <model> before <cwd>.
        using (var sandbox = new Sandbox("sync191-model-rpc"))
        {
            var events = new List<JsonNode>();
            var responses = await RpcSettled(sandbox, ["--mode", "rpc", "--provider", "anthropic", "--model", "claude-haiku-4-5"], events,
                """{"id":"1","type":"prompt","message":"first"}""",
                """{"id":"2","type":"set_model","provider":"anthropic","modelId":"claude-sonnet-4-6"}""",
                """{"id":"3","type":"prompt","message":"second"}""");
            Check(responses.Count == 3 && responses.All(r => r["success"]?.GetValue<bool>() == true),
                "rpc commands succeeded: " + string.Join(" | ", responses.Select(r => r.ToJsonString())));
            Equal(2, sandbox.Requests.Count, "two model requests captured");

            var firstSystem = SystemText(sandbox.Requests[0]);
            var secondSystem = SystemText(sandbox.Requests[1]);
            var haikuIdx = firstSystem.IndexOf("<model>\nYou are powered by the model", StringComparison.Ordinal);
            var firstCwdIdx = firstSystem.IndexOf("<cwd>", StringComparison.Ordinal);
            Check(haikuIdx >= 0 && firstCwdIdx > haikuIdx, "initial <model> appears before <cwd>: " + firstSystem);
            Check(firstSystem.Contains("claude-haiku-4-5, provider: anthropic", StringComparison.Ordinal), "initial model details: " + firstSystem);

            var sonnetIdx = secondSystem.IndexOf("<model>\nYou are powered by the model", StringComparison.Ordinal);
            var secondCwdIdx = secondSystem.IndexOf("<cwd>", StringComparison.Ordinal);
            Check(sonnetIdx >= 0 && secondCwdIdx > sonnetIdx, "switched <model> updates before <cwd>: " + secondSystem);
            Check(secondSystem.Contains("claude-sonnet-4-6, provider: anthropic", StringComparison.Ordinal), "switched model details: " + secondSystem);
            Check(!secondSystem.Contains("claude-haiku-4-5", StringComparison.Ordinal), "previous model removed on switch");
        }

        // Custom system prompt also includes <model> before <cwd> and updates on switch.
        using (var customSandbox = new Sandbox("sync191-custom-prompt-model"))
        {
            var promptFile = customSandbox.Write("custom-prompt.md", "You are a concise helper.");
            var events = new List<JsonNode>();
            var responses = await RpcSettled(customSandbox, ["--mode", "rpc", "--system-prompt", promptFile, "--provider", "anthropic", "--model", "claude-haiku-4-5"], events,
                """{"id":"1","type":"prompt","message":"hi"}""",
                """{"id":"2","type":"set_model","provider":"anthropic","modelId":"claude-sonnet-4-6"}""",
                """{"id":"3","type":"prompt","message":"again"}""");
            Check(responses.Count == 3 && responses.All(r => r["success"]?.GetValue<bool>() == true),
                "custom prompt rpc commands succeeded: " + string.Join(" | ", responses.Select(r => r.ToJsonString())));
            var first = SystemText(customSandbox.Requests[0]);
            var second = SystemText(customSandbox.Requests[1]);
            Check(first.Contains("You are a concise helper.", StringComparison.Ordinal), "custom text preserved");
            Check(first.Contains("<model>\nYou are powered by the model", StringComparison.Ordinal) &&
                first.IndexOf("<model>", StringComparison.Ordinal) < first.IndexOf("<cwd>", StringComparison.Ordinal) &&
                first.Contains("claude-haiku-4-5, provider: anthropic", StringComparison.Ordinal), "custom prompt includes <model> before <cwd>");
            Check(second.Contains("claude-sonnet-4-6, provider: anthropic", StringComparison.Ordinal) &&
                !second.Contains("claude-haiku-4-5", StringComparison.Ordinal), "custom prompt updates <model> on switch");
        }
    }
}
