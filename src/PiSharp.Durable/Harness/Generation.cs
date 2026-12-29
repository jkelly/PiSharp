// Pi f9a26365568127461c47a07a37dcb42c140a3ac5 (MIT): packages/durable/src/harness/generation.ts. v1.2.0: the prepare checkpoint's
// threshold flag and a failed blocking threshold compaction failing the run with model_error (area j), and tool task v2 (area a): a round's
// tool tasks take {kind: "model", assistant, callId}, a round reads controls only from model-issued results (a version 1 result has no
// kind), and handing a round over removes pi.live.nestedTools with its slots. Pi v1.5.0 sync (area harness-options): the threshold check
// and overflow recovery use the per-model compaction policy (upstream 6085986e4, #10942; Compaction.PolicyFor). Pi v1.5.0 sync (area
// model-requests): classify records the requested thinking level on every provider message it
// handles, and a poll checkpoint pins it (upstream d5b3de22d); a request passes the beforeProviderRequest chain as its onPayload
// (upstream d280e1ffa), only when the phase's agent has such a hook. Pi v1.5.0 sync (area sleep): retry backoffs and deferred polls
// sleep instead of waiting in a running phase, and a retry or poll run before its time (an early wake, or a record an earlier version
// stored as running) sleeps again; poll checks pollAt before the model lookup (f75b3240a, ec1be23eb). The partial throttle arms
// runtime.SetTimer. Pi v1.5.0 sync (area reports): settings.afterFailedRun decides the inputs queued behind a run that fails with
// model_error or no_model (prepareFailure, read before the commit's first table write, and endFailedRun; a30c2a81d); the environment
// builder's failure reports host_error env, a section's extension_error with its extension, and a deferred cancel's host_error models.
// Pi v1.5.0 sync (area telemetry, 2ec55d808): a request, a deferred poll and a deferred cancel pass the phase's span as their telemetry
// parent, and a run's generation is created with its inputs' submission IDs, so its trace is the first admission's and the others link.
// Pi v1.5.0 sync (area partial-commits, da412b039): partial commits append what text and thinking grew by and apply the argument changes
// of their own parse of the streamed argument text (PartialChanges), so a committed partial now carries a streaming tool call's parsed
// arguments, as upstream's does. Pi v1.5.0 sync (area deferred-commits, 6c2fd73b0): partial commits are deferred (Live.ProgressCommit),
// and so is the request phase's attempt commit unless it converts an interrupted attempt's partial (e5c6182ba, durable@1.5.0 Changed#5).
// Pi v1.5.0 sync (area group-commit-scheduler, e5c6182ba): the prepare phase's commit reads the newest entry with tx.LatestEntryIdAsync
// (upstream tx.latestEntryId), not a one-entry scan.
// Pi v1.5.0 sync (area run-failure, f3255de76): a run that ends without an answer records pi.live.runFailure (Live.EndRun with a RunEnd):
// model_error with the error text, no_model naming the missing model (its inputs' settlement keeps no detail), aborted and reset;
// StartRunAsync removes it, except for the run afterFailedRun: continue or a reset's queued input starts in the same commit (keepFailure).
// Pi v1.5.0 sync (area restarts, b3a29f111): a request or poll the host died during (TaskRecord.Restarts) is a failed attempt under
// settings.retry, not a resend (Interrupted): the committed partial becomes an aborted entry, the next attempt follows the backoff (a
// poll's polls its deferred response again: the retry checkpoint keeps {model, thinkingLevel?, cutoff, handle} as poll, and its retry
// phase moves to poll), and with no retry left the run ends runFailure interrupted, cancelling a polled deferred response. Every phase
// first ends a generation cut off settings.restartLimit times (EndCutOff): runFailure restart_limit, keeping the partial and cancelling the
// deferred response only at the limit, not past it. The abort handler cancels the deferred response a retry would poll again (DeferredOf).
// The finish and drain phases end themselves too (EndAnsweredCutOffAsync, area run-end). PiSharp-only (decision 0011): the next attempt after
// an interrupted request is that request recovered, so it keeps the stream metadata the request was prepared with (a host's op and
// account, SessionStreamMetadata): the retry checkpoint and the next prepare checkpoint carry it as metadata, pinned only when the
// interrupted request had any, so upstream records keep their shape; the other stream options are read again at the next prepare, as
// upstream's are.
// Pi v1.5.0 sync (area tool-tasks, 1c6928b30, #11043): pi.generation is version 2, and its migrate keeps a version 1 record. Every call of a
// round gets a pi.tool task owned by the generation, in call order: a call to a tool its request did not offer is flagged unoffered: true in
// its task input and its pi.live.tools slot, and its task settles tool_unavailable through afterTool, where v1.2.0 appended its result in the
// round's first commit without a task. A sequential round keeps such a call pending, flagged, until its turn (which a version 1 Harness would
// start unflagged, so it leaves version 2 blocked: task_too_old). The abort handler answers an unstarted flagged call tool_unavailable, not
// aborted, and finishToolRound reads the controls in call order (the slots' order), every slot's counting toward terminate.
// Pi v1.5.0 sync (area admission, fb524dd2e, #11043): a run whose context does not end in a user message or tool results (system messages
// aside) ends before any request, unanswered with nothing_to_answer (FailNothingToAnswerAsync), as a continue after an answer or in an empty
// conversation does; the request commit's cutoff then always finds an entry. StartRunAsync's inputs may include a continue.
// Pi v1.5.0 sync (area live-turns, f6a9db1d8, #11043): a tool round is one turn of its run (pi.live.run.turns, 0 at every run start), and
// the round that reaches the phase agent's maxTurns runs its tools and then ends the run like a failure, unanswered with turn_limit and
// detail "1 turn" or "N turns": settings.afterFailedRun decides the queued inputs, and a continue resumes on the round's results. answer
// decides an onYield continuation from the inbox before the final boundary places anything (TakesContinuation), and the continuation starts
// the count over.
// Pi v1.5.0 sync (area run-end, 38ff99177, 7e15f9601, #11141): a tool round's handoff appends its reset first and then continues the run in
// the new context at the postTools boundary (a terminate round still ends it at the final boundary, and the turn limit and a queued reset
// still end it), with queued writes and selected steers placed after the reset. With an afterRun hook selected (AsksAfterRunAsync), a run
// that answers (a final answer without a taken continuation, or a terminate round) holds pi.live.run in commit A (HoldRun): its inputs
// settle done with the answer, run.inputs becomes [], run.afterRun {}, the presentation goes, and the generation moves to finish
// {phase, run: RunSummary}. finish asks the hooks (a crash there asks again) and checks what they asked for off the line
// (PrepareRunEndTasks: not built-in, installed, initial() run once on the installed definition and starting at one of its phases; a
// rejected request is skipped, and one hook's rejections throw together, reported against its extension); with none it ends the run, else
// it creates them as its children, lists them in run.afterRun.tasks and waits in drain {phase, answer, tasks}, allSettled. drain then
// ends the run in commit B (EndAnsweredRunAsync): the final boundary places what it selects, the run ends done, and selected user items
// start the next run. Cut off restartLimit times in finish or drain, the generation ends completed without its tasks, the run without a
// failure and queued items left queued, marked so the scheduler reports task_interrupted restart_limit (EndedByCrashes). An abort in
// either ends the run without a failure (Live.EndRun). pi.live.run.first is the first entry the boundary that started a run placed
// (BoundaryResult.First), a continue's the failed run's (Submissions.cs), otherwise its first tool-calling answer (StartToolRoundAsync);
// RunSummary.first falls back to the answer. pi.generation stays version 2, as upstream adds the phases without a bump.
// Pi v1.6.0 sync (faac585884ae2c013a6b1400f3e9e77f10b34bac): hooks that start tasks, and pi.generation version 3. afterTools hooks
// return the tasks they ask for (PrepareHookTasks, CreateHookTasksAsync, shared with afterRun): the round then waits on them in
// afterTools {phase, assistant, tools, tasks} and ends as the tools phase ends it (EndToolRoundAsync), the run too when one completed with
// {terminate: true}; a task that completes with anything but an AfterToolsDecision is reported against the extension that installed it.
// An onYield hook's first result wins: a continuation, or tasks that decide whether the answer stands. With tasks the answer is appended
// without a boundary, the run's inputs stay open (pi.live.run.yield {answer, tasks}) and the generation waits in yield {phase, answer,
// tasks}; then the first task in creation order that completed with a valid {continue} continues the run, as a hook's continuation does
// (ConcludeAnswerAsync, shared with AnswerAsync), and otherwise the answer stands. An abort in yield ends the run done with its answer.
//
// Mappings:
// - Checkpoints, live state and results are upstream's JSON, built in upstream's key order: prepare {phase, attempt, compacted?, overflow?},
//   request {phase, attempt, compacted?, model, thinkingLevel, streamOptions, cutoff}, retry {phase, attempt, compacted?, until, poll?:
//   {model, thinkingLevel?, cutoff, handle}}, poll
//   {phase, attempt, compacted?, model, thinkingLevel?, cutoff, handle, pollAt}, tools {phase, assistant, tools, pending}; the result is
//   {entryId}.
// - Provider messages cross IDurableModels as PiSharp.Contracts values and are stored as pi-ai wire JSON (PiWireJson). Stream events are
//   compact frames, not upstream's events carrying a `partial`; the partial is the snapshot of a PiSharp.AI AssistantStreamReducer fed
//   every non-terminal event, which a partial commit converts only after a block starts or ends (PartialMessage: between those, text and
//   thinking grow by appends, as upstream's copyJson shares the provider's strings). A message with a non-finite usage count is not strict
//   JSON and throws Chord's copyJson error, as upstream's copy does; PiWireJson alone would write it as null.
// - The partial throttle's timers are runtime.SetTimer's (HarnessOptions.SetTimer), so fake time drives them as vi fake timers would. Its
//   one commit in flight is tracked under a lock: timer callbacks run on other threads.
// - The invocation signal is ITaskRuntime.Signal: it is passed to the stream and polls as their cancellation token, and
//   `signal.throwIfAborted()` throws OperationCanceledException.
using System.Collections.Immutable;
using System.Text;
using PiSharp.AI;
using PiSharp.Contracts;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Chord.Delta;
using PiSharp.Durable.Internal;
using PiSharp.Durable.Internal.PiAi;

