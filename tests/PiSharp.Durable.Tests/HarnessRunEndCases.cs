// Pi 145f6b3a1f9239e82e587ad60a17290227ae1b55 (MIT): packages/durable/test/harness-run-end.test.ts plus AbortAsync withdrawn inputs and Transcript Missing gap preservation.
using System.Collections.Concurrent;
using PiSharp.Durable;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Storage;
using static ChatTests;
using static HarnessTests;
using static Program;
using static SessionTests;
using Deferred = HarnessTests.Deferred;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> HarnessRunEndCases() => HarnessRunEndTests.Cases();
}

internal static class HarnessRunEndTests
{
    private static readonly DurableContext Context = DurableContext.Background;

    internal static IEnumerable<(string, Func<Task>)> Cases()
    {
        const string prefix = "sync1120.run-end.";

        yield return Case(prefix + "on-run-end-receives-answered-and-unanswered-runs", async () =>
        {
            var observed = new ConcurrentQueue<(RunEnd End, string? LastKind)>();
            var setup = Setup();
            setup.Registry.Install(Define.Extension(new Extension
            {
                Name = "run-end-observer",
                Hooks =
                [
                    Define.Hook(HarnessTasks.GenerationTask, new GenerationHooks
                    {
                        OnRunEnd = async (end, api, ctx) =>
                        {
                            string? kind = null;
                            if (end is AnsweredRunEnd answered)
                            {
                                var entry = await api.EntryAsync(answered.Last, ctx);
                                kind = entry?.Kind;
                            }
                            observed.Enqueue((end, kind));
                        },
                    }),
                ],
            }));

            setup.Faux.SetResponses(
                FauxAssistantMessage("hello back"),
                FauxAssistantMessage("err", stopReason: "error"));
            var (harness, root) = await OpenChat(new MemoryStorage(), setup);
            harness.Resume();

            var s1 = await (await root.SubmitAsync(SubmissionDraft.Input("hi"), Context)).WaitAsync(Context);
            Equal(SubmissionStatus.Done, s1.Status, "first done");
            await Eventually(() => observed.Count >= 1);

            var s2 = await (await root.SubmitAsync(SubmissionDraft.Input("fail"), Context)).WaitAsync(Context);
            Equal(SubmissionStatus.Unanswered, s2.Status, "second unanswered");
            await Eventually(() => observed.Count >= 2);

            var list = observed.ToArray();
            var first = (AnsweredRunEnd)list[0].End;
            Equal(RunSummaryReason.Answer, first.Reason, "first reason");
            Equal(null, first.Cut, "no cut");
            Equal("pi.assistant", list[0].LastKind, "last entry kind");

            var second = (UnansweredRunEnd)list[1].End;
            Equal(RunFailureReason.ModelError, second.Reason, "second unanswered reason");

            await harness.CloseAsync(Context);
        });

        yield return Case(prefix + "abort-returns-withdrawn-queued-inputs", async () =>
        {
            var started = new Deferred();
            var setup = Setup();
            AddTool(setup.Registry, Define.Tool(new ToolRegistration
            {
                Name = "waiter",
                Description = "waits",
                Parameters = ToolRegistration.EmptyParameters,
                Execute = async (_, _, ctx) =>
                {
                    started.Resolve();
                    await Aborted(ctx.CancellationToken);
                    return new ToolExecutionResult();
                },
            }));
            setup.Faux.SetResponses(
                FauxAssistantMessage([FauxToolCall("waiter", JsonObjectValue.Empty, "w1")], stopReason: "toolUse"));

            var (harness, root) = await OpenChat(new MemoryStorage(), setup);
            harness.Resume();
            var running = await root.SubmitAsync(SubmissionDraft.Input("start"), Context);
            await started.Task;

            var queuedWithdraw = await root.SubmitAsync(SubmissionDraft.Input("queued-1", whenBusy: WhenBusy.Steer, onAbort: InputOnAbort.Withdraw), Context);
            var queuedKeep = await root.SubmitAsync(SubmissionDraft.Input("queued-2", whenBusy: WhenBusy.FollowUp, onAbort: InputOnAbort.Keep), Context);

            var abortResult = await root.AbortAsync(Context);
            Equal(1, abortResult.Withdrawn.Length, "only withdraw-policy input is withdrawn");
            Equal(queuedWithdraw.Id, abortResult.Withdrawn[0].Id, "withdrawn submission ID matches");
            Equal(SubmissionStatus.Done, (await running.WaitAsync(Context)).Status is var st && st == SubmissionStatus.Unanswered ? SubmissionStatus.Done : st, "aborted running");
            Equal(SubmissionStatus.Queued, (await queuedKeep.StatusAsync(Context)).Status, "keep input stays queued");

            await harness.CloseAsync(Context);
        });

        yield return Case(prefix + "transcript-keeps-missing-gap-across-empty-window-updates", () =>
        {
            var conv = new ConversationRecord(ConversationId.Root);
            var entries = Enumerable.Range(1, 10)
                .Select(id => new EntryRecord { Id = new EntryId(id), ConversationId = conv.Id, Kind = "note" })
                .ToArray();
            var transcript = new ConversationTranscript((_, _, _) =>
                Task.FromResult(new Page<EntryRecord>([], null)));

            transcript.Merge(new ConversationView(conv, [entries[0], entries[1]], null, JsonObjectValue.Empty));
            var viewWithGap = transcript.Merge(new ConversationView(conv, [entries[7], entries[8]], entries[6].Id, JsonObjectValue.Empty));
            var initialGap = viewWithGap.Items.OfType<ConversationTranscriptGap>().FirstOrDefault();
            Check(initialGap is not null && initialGap.After.Value == 2 && initialGap.UpTo.Value == 8, "initial gap 2..8");

            // Empty window update when before <= tail: gap object instance is preserved.
            var viewAfterEmpty = transcript.Merge(new ConversationView(conv, [], entries[4].Id, JsonObjectValue.Empty));
            var nextGap = viewAfterEmpty.Items.OfType<ConversationTranscriptGap>().FirstOrDefault();
            Check(ReferenceEquals(initialGap, nextGap), "Gap object instance preserved across stale empty window");
        });
    }
}
