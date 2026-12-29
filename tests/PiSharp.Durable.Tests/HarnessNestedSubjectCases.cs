// Pi 145f6b3a1f9239e82e587ad60a17290227ae1b55 (MIT): packages/durable/test/harness-nested-subject.test.ts plus codemode scriptOnlyHint & MaxOutputTokens.
using PiSharp.Codemode;
using PiSharp.Durable;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Storage;
using PiSharp.Durable.Tools;
using PiSharp.Durable.Tools.Env;
using static ChatTests;
using static CodemodeTests;
using static HarnessTests;
using static Program;
using static SessionTests;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> HarnessNestedSubjectCases() => HarnessNestedSubjectTests.Cases();
}

internal static class HarnessNestedSubjectTests
{
    private static readonly DurableContext Context = DurableContext.Background;

    internal static IEnumerable<(string, Func<Task>)> Cases()
    {
        const string prefix = "sync1120.nested-subject.";

        yield return Case(prefix + "write-and-edit-carry-subject-whole-through-codemode-cut-args", async () =>
        {
            var dir = Temp("nested-subject");
            try
            {
                var setup = Setup();
                setup.Registry.Install(CodingTools.Extension);
                var sandbox = NewSandbox();
                setup.Registry.Install(DurableCodemode.CreateExtension(new CodemodeToolOptions { Sandbox = sandbox }));
                var longContent = new string('x', 400);
                var code = $"await tools.write({{ path: 'notes/long.txt', content: '{longContent}' }});\n" +
                           $"await tools.edit({{ path: 'notes/long.txt', edits: [{{ oldText: '{longContent}', newText: 'updated' }}] }});";
                setup.Faux.SetResponses(
                    FauxAssistantMessage([FauxToolCall("codemode", Obj(("code", code)), "cm1")], stopReason: "toolUse"),
                    FauxAssistantMessage("done"));

                var env = new LocalExecutionEnv(dir);
                var (harness, root) = await OpenChat(new MemoryStorage(), setup, (_, _) => Task.FromResult<PiSharp.Durable.Env.IExecutionEnv?>(env));
                harness.Resume();
                var sub = await (await root.SubmitAsync(SubmissionDraft.Input("go"), Context)).WaitAsync(Context);
                Equal(SubmissionStatus.Done, sub.Status, "done");

                var entries = await AllEntries(root);
                var cmResult = entries.Where(e => e.Kind == "pi.tool-result").Select(e => (JsonObjectValue)e.Model![0]).First();
                var details = (JsonObjectValue)cmResult["details"];
                var calls = (JsonArrayValue)details["calls"];
                Equal(2, calls.Count, "two nested calls");
                foreach (var item in calls.Cast<JsonObjectValue>())
                {
                    Equal("""{"path":"notes/long.txt"}""", item["subject"].ToJson(), "subject preserved");
                }
                await harness.CloseAsync(Context);
            }
            finally { await RemoveTempDirAsync(dir); }
        });

        yield return Case(prefix + "oversized-subject-is-dropped-with-diagnostic-and-report", async () =>
        {
            var setup = Setup();
            AddTool(setup.Registry, Define.Tool(new ToolRegistration
            {
                Name = "big_subject",
                Description = "big subject",
                Parameters = O("""{"type":"object","properties":{"path":{"type":"string"}}}"""),
                Subject = (_, _) => JsonValue.Object([new("path", new string('a', 1100))]),
                Execute = (_, _, _) => Task.FromResult(new ToolExecutionResult { Output = JsonValue.Array(FauxText("ok")) }),
            }));
            AddTool(setup.Registry, Define.Tool(new ToolRegistration
            {
                Name = "caller",
                Description = "caller",
                Parameters = ToolRegistration.EmptyParameters,
                Execute = async (_, api, ctx) =>
                {
                    var res = await api.ExecuteToolAsync("big_subject", JsonObjectValue.Empty, ctx);
                    Check(res.Subject is null, "oversized subject dropped");
                    Check(res.Diagnostics.Any(d => d.Code == "subject_dropped"), "subject_dropped diagnostic added");
                    return new ToolExecutionResult { Output = JsonValue.Array(FauxText("done")) };
                },
            }));
            setup.Faux.SetResponses(
                FauxAssistantMessage([FauxToolCall("caller", JsonObjectValue.Empty, "c1")], stopReason: "toolUse"),
                FauxAssistantMessage("ok"));
            var (harness, root) = await OpenChat(new MemoryStorage(), setup);
            harness.Resume();
            var settled = await (await root.SubmitAsync(SubmissionDraft.Input("go"), Context)).WaitAsync(Context);
            Equal(SubmissionStatus.Done, settled.Status, "done");
            Check(setup.Infos.Count > 0 && setup.Infos[0].Kind == ReportKind.ExtensionError, "reported oversized subject");
            await harness.CloseAsync(Context);
        });

        yield return Case(prefix + "script-only-hint-rewrites-direct-tool-unavailable-diagnostic", async () =>
        {
            var setup = Setup();
            setup.Registry.Install(CodingTools.Extension);
            var sandbox = NewSandbox();
            var codemodeExt = DurableCodemode.CreateExtension(new CodemodeToolOptions { Sandbox = sandbox, MaxOutputTokens = 2048 });
            setup.Registry.Install(codemodeExt);
            setup.Faux.SetResponses(
                FauxAssistantMessage([FauxToolCall("read", Obj(("path", "a.txt")), "r1")], stopReason: "toolUse"),
                FauxAssistantMessage("ok"));
            var (harness, root) = await OpenChat(new MemoryStorage(), setup);
            await root.ConfigureAsync(new() { ModelTools = ModelToolSelection.Only(codemodeExt.Tools!.First(t => t.Name == "codemode")) }, Context);
            harness.Resume();
            var settled = await (await root.SubmitAsync(SubmissionDraft.Input("go"), Context)).WaitAsync(Context);
            Equal(SubmissionStatus.Done, settled.Status, "done");
            var entries = await AllEntries(root);
            var toolMsg = entries.Where(e => e.Kind == "pi.tool-result").Select(e => (JsonObjectValue)e.Model![0]).First();
            var text = ((JsonStringValue)((JsonObjectValue)((JsonArrayValue)toolMsg["content"])[0])["text"]).Value;
            Check(text.Contains("call it from a codemode script, as `await tools.read(args)`", StringComparison.Ordinal), text);
            await harness.CloseAsync(Context);
        });
    }
}