namespace PiSharp.Durable;

/// <summary>Built-in tasks: the generation task (upstream <c>GenerationTask</c>, kind <c>pi.generation</c>, version 3).</summary>
public static partial class HarnessTasks
{
    /// <summary>
    /// Built-in generation task (upstream <c>GenerationTask</c>): prepares the positional system prompt and tool loadout, requests or polls
    /// the model, retries, and classifies the response. Its input is <c>{}</c>; the run's inputs live in <c>pi.live.run</c>. It starts at
    /// <c>{phase: "prepare", attempt: 1}</c>.
    /// </summary>
    public static DurableTask GenerationTask { get; } = Tasks.DefineTask(new TaskDefinition
    {
        Name = "pi.generation",
        Version = 3,
        Initial = _ => JsonValue.Parse("""{"phase":"prepare","attempt":1}"""),
        // Version 2 leaves calls to tools not offered in a sequential round's `pending`, flagged `unoffered` in their slots. A version 1
        // Harness would start their tool tasks unflagged, resolving the name, so it leaves version 2 blocked instead. Version 3 adds the
        // afterTools and yield phases. Older checkpoints are kept as they are.
        Migrate = (input, checkpoint, _) => new TaskMigrationResult(input, checkpoint),
        Phases = new Dictionary<string, TaskPhaseHandler>(StringComparer.Ordinal)
        {
            ["prepare"] = GenerationPhases.PrepareAsync,
            ["request"] = GenerationPhases.RequestAsync,
            ["retry"] = GenerationPhases.RetryAsync,
            ["poll"] = GenerationPhases.PollAsync,
            ["tools"] = GenerationPhases.ToolsAsync,
            ["finish"] = GenerationPhases.FinishAsync,
            ["drain"] = GenerationPhases.DrainAsync,
            ["afterTools"] = GenerationPhases.AfterToolsAsync,
            ["yield"] = GenerationPhases.YieldAsync,
        },
        Abort = GenerationPhases.AbortAsync,
    });

    /// <summary>
    /// Appends a committed partial left by an interrupted, aborted, faulted or orphaned attempt as an aborted assistant entry; the caller
    /// replaces or removes <c>generation</c> (upstream <c>convertPartial</c>).
    /// </summary>
    internal static async Task ConvertPartialAsync(ITx tx, DraftObject live, ConversationId conversationId)
    {
        if (!live.ContainsKey("generation") || live.Get("generation") is not JsonObjectValue generation ||
            !generation.TryGetValue("message", out var partial) || partial is not JsonObjectValue message) return;
        await AppendAssistantAsync(tx, conversationId, message.SetItem("stopReason", "aborted")).ConfigureAwait(false);
    }

    /// <summary>
    /// Appends a provider result and adds its usage to <c>pi.usage</c> under <c>provider/model</c> in the same commit (upstream
    /// <c>appendAssistant</c>). Every built-in writer of assistant entries goes through here, so the usage ledger stays complete.
    /// </summary>
    internal static async Task<EntryRecord> AppendAssistantAsync(ITx tx, ConversationId conversationId, JsonObjectValue message)
    {
        var key = $"{Text(message, "provider")}/{Text(message, "model")}";
        await UsageLedger.RecordUsageAsync(tx, conversationId, "models", key, (JsonObjectValue)message["usage"]).ConfigureAwait(false);
        return await tx.AppendEntryAsync(Entries.AssistantEntry, conversationId, new TypedEntryDraft { Model = JsonValue.Array(message) })
            .ConfigureAwait(false);
    }

