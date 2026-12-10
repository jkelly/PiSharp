// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): v1.9.0 Durable sync tests:
// - LiveDoc v4 migration setting retry.from = retry.at on generation and compaction entries
// - Submissions allowing caller input entry kinds starting with "pi."
// - PrepareHookTasks allowing custom "pi.*" tasks while built-in tasks are identified by definition reference
// - PiAiRetry treating Google AI Ultra monthly allowance / unavailable plan messages as permanent
// - PiAiTranscript.GetToolStateChanges minimal diff preserving slot order
using PiSharp.Durable;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Internal.PiAi;
using PiSharp.Durable.Storage;
using static ChatTests;
using static HarnessTests;
using static Program;
using static SessionTests;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> Sync190DurableCases() => Sync190DurableTests.Cases();
}

internal static class Sync190DurableTests
{
    private static readonly DurableContext Context = DurableContext.Background;

    internal static IEnumerable<(string, Func<Task>)> Cases()
    {
        const string prefix = "sync190.durable.";

        yield return Case(prefix + "live-doc-v4-migrates-retry-from-equals-at", async () =>
        {
            var storage = new MemoryStorage();
            var oldSession = Session.Create(storage);
            var liveV3 = Documents.DefineConversationDoc("pi.live", 3, DocumentFork.Initial, () => JsonObjectValue.Empty, checkpointWhen: (_, _, _) => false);
            var convId = await oldSession.CommitAsync(async tx => (await tx.CreateConversationAsync(ConversationOwnership.Ownerless)).Id, Context);
            await oldSession.CommitAsync(async tx =>
            {
                var live = await tx.DocAsync(liveV3, convId);
                live.Set("run", J("""{"taskId":1,"inputs":[1],"turns":0}"""));
                live.Set("generation", J("""{"attempt":2,"retry":{"at":5000,"error":"busy"}}"""));
                live.Set("compactions", J("""[{"taskId":2,"trigger":"threshold","blocking":true,"attempt":1,"retry":{"at":6000,"error":"timeout"}}]"""));
            }, Context);

            var currentSession = Session.Create(storage);
            var migrated = (await currentSession.SnapshotAsync(Live.LiveDoc, convId, Context))!;
            SameJson("""{"from":5000,"at":5000,"error":"busy"}""", ((JsonObjectValue)migrated["generation"])["retry"], "generation retry gets from = at");
            var compactions = (JsonArrayValue)migrated["compactions"];
            SameJson("""{"from":6000,"at":6000,"error":"timeout"}""", ((JsonObjectValue)compactions[0])["retry"], "compaction retry gets from = at");
        });

        yield return Case(prefix + "submissions-accept-pi-prefix-input-kinds", async () =>
        {
            var setup = Setup();
            setup.Now = () => 10;
            setup.Faux.SetResponses(FauxAssistantMessage([FauxText("ok")]));
            var (harness, root) = await OpenChat(new MemoryStorage(), setup);

            await ThrowsAsync<ArgumentException>(() => root.SubmitAsync(SubmissionDraft.Input("x", entry: new("", JsonValue.Null)), Context),
                "empty kind still rejected");

            var sub = await root.SubmitAsync(SubmissionDraft.Input("hi", entry: new("pi.custom-input", Obj(("tag", "v190")))), Context);
            await sub.WaitAsync(Context);
            var entries = await ChatTests.AllEntries(root);
            Check(entries.Any(e => e.Kind == "pi.custom-input"), "pi.* caller input kind accepted");
            await harness.CloseAsync(Context);
        });

        yield return Case(prefix + "prepare-hook-tasks-allows-custom-pi-named-task", async () =>
        {
            var ran = 0;
            var customPiTask = Tasks.DefineTask(new TaskDefinition
            {
                Name = "pi.custom-after-run",
                Version = 1,
                Initial = _ => Obj(("phase", "run")),
                Phases = new Dictionary<string, TaskPhaseHandler>
                {
                    ["run"] = async (_, rt, ctx) =>
                    {
                        Interlocked.Increment(ref ran);
                        await rt.CommitAsync((_, _) => Completed("done"), ctx);
                    }
                }
            });

            var setup = Setup();
            setup.Faux.SetResponses(FauxAssistantMessage([FauxText("hello")]));
            setup.Registry.Install(Define.Extension(new Extension
            {
                Name = "ext",
                Tasks = [customPiTask],
                Hooks =
                [
                    Define.Hook(HarnessTasks.GenerationTask, new GenerationHooks
                    {
                        AfterRun = (_, _, _) => Task.FromResult<IReadOnlyList<HookTask>?>([Define.HookTask(customPiTask, JsonObjectValue.Empty)])
                    })
                ],
            }));
            var (harness, root) = await OpenChat(new MemoryStorage(), setup);

            var sub = await root.SubmitAsync(SubmissionDraft.Input("go"), Context);
            await sub.WaitAsync(Context);
            await harness.WaitForIdleAsync(Context);
            Equal(1, Volatile.Read(ref ran), "custom task starting with pi. ran");
            Check(!setup.Reports.Snapshot().Any(r => r.Message.Contains("built-in task", StringComparison.Ordinal)),
                "no built-in task error for custom pi.* task");
            await harness.CloseAsync(Context);
        });

        yield return Case(prefix + "retry-rejects-google-ai-ultra-permanent-messages", () =>
        {
            static JsonObjectValue ErrMsg(string msg) => FauxAssistantMessage(Array.Empty<JsonObjectValue>(), stopReason: "error", errorMessage: msg);
            Check(!PiAiRetry.IsRetryableAssistantError(ErrMsg("429 Monthly Google AI Ultra allowance reached")), "monthly allowance is permanent");
            Check(!PiAiRetry.IsRetryableAssistantError(ErrMsg("gemini-4 is not available on the Google AI Ultra plan.")), "unavailable on plan is permanent");
            Check(!PiAiRetry.IsRetryableAssistantError(ErrMsg("You have reached today's allowance")), "daily allowance is permanent");
            Check(PiAiRetry.IsRetryableAssistantError(ErrMsg("503 Service Unavailable")), "503 stays retryable");
        });

        yield return Case(prefix + "tool-state-changes-and-system-entry-order-preserving", () =>
        {
            static JsonObjectValue Decl(string name, string desc) => JsonValue.Object([
                KeyValuePair.Create("name", (JsonValue)name),
                KeyValuePair.Create("description", (JsonValue)desc),
                KeyValuePair.Create("parameters", (JsonValue)JsonObjectValue.Empty)
            ]);
            var a = Decl("a", "first");
            var b = Decl("b", "second");
            var unchanged = PiAiTranscript.GetToolStateChanges([a, b], [b, a]);
            Equal(0, unchanged.Removed.Count, "reordering tools emits 0 removals");
            Equal(0, unchanged.Added.Count, "reordering tools emits 0 additions");
            var b2 = Decl("b", "updated");
            var changed = PiAiTranscript.GetToolStateChanges([a, b], [a, b2]);
            Equal(1, changed.Removed.Count, "changed tool removes old declaration");
            Equal("b", S(changed.Removed[0]["name"]), "removed b");
            Equal(1, changed.Added.Count, "changed tool adds new declaration");
            Equal("b", S(changed.Added[0]["name"]), "added b");
        });
    }
}
