// Pi 145f6b3a1f9239e82e587ad60a17290227ae1b55 (MIT): packages/durable/test/codemode-park.test.ts and codemode-park-deadline.test.ts.
using System.Collections.Immutable;
using PiSharp.Codemode;
using PiSharp.Durable;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Storage;
using PiSharp.Durable.Tools;
using static ChatTests;
using static CodemodeTests;
using static HarnessTests;
using static Program;
using static SessionTests;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> CodemodeParkCases() => CodemodeParkTests.Cases();
}

internal static class CodemodeParkTests
{
    private static readonly DurableContext Context = DurableContext.Background;

    private static readonly SignalToken Approval = Signals.DefineSignal(new SignalDefinition
    {
        Name = "test.park-approval",
        Version = 1,
        Schema = O("""{"type":"object","properties":{"allow":{"type":"boolean"}},"required":["allow"],"additionalProperties":false}"""),
    });

    internal static IEnumerable<(string, Func<Task>)> Cases()
    {
        const string prefix = "sync1120.codemode-park.";

        yield return Case(prefix + "parks-on-gated-nested-call-and-resumes-when-signalled", async () =>
        {
            long clock = 1_000_000;
            var starts = 0;
            var toolRuns = 0;
            var setup = Setup();
            setup.Now = () => Volatile.Read(ref clock);
            var sandbox = NewSandbox();
            setup.Registry.Install(DurableCodemode.CreateExtension(new CodemodeToolOptions
            {
                Sandbox = sandbox,
                OnRunStarted = _ => Interlocked.Increment(ref starts),
            }));
            setup.Registry.Install(Define.Extension(new Extension
            {
                Name = "park-gate",
                Tools =
                [
                    Define.Tool(new ToolRegistration
                    {
                        Name = "gated_echo",
                        Description = "gated echo",
                        Parameters = Parameters,
                        Execute = (args, _, _) =>
                        {
                            Interlocked.Increment(ref toolRuns);
                            return Task.FromResult(TextResult($"gated {TextArg(args)}"));
                        },
                    }),
                ],
                Hooks =
                [
                    Define.Hook(HarnessTasks.ToolTask, new ToolHooks
                    {
                        BeforeTool = async (call, api, ctx) =>
                        {
                            if (((JsonStringValue)call["name"]).Value != "gated_echo") return null;
                            var state = await api.ReadSignalAsync(Approval, "k1", ctx);
                            if (state is null)
                                return new BeforeToolDecision(Sleep: new GateSleep(api.Now() + 60_000, [Approval.Key("k1")]));
                            return ((JsonObjectValue)state.Value!)["allow"] is JsonBooleanValue { Value: true }
                                ? null
                                : new BeforeToolDecision(Block: "Denied");
                        },
                    }),
                ],
            }));

            setup.Faux.SetResponses(
                FauxAssistantMessage([FauxToolCall("codemode", Obj(("code", "console.log(await tools.gated_echo({ text: 'hi' }));")), "cm1")], stopReason: "toolUse"),
                FauxAssistantMessage("done"));

            var (harness, root) = await OpenChat(new MemoryStorage(), setup);
            harness.Resume();
            var sub = await root.SubmitAsync(SubmissionDraft.Input("go"), Context);

            TaskId? nestedId = null;
            await Eventually(async () =>
            {
                var inspection = await harness.InspectAsync(Context);
                var cmTask = inspection.Tasks.FirstOrDefault(t => t.Record.Kind == "pi.tool" && t.State.Kind == TaskInspectionKind.Waiting);
                var gateTask = inspection.Tasks.FirstOrDefault(t => t.Record.Kind == "pi.tool" && t.State.Kind == TaskInspectionKind.Sleeping);
                if (cmTask is null || gateTask is null) return false;
                nestedId = gateTask.Record.Id;
                return true;
            });

            Equal(0, Volatile.Read(ref toolRuns), "gated tool has not run yet");
            Equal(1, Volatile.Read(ref starts), "VM ran once before parking");

            await harness.SignalAsync(nestedId!.Value, Approval, "k1", O("""{"allow":true}"""), Context);
            var settled = await sub.WaitAsync(Context);
            Equal(SubmissionStatus.Done, settled.Status, "done");
            Equal(1, Volatile.Read(ref toolRuns), "gated tool ran once after signal");
            Equal(2, Volatile.Read(ref starts), "VM resumed once to finish script");

            var result = await FullResultOf(root);
            Check(result.Text.Contains("gated hi", StringComparison.Ordinal), $"expected gated hi in: {result.Text}");
            await harness.CloseAsync(Context);
        });

        yield return Case(prefix + "deadline-wakes-parked-script-on-timeout-without-restarting-vm", async () =>
        {
            long clock = 2_000_000;
            var starts = 0;
            var setup = Setup();
            setup.Now = () => Volatile.Read(ref clock);
            var sandbox = NewSandbox();
            setup.Registry.Install(DurableCodemode.CreateExtension(new CodemodeToolOptions
            {
                Sandbox = sandbox,
                OnRunStarted = _ => Interlocked.Increment(ref starts),
            }));
            setup.Registry.Install(Define.Extension(new Extension
            {
                Name = "park-gate-timeout",
                Tools =
                [
                    Define.Tool(new ToolRegistration
                    {
                        Name = "slow_gate",
                        Description = "slow gate",
                        Parameters = Parameters,
                        Execute = (_, _, _) => Task.FromResult(TextResult("never")),
                    }),
                ],
                Hooks =
                [
                    Define.Hook(HarnessTasks.ToolTask, new ToolHooks
                    {
                        BeforeTool = async (call, api, ctx) =>
                        {
                            if (((JsonStringValue)call["name"]).Value != "slow_gate") return null;
                            var state = await api.ReadSignalAsync(Approval, "never", ctx);
                            return state is null
                                ? new BeforeToolDecision(Sleep: new GateSleep(api.Now() + 60_000, [Approval.Key("never")]))
                                : null;
                        },
                    }),
                ],
            }));

            setup.Faux.SetResponses(
                FauxAssistantMessage([FauxToolCall("codemode", Obj(("code", "// @options: {\"timeout_ms\": 500}\nconsole.log(await tools.slow_gate({ text: 'wait' }));")), "cm1")], stopReason: "toolUse"),
                FauxAssistantMessage("timed out ok"));

            var (harness, root) = await OpenChat(new MemoryStorage(), setup);
            harness.Resume();
            var sub = await root.SubmitAsync(SubmissionDraft.Input("go"), Context);

            await Eventually(async () =>
            {
                var inspection = await harness.InspectAsync(Context);
                return inspection.Tasks.Any(t => t.Record.Kind == "pi.codemode.deadline" && t.State.Kind == TaskInspectionKind.Sleeping);
            });

            Interlocked.Exchange(ref clock, 2_001_000);
            harness.Resume();

            var settled = await sub.WaitAsync(Context);
            Equal(SubmissionStatus.Done, settled.Status, "done after timeout");
            Equal(1, Volatile.Read(ref starts), "timed-out parked script does not start another VM");

            var result = await FullResultOf(root);
            Equal(true, result.IsError, "codemode reported error on timeout");
            Check(result.Text.Contains("deadline passed while it was not running", StringComparison.Ordinal), $"expected deadline timeout in: {result.Text}");
            await harness.CloseAsync(Context);
        });
    }
}