    /// <summary>Starts a run for <paramref name="inputs"/>, placed input and continue submissions, whose first entry is <paramref name="first"/>
    /// (<c>LiveRun.first</c>): a new generation takes <c>pi.live.run</c>, <c>{taskId, inputs, turns: 0, first?}</c> (upstream <c>startRun</c>).
    /// Removes <c>runFailure</c>, unless <paramref name="keepFailure"/>: a run started in the commit that ended the failed one keeps its
    /// failure.</summary>
    internal static async Task StartRunAsync(ITx tx, ConversationId conversationId, DraftObject live, IEnumerable<SubmissionId> inputs,
        EntryId? first, bool keepFailure = false)
    {
        var ids = inputs as IReadOnlyList<SubmissionId> ?? [.. inputs];
        inputs = ids;
        var taskId = await CreateGenerationAsync(tx, conversationId, ids).ConfigureAwait(false);
        live.Set("run", JsonValue.Object([
            KeyValuePair.Create("taskId", (JsonValue)taskId.ToJson()),
            KeyValuePair.Create("inputs", (JsonValue)JsonValue.Array(inputs.Select(id => (JsonValue)id.ToJson()))),
            KeyValuePair.Create("turns", (JsonValue)0),
            .. first is { } start ? [KeyValuePair.Create("first", (JsonValue)start.ToJson())] : Array.Empty<KeyValuePair<string, JsonValue>>(),
        ]));
        if (!keepFailure) live.Delete("runFailure");
    }

    /// <summary>The tool rounds the run owned by <paramref name="taskId"/> took so far (<c>pi.live.run.turns</c>); 0 when another task owns
    /// the run, or none runs.</summary>
    internal static long RunTurns(DraftObject live, TaskId taskId) =>
        RunTaskId(live) == taskId.Value && ((JsonObjectValue)live.Get("run")!).TryGetValue("turns", out var turns) && turns is JsonNumberValue count
            ? (long)count.Value : 0;

    /// <summary>Sets the turn count of the run owned by <paramref name="taskId"/>, if it owns the run.</summary>
    internal static void SetRunTurns(DraftObject live, TaskId taskId, long turns)
    {
        if (RunTaskId(live) == taskId.Value) live.GetObject("run").Set("turns", JsonValue.Number(turns));
    }

    /// <summary>A generation owned by its conversation (upstream <c>createGeneration</c>); a run's generation is traced from its inputs'
    /// admissions (<paramref name="submissionIds"/>, upstream <c>TaskCreationOptions.submissionIds</c>).</summary>
    internal static Task<TaskId> CreateGenerationAsync(ITx tx, ConversationId conversationId, IReadOnlyList<SubmissionId>? submissionIds = null)
    {
        var options = new TaskOptions(TaskOwnership.Conversation) { ConversationId = conversationId };
        return tx is Transaction transaction && submissionIds is not null
            ? transaction.CreateTaskAsync(GenerationTask, JsonObjectValue.Empty, options, submissionIds)
            : tx.CreateTaskAsync(GenerationTask, JsonObjectValue.Empty, options);
    }

    /// <summary>Hands run control from <paramref name="from"/> to <paramref name="to"/>; the run's inputs move with it (upstream
    /// <c>handOver</c>).</summary>
    internal static void HandOver(DraftObject live, TaskId from, TaskId to)
    {
        if (RunTaskId(live) == from.Value) live.GetObject("run").Set("taskId", to.ToJson());
    }

    internal static long? RunTaskId(DraftObject live) =>
        live.ContainsKey("run") && live.Get("run") is JsonObjectValue run && run.TryGetValue("taskId", out var id) && id is JsonNumberValue number
            ? (long)number.Value : null;

    private static string Text(JsonObjectValue value, string key) =>
        value.TryGetValue(key, out var field) && field is JsonStringValue text ? text.Value : field?.ToJson() ?? "undefined";
}

/// <summary>The generation task's phases and helpers (upstream <c>generation.ts</c>).</summary>
internal static partial class GenerationPhases
{
    /// <summary>How a run answered, as its end reports it (<c>RunSummary</c> without its first entry).</summary>
    internal sealed record Answered(RunSummaryReason Reason, EntryId Answer, EntryId Last)
    {
        public static Answered FromRunSummary(RunSummary summary) => new(summary.Reason, summary.Answer, summary.Last);
    }

    internal static Answered PlainAnswer(EntryId answer) => new(RunSummaryReason.Answer, answer, answer);

    internal static Answered? CheckpointAnswer(JsonObjectValue checkpoint) => Str(checkpoint, "phase") switch
    {
        "finish" => checkpoint.TryGetValue("run", out var run) ? Answered.FromRunSummary(RunSummary.FromJson(run)) : null,
        "drain" or "yield" => checkpoint.TryGetValue("answer", out var ans) ? PlainAnswer(new EntryId(Id(ans))) : null,
        _ => null,
    };

    private const double DefaultPollAfterMs = 5000;

    /// <summary>What classification needs from the request that produced a message (upstream <c>Request</c>).</summary>
    private sealed record Request(int Attempt, TaskId? Compacted, ModelRef Model, string? ThinkingLevel, EntryId Cutoff)
    {
        /// <summary>Committed model context through <see cref="Cutoff"/>, when the phase already derived it.</summary>
        public ImmutableArray<JsonValue>? Messages { get; init; }
        /// <summary>Set when the message came from polling, so a still deferred result polls strictly later.</summary>
        public double? PollAt { get; init; }
    }

    // ─── Phases ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Renders the system prompt and tool loadout and appends the positional <c>pi.system</c> entries they need, then moves to
    /// <c>request</c>. The agent and settings resolved here are fixed for this request. Only the Harness writes to a busy conversation, so
    /// the transcript read here is still the tail at the commit.
    /// </summary>
    public static async Task PrepareAsync(RunningTask task, ITaskRuntime runtime, DurableContext context)
    {
        if (Live.CutOffTooOften(task, runtime))
        {
            await EndCutOffAsync(runtime, task, context).ConfigureAwait(false);
            return;
        }
        var conversationId = runtime.ConversationId;
        var agent = await runtime.AgentAsync(context).ConfigureAwait(false);
        var settings = runtime.Settings;
        var model = agent.Model;
        var resolved = model is null ? null : runtime.Models.GetModel(model.Provider, model.ModelId);
        if (model is null || resolved is null)
        {
            await FailNoModelAsync(runtime, model, context).ConfigureAwait(false);
            return;
        }
        var checkpoint = (JsonObjectValue)task.Checkpoint;
        var attempt = Attempt(checkpoint);
        var compacted = OptionalTask(checkpoint, "compacted");
        var overflow = checkpoint.TryGetValue("overflow", out var text) && text is JsonStringValue overflowText ? overflowText.Value : null;
        var recovered = RecoveredMetadata(checkpoint);
        if (compacted is { } compaction && overflow is not null)
        {
            var outcome = (await runtime.OutcomesAsync([compaction], context).ConfigureAwait(false))[0];
            if (outcome is not CompletedTaskOutcome { Result: JsonObjectValue result } || !result.ContainsKey("entryId"))
            {
                await FailModelErrorAsync(runtime, overflow, context).ConfigureAwait(false);
                return;
            }
        }
        // A threshold compaction that found nothing to compact or was declined leaves a request that may still fit. One that failed left a
        // context it judged too large: sending it would at best leave no room for the answer.
        if (compacted is { } blocking && checkpoint.TryGetValue("threshold", out var blocked) && blocked is JsonBooleanValue { Value: true })
        {
            var outcome = (await runtime.OutcomesAsync([blocking], context).ConfigureAwait(false))[0];
            if (outcome is not CompletedTaskOutcome)
            {
                await FailModelErrorAsync(runtime, CompactionFailure(outcome), context).ConfigureAwait(false);
                return;
            }
        }
        var view = await runtime.ContextAsync(conversationId, context).ConfigureAwait(false);
        // The model owes an answer only to a context ending in a user message or tool results; system messages say nothing it answers.
        // Otherwise, as for a continue after an answer or in an empty conversation, end the run before any request.
        var last = view.Messages.LastOrDefault(message => RoleOf(message) != "system");
        if (RoleOf(last) is not ("user" or "toolResult"))
        {
            await FailNothingToAnswerAsync(runtime, context).ConfigureAwait(false);
            return;
        }
        var shown = HarnessPrompt.ReplaySections(view.Messages);
        Env.IExecutionEnv? env = null;
        try
        {
            env = await runtime.EnvAsync(context).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (context.IsCancellationRequested) throw;
            runtime.Report(error, ReportFrom.Host(HostCallback.Env));
        }
        var input = new PromptInput { ConversationId = conversationId, Agent = agent, Env = env, Shown = shown, Read = runtime };
        var desired = await HarnessPrompt.RenderSectionsAsync(agent.Sections, input, shown,
            (error, section) => runtime.Report(error, ReportFrom.FromExtension(Agents.SectionExtension(agent, section.Key))), context).ConfigureAwait(false);
        var entry = HarnessPrompt.PlanSystemEntry(view, desired, agent.Tools, runtime.Now());
        var threshold = compacted is null ? ThresholdCompaction(view, entry, resolved.ContextWindow, Compaction.PolicyFor(settings, model, agent.Compaction)) : null;
        if (threshold == "blocking")
        {
            // Compact first and prepare again; the transcript is unchanged until the compaction appends.
            await runtime.CommitAsync(async (tx, _) =>
            {
                var child = await Compaction.CreateCompactionAsync(tx, conversationId, "threshold", owner: runtime.TaskId).ConfigureAwait(false);
                return (TaskState?)NextTaskState.Waiting(Prepare(attempt, child, null, threshold: true, recovered), [child], JoinPolicy.AllSettled);
            }, context).ConfigureAwait(false);
            return;
        }
        await runtime.CommitAsync(async (tx, _) =>
        {
            // The context ends in a message the model answers, so the conversation has an entry.
            var tail = (await tx.LatestEntryIdAsync(conversationId).ConfigureAwait(false))!.Value;
            if (entry is not null) tail = (await tx.AppendEntryAsync(Entries.SystemEntry, conversationId, entry).ConfigureAwait(false)).Id;
            // Checked in this commit, so a compaction admitted during preparation counts.
            if (threshold == "background" && !(await tx.DocAsync(Live.LiveDoc, conversationId).ConfigureAwait(false)).ContainsKey("compactions"))
                await Compaction.CreateCompactionAsync(tx, conversationId, "threshold").ConfigureAwait(false);
            var request = new RecordJson.Writer()
                .Add("phase", "request")
                .Number("attempt", attempt)
                .Add("compacted", compacted?.ToJson())
                .Add("model", model.ToJson())
                .Add("thinkingLevel", agent.ThinkingLevel)
                .Add("streamOptions", StreamOptionsJson(recovered is null ? settings.Stream : settings.Stream with { Metadata = recovered }))
                // PiSharp-only (decision 0007): pinned only when set, so upstream records keep their shape.
                .Add("serviceTier", agent.ServiceTier)
                .Add("cutoff", tail.ToJson())
                .Build();
            return (TaskState?)NextTaskState.Running(request);
        }, context).ConfigureAwait(false);
    }

    public static async Task RequestAsync(RunningTask task, ITaskRuntime runtime, DurableContext context)
    {
        // Charging the attempt may itself be what keeps failing, such as converting a huge partial: the limit ends it.
        if (Live.CutOffTooOften(task, runtime))
        {
            await EndCutOffAsync(runtime, task, context).ConfigureAwait(false);
            return;
        }
        var checkpoint = (JsonObjectValue)task.Checkpoint;
        // The host stopped while this request was in flight: a failed attempt, not a resend (spec §8.3).
        if (task.Restarts is not null)
        {
            await InterruptedAsync(runtime, checkpoint, context).ConfigureAwait(false);
            return;
        }
        var attempt = Attempt(checkpoint);
        var compacted = OptionalTask(checkpoint, "compacted");
        var reference = ModelRef.FromJson(checkpoint["model"])!;
        var thinkingLevel = ((JsonStringValue)checkpoint["thinkingLevel"]).Value;
        var serviceTier = checkpoint.TryGetValue("serviceTier", out var tier) && tier is JsonStringValue tierText ? tierText.Value : null;
        var streamOptions = checkpoint.TryGetValue("streamOptions", out var pinned) && pinned is JsonObjectValue options ? options : JsonObjectValue.Empty;
        var cutoff = new EntryId(Id(checkpoint["cutoff"]));
        var conversationId = runtime.ConversationId;
        // The attempt shown is presentation, stored like progress (Live.ProgressCommit); converting a partial left by an interrupted attempt
        // appends an entry, which makes the commit immediate.
        await runtime.CommitAsync(async (tx, _) =>
        {
            var live = await tx.DocAsync(Live.LiveDoc, conversationId).ConfigureAwait(false);
            await HarnessTasks.ConvertPartialAsync(tx, live, conversationId).ConfigureAwait(false);
            live.Set("generation", GenerationState(attempt));
        }, context, Live.ProgressCommit).ConfigureAwait(false);
        var model = runtime.Models.GetModel(reference.Provider, reference.ModelId);
        if (model is null)
        {
            await FailNoModelAsync(runtime, reference, context).ConfigureAwait(false);
            return;
        }
        var view = await runtime.ContextAsync(conversationId, context, cutoff).ConfigureAwait(false);
        var messages = view.Messages;
        await runtime.Hooks.EachAsync<GenerationHooks, Func<ImmutableArray<JsonValue>, IHookApi, DurableContext, Task<ImmutableArray<JsonValue>?>>>(
            hooks => hooks.BeforeRequest, async hook =>
            {
                if (await hook(messages, runtime, context).ConfigureAwait(false) is { } replaced) messages = replaced;
            }).ConfigureAwait(false);
        var request = StreamOptions(streamOptions) with
        {
            SessionId = await ProviderIdentity.EnsureProviderSessionIdAsync(runtime, context).ConfigureAwait(false),
            Reasoning = thinkingLevel == "off" ? null : thinkingLevel,
            ServiceTier = serviceTier,
            OnPayload = await ProviderPayloadAsync(runtime, context).ConfigureAwait(false),
            Telemetry = context.Telemetry,
        };
        var (message, retryableTransportFailure) = await StreamResponseAsync(runtime, model, messages, request, attempt, context).ConfigureAwait(false);
        await ClassifyAsync(runtime, new Request(attempt, compacted, reference, thinkingLevel, cutoff) { Messages = view.Messages }, message, context, retryableTransportFailure)
            .ConfigureAwait(false);
    }

    /// <summary>After the backoff's sleep; a run before <c>until</c> (an early wake, or a record of an earlier version) sleeps again.</summary>
    public static async Task RetryAsync(RunningTask task, ITaskRuntime runtime, DurableContext context)
    {
        var checkpoint = (JsonObjectValue)task.Checkpoint;
        var attempt = Attempt(checkpoint);
        var compacted = OptionalTask(checkpoint, "compacted");
        var until = ((JsonNumberValue)checkpoint["until"]).Value;
        var poll = checkpoint.TryGetValue("poll", out var polled) && polled is JsonObjectValue deferred ? deferred : null;
        var recovered = RecoveredMetadata(checkpoint);
        if (Live.CutOffTooOften(task, runtime))
        {
            await EndCutOffAsync(runtime, task, context).ConfigureAwait(false);
            return;
        }
        if (until > runtime.Now())
        {
            await runtime.SleepUntilAsync(until, checkpoint, context).ConfigureAwait(false);
            return;
        }
        await runtime.CommitAsync(async (tx, _) =>
        {
            var live = await tx.DocAsync(Live.LiveDoc, runtime.ConversationId).ConfigureAwait(false);
            // A poll the host died during polls its response again, as the next attempt.
            if (poll is not null)
            {
                var pollAt = runtime.Now();
                live.Set("generation", new RecordJson.Writer().Number("attempt", attempt + 1)
                    .Add("deferred", JsonValue.Object([KeyValuePair.Create("pollAt", (JsonValue)pollAt)])).Build());
                var next = new RecordJson.Writer().Add("phase", "poll").Number("attempt", attempt + 1).Add("compacted", compacted?.ToJson());
                foreach (var (key, value) in poll) next.Add(key, value);
                return (TaskState?)NextTaskState.Running(next.Number("pollAt", pollAt).Build());
            }
            live.Set("generation", GenerationState(attempt + 1));
            return (TaskState?)NextTaskState.Running(Prepare(attempt + 1, compacted, null, metadata: recovered));
        }, context).ConfigureAwait(false);
    }

    /// <summary>After the sleep until <c>pollAt</c>; a run before it (an early wake, or a record of an earlier version) sleeps again.</summary>
    public static async Task PollAsync(RunningTask task, ITaskRuntime runtime, DurableContext context)
    {
        var checkpoint = (JsonObjectValue)task.Checkpoint;
        var pollAt = ((JsonNumberValue)checkpoint["pollAt"]).Value;
        if (Live.CutOffTooOften(task, runtime))
        {
            await EndCutOffAsync(runtime, task, context).ConfigureAwait(false);
            return;
        }
        // The host stopped while the poll's fetch was in flight: a failed attempt, as for a request. Checked before the time, which may have
        // moved backwards on a replacement host; a sleeping poll is never cut off.
        if (task.Restarts is not null)
        {
            await InterruptedAsync(runtime, checkpoint, context).ConfigureAwait(false);
            return;
        }
        if (pollAt > runtime.Now())
        {
            await runtime.SleepUntilAsync(pollAt, checkpoint, context).ConfigureAwait(false);
            return;
        }
        var reference = ModelRef.FromJson(checkpoint["model"])!;
        var model = runtime.Models.GetModel(reference.Provider, reference.ModelId);
        if (model is null)
        {
            await FailNoModelAsync(runtime, reference, context).ConfigureAwait(false);
            return;
        }
        var handle = new DurableDeferredHandle((JsonObjectValue)checkpoint["handle"]);
        var fetched = await runtime.Models.FetchDeferredAsync(model, handle, new DurableRequestOptions { Telemetry = context.Telemetry },
            runtime.Signal).ConfigureAwait(false);
        // A checkpoint an earlier version wrote has no thinking level, and its answer records none.
        var thinkingLevel = checkpoint.TryGetValue("thinkingLevel", out var level) && level is JsonStringValue levelText ? levelText.Value : null;
        var request = new Request(Attempt(checkpoint), OptionalTask(checkpoint, "compacted"), reference, thinkingLevel,
            new EntryId(Id(checkpoint["cutoff"])))
        {
            PollAt = pollAt,
        };
        await ClassifyAsync(runtime, request, ToWire(fetched), context).ConfigureAwait(false);
    }

    public static async Task ToolsAsync(RunningTask task, ITaskRuntime runtime, DurableContext context)
    {
        if (Live.CutOffTooOften(task, runtime))
        {
            await EndCutOffAsync(runtime, task, context).ConfigureAwait(false);
            return;
        }
        var checkpoint = (JsonObjectValue)task.Checkpoint;
        var assistant = new EntryId(Id(checkpoint["assistant"]));
        var tools = ((JsonArrayValue)checkpoint["tools"]).Select(id => new TaskId(Id(id))).ToList();
        var pending = ((JsonArrayValue)checkpoint["pending"]).Select(id => ((JsonStringValue)id).Value).ToList();
        if (pending.Count == 0)
        {
            await FinishToolRoundAsync(runtime, assistant, tools, context).ConfigureAwait(false);
            return;
        }
        var next = pending[0];
        // Sequential round: start the next call and wait for it.
        await runtime.CommitAsync(async (tx, _) =>
        {
            var live = await tx.DocAsync(Live.LiveDoc, runtime.ConversationId).ConfigureAwait(false);
            var slots = live.ContainsKey("tools") && live.Get("tools") is JsonArrayValue ? live.GetArray("tools") : null;
            var index = -1;
            for (var at = 0; slots is not null && at < slots.Count; at++)
            {
                var candidate = (JsonObjectValue)slots.Get(at);
                if (candidate.TryGetValue("callId", out var callId) && callId is JsonStringValue { Value: var id } && id == next && !candidate.ContainsKey("taskId"))
                {
                    index = at;
                    break;
                }
            }
            var unoffered = index >= 0 && ((JsonObjectValue)slots!.Get(index)).TryGetValue("unoffered", out var flag) && flag is JsonBooleanValue { Value: true };
            var taskId = await CreateToolTaskAsync(tx, runtime, assistant, next, unoffered).ConfigureAwait(false);
            if (index >= 0) slots!.GetObject(index).Set("taskId", taskId.ToJson());
            return (TaskState?)NextTaskState.Waiting(ToolsCheckpoint(assistant, [.. tools, taskId], pending.Skip(1)), [taskId], JoinPolicy.AllSettled);
        }, context).ConfigureAwait(false);
    }

    /// <summary>
    /// The run answered (upstream <c>finish</c>, spec §8.3): asks the <c>afterRun</c> hooks for tasks and creates them, as the generation's
    /// children, in the commit that moves to <c>drain</c>; without any, ends the run now. A crash here asks them again: nothing was created
    /// yet.
    /// </summary>
    public static async Task FinishAsync(RunningTask task, ITaskRuntime runtime, DurableContext context)
    {
        var run = RunSummary.FromJson(((JsonObjectValue)task.Checkpoint)["run"]);
        if (Live.CutOffTooOften(task, runtime))
        {
            await EndAnsweredCutOffAsync(runtime, task, Answered.FromRunSummary(run), context).ConfigureAwait(false);
            return;
        }
        var prepared = new List<PreparedTask>();
        await runtime.Hooks.EachAsync<GenerationHooks, Func<RunSummary, IHookApi, DurableContext, Task<IReadOnlyList<HookTask>?>>>(
            hooks => hooks.AfterRun, async hook =>
            {
                if (await hook(run, runtime, context).ConfigureAwait(false) is { } asked) PrepareHookTasks(runtime, asked, prepared);
            }).ConfigureAwait(false);
        if (prepared.Count == 0)
        {
            await EndAnsweredRunAsync(runtime, Answered.FromRunSummary(run), context).ConfigureAwait(false);
            return;
        }
        await runtime.CommitAsync(async (tx, _) =>
        {
            var tasks = await CreateHookTasksAsync(tx, runtime, prepared).ConfigureAwait(false);
            var live = await tx.DocAsync(Live.LiveDoc, runtime.ConversationId).ConfigureAwait(false);
            if (HarnessTasks.RunTaskId(live) == runtime.TaskId.Value && live.GetObject("run").ContainsKey("afterRun"))
            {
                var afterRun = live.GetObject("run").GetObject("afterRun");
                afterRun.Set("tasks", JsonValue.Array(tasks.Select(id => (JsonValue)id.ToJson())));
                if (!afterRun.ContainsKey("summary")) afterRun.Set("summary", run.ToJson());
            }
            var checkpoint = JsonValue.Object([
                KeyValuePair.Create("phase", (JsonValue)"drain"),
                KeyValuePair.Create("answer", (JsonValue)run.Answer.ToJson()),
                KeyValuePair.Create("tasks", (JsonValue)JsonValue.Array(tasks.Select(id => (JsonValue)id.ToJson()))),
            ]);
            return (TaskState?)NextTaskState.Waiting(checkpoint, tasks, JoinPolicy.AllSettled);
        }, context).ConfigureAwait(false);
    }

    /// <summary>The after-run tasks are terminal, whatever their outcomes: ends the run (upstream <c>drain</c>).</summary>
    public static async Task DrainAsync(RunningTask task, ITaskRuntime runtime, DurableContext context)
    {
        var fallback = PlainAnswer(new EntryId(Id(((JsonObjectValue)task.Checkpoint)["answer"])));
        if (Live.CutOffTooOften(task, runtime))
        {
            await EndAnsweredCutOffAsync(runtime, task, fallback, context).ConfigureAwait(false);
            return;
        }
        await EndAnsweredRunAsync(runtime, fallback, context).ConfigureAwait(false);
    }

    /// <summary>The <c>afterTools</c> tasks are terminal: ends the round, the run too when one asked to terminate (upstream
    /// <c>afterTools</c>).</summary>
    public static async Task AfterToolsAsync(RunningTask task, ITaskRuntime runtime, DurableContext context)
    {
        if (Live.CutOffTooOften(task, runtime))
        {
            await EndCutOffAsync(runtime, task, context).ConfigureAwait(false);
            return;
        }
        var checkpoint = (JsonObjectValue)task.Checkpoint;
        var assistant = new EntryId(Id(checkpoint["assistant"]));
        var tools = ((JsonArrayValue)checkpoint["tools"]).Select(id => new TaskId(Id(id))).ToList();
        var tasks = ((JsonArrayValue)checkpoint["tasks"]).Select(id => new TaskId(Id(id))).ToList();
        var terminate = false;
        var outcomes = await runtime.OutcomesAsync(tasks, context).ConfigureAwait(false);
        for (var index = 0; index < tasks.Count; index++)
        {
            if (outcomes[index] is not CompletedTaskOutcome completed) continue;
            var decision = AfterToolsDecisionOf(completed.Result);
            if (decision?.Terminate == true) terminate = true;
            if (decision is not null) continue;
            // Reported against the extension that installed the task, as a rule the one whose hook asked for it.
            var kind = (await runtime.GetTaskAsync(tasks[index], context).ConfigureAwait(false))?.Kind;
            var extension = runtime.Registry.Installed()
                .LastOrDefault(installed => installed.Tasks?.Any(each => each.Definition.Name == kind) == true)?.Name;
            runtime.Report(new InvalidOperationException($"afterTools task {tasks[index]} ({kind}) completed with no AfterToolsDecision"),
                ReportFrom.FromExtension(extension));
        }
        await EndToolRoundAsync(runtime, assistant, tools, terminate, context).ConfigureAwait(false);
    }

    /// <summary>
    /// The <c>onYield</c> tasks are terminal: the first in creation order that completed with a continuation continues the run, as a hook's
    /// continuation does; otherwise the answer stands and the run ends with it (upstream <c>yield</c>).
    /// </summary>
    public static async Task YieldAsync(RunningTask task, ITaskRuntime runtime, DurableContext context)
    {
        var checkpoint = (JsonObjectValue)task.Checkpoint;
        var answer = new EntryId(Id(checkpoint["answer"]));
        var tasks = ((JsonArrayValue)checkpoint["tasks"]).Select(id => new TaskId(Id(id))).ToList();
        // The run answered: the limit ends it with the answer.
        if (Live.CutOffTooOften(task, runtime))
        {
            await EndAnsweredCutOffAsync(runtime, task, PlainAnswer(answer), context).ConfigureAwait(false);
            return;
        }
        var outcomes = await runtime.OutcomesAsync(tasks, context).ConfigureAwait(false);
        var continuation = outcomes.Select(YieldContinuation).FirstOrDefault(input => input is not null);
        var afterRun = await AsksAfterRunAsync(runtime, context).ConfigureAwait(false);
        var conversationId = runtime.ConversationId;
        await runtime.CommitAsync(async (tx, _) =>
        {
            var boundary = await Inbox.PrepareBoundaryAsync(tx, conversationId, runtime.Settings).ConfigureAwait(false);
            var live = await tx.DocAsync(Live.LiveDoc, conversationId).ConfigureAwait(false);
            if (HarnessTasks.RunTaskId(live) == runtime.TaskId.Value) live.GetObject("run").Delete("yield");
            return (TaskState?)await ConcludeAnswerAsync(tx, runtime, live, boundary, answer, continuation, afterRun).ConfigureAwait(false);
        }, context).ConfigureAwait(false);
    }

    public static async Task AbortAsync(RunningTask task, ITaskRuntime runtime, DurableContext context)
    {
        var checkpoint = (JsonObjectValue)task.Checkpoint;
        var phase = task.Phase;
        if (DeferredOf(checkpoint) is { } polled) await CancelDeferredAsync(runtime, polled, context).ConfigureAwait(false);
        var conversationId = runtime.ConversationId;
        // Runs after the round's tool tasks are terminal; calls never started get `aborted` results (spec §8.5), unoffered ones
        // `tool_unavailable`.
        var unstarted = phase == "tools"
            ? await ReadCallsAsync(runtime, new EntryId(Id(checkpoint["assistant"])),
                [.. ((JsonArrayValue)checkpoint["pending"]).Select(id => ((JsonStringValue)id).Value)], context).ConfigureAwait(false)
            : [];
        await runtime.CommitAsync(async (tx, _) =>
        {
            var live = await tx.DocAsync(Live.LiveDoc, conversationId).ConfigureAwait(false);
            await HarnessTasks.ConvertPartialAsync(tx, live, conversationId).ConfigureAwait(false);
            foreach (var call in unstarted)
            {
                // A call its request did not offer could not have run either way.
                var unoffered = live.ContainsKey("tools") && live.Get("tools") is JsonArrayValue slots && slots.OfType<JsonObjectValue>().Any(slot =>
                    slot.TryGetValue("callId", out var callId) && JsonValue.DeepEquals(callId, call["id"]) &&
                    slot.TryGetValue("unoffered", out var flag) && flag is JsonBooleanValue { Value: true });
                var name = ((JsonStringValue)call["name"]).Value;
                var result = unoffered
                    ? ToolResults.HarnessError("tool_unavailable", $"Tool {name} is not available")
                    : ToolResults.HarnessError("aborted", $"Tool {name} was aborted");
                await ToolResults.AppendToolResultAsync(tx, conversationId, call, result, runtime.Now()).ConfigureAwait(false);
            }
            var run = HarnessTasks.RunTaskId(live) == runtime.TaskId.Value ? live.Get("run") : null;
            var answered = Live.AnswerOf(run, CheckpointAnswer(checkpoint));
            await Live.EndRunAsync(tx, live, conversationId, runtime.TaskId, answered is not null
                ? RunSettlement.Done(answered.Reason, answered.Answer, answered.Last, RunCut.Aborted)
                : RunSettlement.Unanswered(RunFailureReason.Aborted)).ConfigureAwait(false);
            return (TaskState?)NextTaskState.Aborted();
        }, context).ConfigureAwait(false);
    }

    // ─── Classification ─────────────────────────────────────────────────────

    /// <summary>The calls <paramref name="callIds"/> of the assistant entry, in the given order (upstream <c>readCalls</c>).</summary>
    private static async Task<List<JsonObjectValue>> ReadCallsAsync(ITaskRuntime runtime, EntryId assistant, IReadOnlyList<string> callIds,
        DurableContext context)
    {
        var entry = await runtime.EntryAsync(Entries.AssistantEntry, assistant, context).ConfigureAwait(false);
        var message = entry?.Model is { Count: > 0 } model ? model[0] as JsonObjectValue : null;
        var calls = message is not null && Str(message, "role") == "assistant" ? ToolCalls(message) : [];
        return [.. callIds.SelectMany(id => calls.Where(call => Str(call, "id") == id).Take(1))];
    }

    /// <summary>A tool task for call <paramref name="callId"/>, owned by the generation; <paramref name="unoffered"/> for a call to a tool its
    /// request did not offer (upstream <c>createToolTask</c>).</summary>
    private static Task<TaskId> CreateToolTaskAsync(ITx tx, ITaskRuntime runtime, EntryId assistant, string callId, bool unoffered)
    {
        var input = new RecordJson.Writer().Add("kind", "model").Add("assistant", assistant.ToJson()).Add("callId", callId);
        if (unoffered) input.Add("unoffered", true);
        return tx.CreateTaskAsync(HarnessTasks.ToolTask, input.Build(), new TaskOptions(TaskOwnership.Task(runtime.TaskId)));
    }

    /// <summary>
    /// Which threshold compaction preparation starts before its request (upstream <c>thresholdCompaction</c>, spec §8.3): <c>blocking</c>
    /// above <c>contextWindow - reserveTokens</c>, <c>background</c> above the background threshold, and only when range selection finds a
    /// cut. The caller starts a background one only while no compaction is listed.
    /// </summary>
    private static string? ThresholdCompaction(ContextView view, TypedEntryDraft? planned, double contextWindow, CompactionPolicy policy)
    {
        if (!policy.Enabled || contextWindow <= 0) return null;
        var tokens = Compaction.EstimateContext(view, (IEnumerable<JsonValue>?)planned?.Model ?? []);
        var blocking = contextWindow - policy.ReserveTokens;
        var background = blocking - policy.BackgroundTokens;
        var over = tokens > blocking ? "blocking" : policy.BackgroundTokens > 0 && tokens > background ? "background" : null;
        if (over is null || Compaction.SelectCut(view, policy.KeepRecentTokens) is null) return null;
        return over;
    }

    /// <summary>
    /// The host stopped while this attempt's request or poll was in flight (<see cref="TaskRecord.Restarts"/>): a failed attempt under
    /// <c>settings.Retry</c> (upstream <c>interrupted</c>, spec §8.3). The committed partial becomes an aborted entry; the next attempt follows
    /// the backoff, a poll's by polling its deferred response again, or, with no retry left, the run ends <c>interrupted</c>.
    /// </summary>
    private static async Task InterruptedAsync(ITaskRuntime runtime, JsonObjectValue checkpoint, DurableContext context)
    {
        var attempt = Attempt(checkpoint);
        var compacted = OptionalTask(checkpoint, "compacted");
        var policy = runtime.Settings.Retry;
        var retry = policy.Enabled && attempt <= policy.MaxRetries;
        var from = runtime.Now();
        var until = retry ? from + PiAiRetry.RetryDelayMs(policy.BaseDelayMs, policy.MaxAgentDelayMs, attempt) : 0;
        var polled = Str(checkpoint, "phase") == "poll" ? checkpoint : null;
        var text = polled is null
            ? $"The host stopped while the model was answering, on attempt {attempt}"
            : $"The host stopped while the deferred answer was fetched, on attempt {attempt}";
        // A run that ends does not leave the provider's job running.
        if (!retry && polled is not null) await CancelDeferredAsync(runtime, polled, context).ConfigureAwait(false);
        await runtime.CommitAsync(async (tx, _) =>
        {
            // Read before the first table write; only a failure uses it.
            var failure = retry ? null : await PrepareFailureAsync(tx, runtime).ConfigureAwait(false);
            var live = await tx.DocAsync(Live.LiveDoc, runtime.ConversationId).ConfigureAwait(false);
            await HarnessTasks.ConvertPartialAsync(tx, live, runtime.ConversationId).ConfigureAwait(false);
            if (failure is null)
            {
                var retryState = JsonValue.Object([
                    KeyValuePair.Create("from", (JsonValue)from),
                    KeyValuePair.Create("at", (JsonValue)until),
                    KeyValuePair.Create("error", (JsonValue)text),
                ]);
                live.Set("generation", new RecordJson.Writer().Number("attempt", attempt).Add("retry", retryState).Build());
                var poll = polled is null ? null : new RecordJson.Writer().Add("model", polled["model"])
                    .Add("thinkingLevel", polled.TryGetValue("thinkingLevel", out var level) ? level : null)
                    .Add("cutoff", polled["cutoff"]).Add("handle", polled["handle"]).Build();
                // PiSharp-only (decision 0011): the request's stream metadata, for the next attempt (see the file header).
                var metadata = polled is null && checkpoint.TryGetValue("streamOptions", out var pinned) && pinned is JsonObjectValue options &&
                    options.TryGetValue("metadata", out var data) && data is JsonObjectValue kept ? kept : null;
                var next = new RecordJson.Writer().Add("phase", "retry").Number("attempt", attempt).Add("compacted", compacted?.ToJson())
                    .Number("until", until).Add("poll", poll).Add("metadata", metadata).Build();
                return (TaskState?)NextTaskState.Sleeping(next, until);
            }
            await EndFailedRunAsync(tx, runtime, live, failure, RunSettlement.Unanswered(RunFailureReason.Interrupted, text)).ConfigureAwait(false);
            return (TaskState?)NextTaskState.Failed(text, Reason("interrupted"));
        }, context).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends a run whose generation was cut off <c>settings.RestartLimit</c> times in a row (upstream <c>endCutOff</c>, spec §5.4). At the
    /// limit it still keeps a committed partial as an aborted entry and cancels a deferred response it polled; past the limit that cleanup
    /// may be what cut it off, so it ends without it.
    /// </summary>
    private static async Task EndCutOffAsync(ITaskRuntime runtime, RunningTask task, DurableContext context)
    {
        var checkpoint = (JsonObjectValue)task.Checkpoint;
        var text = $"The generation was interrupted {Live.CutOffCount(task)} in its {task.Phase} phase";
        var salvage = Live.Salvageable(task, runtime);
        if (salvage && DeferredOf(checkpoint) is { } polled) await CancelDeferredAsync(runtime, polled, context).ConfigureAwait(false);
        await runtime.CommitAsync(async (tx, _) =>
        {
            var failure = await PrepareFailureAsync(tx, runtime).ConfigureAwait(false);
            var live = await tx.DocAsync(Live.LiveDoc, runtime.ConversationId).ConfigureAwait(false);
            if (salvage) await HarnessTasks.ConvertPartialAsync(tx, live, runtime.ConversationId).ConfigureAwait(false);
            await EndFailedRunAsync(tx, runtime, live, failure, RunSettlement.Unanswered(RunFailureReason.RestartLimit, text)).ConfigureAwait(false);
            return (TaskState?)NextTaskState.Failed(text, Reason("restart_limit"));
        }, context).ConfigureAwait(false);
    }

    /// <summary>The deferred response a checkpoint polls, or will poll again after a retry's backoff (upstream <c>deferredOf</c>): an object
    /// with its <c>model</c> and <c>handle</c>.</summary>
    private static JsonObjectValue? DeferredOf(JsonObjectValue checkpoint) => Str(checkpoint, "phase") switch
    {
        "poll" => checkpoint,
        "retry" => checkpoint.TryGetValue("poll", out var poll) && poll is JsonObjectValue deferred ? deferred : null,
        _ => null,
    };

    /// <summary>Cancels a deferred response no attempt will poll again; a failure is reported, never thrown (upstream
    /// <c>cancelDeferred</c>).</summary>
    private static async Task CancelDeferredAsync(ITaskRuntime runtime, JsonObjectValue polled, DurableContext context)
    {
        if (ModelRef.FromJson(polled["model"]) is not { } reference || runtime.Models.GetModel(reference.Provider, reference.ModelId) is not { } model)
            return;
        try
        {
            await runtime.Models.CancelDeferredAsync(model, new DurableDeferredHandle((JsonObjectValue)polled["handle"]),
                new DurableRequestOptions { Telemetry = context.Telemetry }, runtime.Signal).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            runtime.Report(error, ReportFrom.Host(HostCallback.Models));
        }
    }

    /// <summary>Settles the run's inputs <c>unanswered</c> with <c>model_error</c> and fails with <paramref name="text"/> (upstream
    /// <c>failModelError</c>).</summary>
    private static Task FailModelErrorAsync(ITaskRuntime runtime, string text, DurableContext context) =>
        runtime.CommitAsync(async (tx, _) =>
        {
            var failure = await PrepareFailureAsync(tx, runtime).ConfigureAwait(false);
            var live = await tx.DocAsync(Live.LiveDoc, runtime.ConversationId).ConfigureAwait(false);
            await EndFailedRunAsync(tx, runtime, live, failure, RunSettlement.Unanswered(RunFailureReason.ModelError, text)).ConfigureAwait(false);
            return (TaskState?)NextTaskState.Failed(text, Reason("model_error"));
        }, context);

    /// <summary>Settles the run's inputs <c>unanswered</c> with <c>no_model</c> and fails (upstream <c>failNoModel</c>); the run's failure
    /// names the missing model, and the settlement stays without a detail.</summary>
    private static Task FailNoModelAsync(ITaskRuntime runtime, ModelRef? reference, DurableContext context)
    {
        var message = reference is null ? "No model is configured" : $"Model {reference.Provider}/{reference.ModelId} is not available";
        return runtime.CommitAsync(async (tx, _) =>
        {
            var failure = await PrepareFailureAsync(tx, runtime).ConfigureAwait(false);
            var live = await tx.DocAsync(Live.LiveDoc, runtime.ConversationId).ConfigureAwait(false);
            await EndFailedRunAsync(tx, runtime, live, failure,
                RunSettlement.Unanswered(RunFailureReason.NoModel, message, SubmissionSettlement.Unanswered("no_model"))).ConfigureAwait(false);
            return (TaskState?)NextTaskState.Failed(message, Reason("no_model"));
        }, context);
    }

    /// <summary>Ends the run without a request: its context has nothing the model would answer (upstream <c>failNothingToAnswer</c>).</summary>
    private static Task FailNothingToAnswerAsync(ITaskRuntime runtime, DurableContext context)
    {
        const string message = "The conversation has nothing to answer";
        return runtime.CommitAsync(async (tx, _) =>
        {
            var failure = await PrepareFailureAsync(tx, runtime).ConfigureAwait(false);
            var live = await tx.DocAsync(Live.LiveDoc, runtime.ConversationId).ConfigureAwait(false);
            await EndFailedRunAsync(tx, runtime, live, failure, RunSettlement.Unanswered(RunFailureReason.NothingToAnswer)).ConfigureAwait(false);
            return (TaskState?)NextTaskState.Failed(message, Reason("nothing_to_answer"));
        }, context);
    }

    /// <summary>A model message's <c>role</c>, or null.</summary>
    private static string? RoleOf(JsonValue? message) =>
        message is JsonObjectValue value && value.TryGetValue("role", out var role) && role is JsonStringValue text ? text.Value : null;

    /// <summary>What a failed run's end needs from the table, read before the commit's first table write (upstream <c>Failure</c>).</summary>
    private sealed record Failure(AfterFailedRun Policy, Inbox.Boundary? Boundary);

    /// <summary>Reads <c>settings.afterFailedRun</c>, and for <c>continue</c> prepares the final boundary (upstream
    /// <c>prepareFailure</c>).</summary>
    private static async Task<Failure> PrepareFailureAsync(ITx tx, ITaskRuntime runtime)
    {
        var settings = runtime.Settings;
        var policy = settings.AfterFailedRun;
        if (policy != AfterFailedRun.Continue) return new Failure(policy, null);
        return new Failure(policy, await Inbox.PrepareBoundaryAsync(tx, runtime.ConversationId, settings).ConfigureAwait(false));
    }

    /// <summary>
    /// Ends a failed run as <paramref name="end"/> says, and does with the inputs queued behind it what <c>settings.afterFailedRun</c> says
    /// (upstream <c>endFailedRun</c>, spec §6): keep them, start the next run with them, or withdraw them. A withdrawal leaves queued writes
    /// for later placement. A run <c>continue</c> starts here keeps the failure, which a later run start removes.
    /// </summary>
    private static async Task EndFailedRunAsync(ITx tx, ITaskRuntime runtime, DraftObject live, Failure failure, RunSettlement end)
    {
        var conversationId = runtime.ConversationId;
        await Live.EndRunAsync(tx, live, conversationId, runtime.TaskId, end).ConfigureAwait(false);
        if (failure.Policy == AfterFailedRun.Withdraw) await Inbox.WithdrawQueuedInputsAsync(tx, conversationId, "run_failed").ConfigureAwait(false);
        if (failure.Boundary is not { } boundary) return;
        var (users, first, _) = await Inbox.ApplyBoundaryAsync(tx, boundary, true, runtime.Now()).ConfigureAwait(false);
        if (!users.IsEmpty) await HarnessTasks.StartRunAsync(tx, conversationId, live, users, first, keepFailure: true).ConfigureAwait(false);
    }

}
