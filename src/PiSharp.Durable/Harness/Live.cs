// Pi fb0fe823539f6d04850f6e34748c01f01f212e1f (MIT): packages/durable/src/harness/live.ts (LiveDoc, endRun, compaction statuses and
// failures, tool slot lookup, finishing and nested slot removal, and settleSchedulerOutcome, the cleanup the scheduler runs for faulted and
// orphaned outcomes). The state is upstream's JSON: {run?: {taskId, inputs, turns, first?, afterRun?: {tasks?}}, generation?: {attempt, message?, retry?, deferred?},
// tools?: ToolSlot[], nestedTools?: NestedToolSlot[], compactions?: [...], compactionFailure?: {taskId, trigger, error}, runFailure?:
// {taskId, inputs, reason, detail?, first?}}. A ToolSlot is
// {callId, name, taskId?, unoffered?, status, output?, droppedBytes?, droppedLines?, details?, diagnostics?, entry?}; a NestedToolSlot is {callId,
// parentCallId, parentTaskId, name, taskId, arguments, status, output?, ..., summary?: {isError, durationMs?, usage?, error?}}.
// Upstream's run writers startRun and handOver live in generation.ts, as HarnessTasks.StartRunAsync and HandOver do in Generation.cs.
// Pi v1.5.0 sync (area deferred-commits, 6c2fd73b0): ProgressCommit (upstream PROGRESS_COMMIT), the deferred commit of streamed progress.
// Pi v1.5.0 sync (area run-failure, f3255de76): pi.live.runFailure (RunFailure, RunFailureReason), which EndRun sets for a run that ends
// without an answer (RunEnd) and the next HarnessTasks.StartRunAsync removes unless it keeps it; the scheduler's orphaned outcome ends its
// run as orphaned with the orphan reason as detail, its inputs still settled with that reason. pi.live stays at version 1, as at
// f3255de76: runFailure is an optional field. RunFailureReason declares every v1.5.0 value: this area produces model_error, no_model,
// aborted, reset, faulted and orphaned, and areas restarts (interrupted, restart_limit), admission (nothing_to_answer) and live-turns
// (turn_limit) the others.
// Pi v1.5.0 sync (area restarts, b3a29f111): LimitsRestarts (upstream LIMITS_RESTARTS), the built-in kinds that end themselves once cut off
// settings.restartLimit times, and the helpers their phases read (cutOffTooOften, salvageable, cutOffCount). The scheduler faults only an
// abort handler of theirs for the limit, with detail {reason: "restart_limit"}: SettleSchedulerOutcomeAsync then ends its run aborted with
// the limit as detail and without converting the partial, and removes a compaction's status without recording a failure.
// Pi v1.5.0 sync (area admission, fb524dd2e): the Harness produces nothing_to_answer, a continue's run on a context with nothing to answer
// (Generation.cs).
// Pi v1.5.0 sync (area tool-tasks, 1c6928b30): a ToolSlot's taskId is absent only for a call not started yet (a sequential round's
// pending); a call its request did not offer starts pending with its task, flagged unoffered: true, instead of done with the entry
// generation wrote. ToolSlotOf finds a slot in a snapshot, which a tool task's results rebuilt from the slot read before their commit.
// Pi v1.5.0 sync (area live-turns, 5f312dac4, f6a9db1d8, 018fdcf43): pi.live is version 3. A compaction status and pi.live.compactionFailure
// name what started the compaction trigger (version 2; a run failure's reason is why it failed), and pi.live.run carries turns, the run's
// tool rounds so far, which AgentState.maxTurns bounds (version 3; HarnessTasks.StartRunAsync writes 0, the tool round adds one). The
// migrate (MigrateLive) renames a version 1 value's reason to trigger and gives a run without turns a count of 0, in memory; the next
// commit stores version 3, which PiSharp before the Pi v1.5.0 sync cannot read. The Harness produces turn_limit (Generation.cs). LiveRun's
// first and afterRun (7e15f9601) are area run-end's.
// Pi v1.5.0 sync (area run-end, 7e15f9601): pi.live.run.first, where the run's history starts (upstream LiveRun.first), and run.afterRun,
// present once the run answered and its generation waits for the tasks afterRun hooks asked for ({tasks?}, listed once created); EndRun
// records no failure and settles nothing for such a run however it ends (its inputs settled done when it answered), and copies run.first
// into runFailure.first. Both are optional fields of version 3, as upstream adds them without a version bump. Upstream's LiveRun and
// LiveState types are this JSON shape; C# reads pi.live as JSON, so neither is a C# type.
// Pi v1.6.0 sync (faac585884ae2c013a6b1400f3e9e77f10b34bac): a slot's status may be `sleeping` or `waiting` while its call is parked,
// holding no output (ClearOutput keeps its details and diagnostics); pi.live.run.yield {answer, tasks}, present while the tasks an
// onYield hook asked for decide whether the answer stands, so a scheduler outcome ends such a run done with that answer.
using System.Collections.Immutable;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Chord.Delta;
using PiSharp.Durable.Internal;

namespace PiSharp.Durable;

/// <summary>The built-in live conversation state (upstream <c>live.ts</c>).</summary>
public static class Live
{
    /// <summary>Built-in task kinds that can own <c>pi.live.run</c>.</summary>
    private static readonly HashSet<string> RunTaskKinds = new(StringComparer.Ordinal) { "pi.generation" };
    private const string ToolTaskKind = "pi.tool";
    private const string CompactionTaskKind = "pi.compaction";

    /// <summary>Built-in task kinds that end themselves once cut off <see cref="Settings.RestartLimit"/> times (<see cref="TaskRecord.Restarts"/>);
    /// the scheduler faults a task of any other kind instead (upstream <c>LIMITS_RESTARTS</c>, spec §5.4).</summary>
    internal static IReadOnlySet<string> LimitsRestarts { get; } =
        new HashSet<string>([.. RunTaskKinds, ToolTaskKind, CompactionTaskKind], StringComparer.Ordinal);

    /// <summary>Whether <paramref name="task"/> was cut off <see cref="Settings.RestartLimit"/> times in a row, so its phase ends it instead of
    /// running (upstream <c>cutOffTooOften</c>). The settings are read only for a task that was cut off at all, so the normal path resolves
    /// nothing more.</summary>
    internal static bool CutOffTooOften(RunningTask task, ITaskRuntime runtime) =>
        task.Restarts is { } restarts && restarts >= runtime.Settings.RestartLimit;

    /// <summary>Whether a task at the limit may still do the cleanup it does when it ends, such as converting a partial: only at the limit.
    /// Past it, that cleanup may be what cut the task off, so the task ends without it (upstream <c>salvageable</c>).</summary>
    internal static bool Salvageable(RunningTask task, ITaskRuntime runtime) => (task.Restarts ?? 0) <= runtime.Settings.RestartLimit;

    /// <summary>How often a task was cut off, for a message: "once", or "3 times in a row" (upstream <c>cutOffCount</c>).</summary>
    internal static string CutOffCount(RunningTask task) => task.Restarts is 1 ? "once" : $"{task.Restarts ?? 0} times in a row";

    /// <summary>
    /// Built-in live conversation state: run control and presentation of the current generation and tool round (upstream <c>LiveDoc</c>),
    /// version 4. A complete base is stored whenever nothing runs (spec §8.2): no generation and no running tool slot. An older value
    /// migrates when it is read (<see cref="MigrateLive"/>), and the next commit stores it at version 4.
    /// </summary>
    public static ConversationDocToken LiveDoc { get; } = Documents.DefineConversationDoc("pi.live", 4, DocumentFork.Initial,
        () => JsonObjectValue.Empty,
        checkpointWhen: (value, _, _) => !value.ContainsKey("generation") && !AnyRunning(value, "tools") && !AnyRunning(value, "nestedTools"),
        migrate: MigrateLive);

    /// <summary>
    /// The migrate of <see cref="LiveDoc"/> (upstream <c>LiveDoc.migrate</c>). Version 1 named a compaction's trigger <c>reason</c>, in
    /// <c>compactions</c> and <c>compactionFailure</c>. Versions 1 and 2 (as builds before <c>run.turns</c> stored it) may lack
    /// <c>run.turns</c>: a run in flight across the upgrade counts its turns from 0. Versions 1 to 3 stored a retry backoff without its
    /// start <c>from</c>: a pending one gets <c>from = at</c>. Keys keep their positions, as upstream's object spread keeps them.
    /// </summary>
    private static JsonObjectValue MigrateLive(JsonObjectValue value, int fromVersion)
    {
        var live = value;
        if (value.TryGetValue("run", out var run) && run is JsonObjectValue fields)
            live = live.SetItem("run", fields.SetItem("turns", fields.TryGetValue("turns", out var turns) && turns is JsonNumberValue ? turns : 0));
        if (value.TryGetValue("generation", out var generation) && generation is JsonObjectValue genFields)
            live = live.SetItem("generation", StartRetry(genFields));
        if (value.TryGetValue("compactions", out var compactions) && compactions is JsonArrayValue statuses)
            live = live.SetItem("compactions", JsonValue.Array(statuses.Select(status => status is JsonObjectValue item ? StartRetry(RenameReason(item)) : status)));
        if (value.TryGetValue("compactionFailure", out var failure) && failure is JsonObjectValue recorded)
            live = live.SetItem("compactionFailure", RenameReason(recorded));
        return live;
    }

    /// <summary>A generation or compaction status whose pending retry, stored before version 4, gets <c>from = at</c> (upstream <c>startRetry</c>).</summary>
    private static JsonObjectValue StartRetry(JsonObjectValue value)
    {
        if (!value.TryGetValue("retry", out var retryValue) || retryValue is not JsonObjectValue retry) return value;
        if (retry.ContainsKey("from")) return value;
        var updated = retry.TryGetValue("at", out var at)
            ? JsonObjectValue.From([KeyValuePair.Create("from", at), .. retry])
            : retry;
        return value.SetItem("retry", updated);
    }

    /// <summary>A copy of a version 1 compaction status or failure with <c>reason</c> renamed <c>trigger</c>, its keys in their order
    /// (upstream <c>renameReason</c>).</summary>
    private static JsonObjectValue RenameReason(JsonObjectValue value) => !value.ContainsKey("reason") ? value
        : JsonObjectValue.From(value.Select(field => KeyValuePair.Create(field.Key == "reason" ? "trigger" : field.Key, field.Value)));

    /// <summary>
    /// How the progress throttles commit a partial answer and running tool output into <c>pi.live</c> (upstream <c>PROGRESS_COMMIT</c>):
    /// deferred, so Storage gets them together, at the next commit that reads or writes <c>pi.live</c> or after
    /// <see cref="ProgressPolicy.PersistWithinMs"/>. Every commit that consumes or clears streamed fields reads <c>pi.live</c>, so it stores
    /// them with its own changes (spec §8.2).
    /// </summary>
    internal static CommitOptions ProgressCommit { get; } = new(CommitPersistence.Deferred());

    private static bool AnyRunning(JsonObjectValue live, string key) =>
        live.TryGetValue(key, out var listed) && listed is JsonArrayValue slots &&
        slots.Any(slot => slot is JsonObjectValue item && item.TryGetValue("status", out var status) && status is JsonStringValue { Value: "running" });

    /// <summary>
    /// Ends the run owned by <paramref name="taskId"/> in <paramref name="conversationId"/>: settles each of its inputs, removes <c>run</c>,
    /// without an answer records <c>runFailure</c>, and notes its <see cref="RunEnd"/> for <see cref="GenerationHooks.OnRunEnd"/> hooks
    /// (upstream <c>endRun</c>). Always removes <c>generation</c>, <c>tools</c> and <c>nestedTools</c>, whose presentation belongs to the ending run.
    /// </summary>
    public static async Task EndRunAsync(ITx tx, DraftObject live, ConversationId conversationId, TaskId taskId, RunSettlement end)
    {
        ArgumentNullException.ThrowIfNull(end);
        RunEnd? ended = null;
        if (RunTaskId(live) == taskId.Value)
        {
            var run = (JsonObjectValue)live.Get("run")!;
            ended = await SettleRunAsync(tx, live, run, conversationId, taskId, end).ConfigureAwait(false);
            live.Delete("run");
        }
        live.Delete("generation");
        live.Delete("tools");
        live.Delete("nestedTools");
        if (ended is not null) await RunEnds.NoteRunEndAsync(tx, conversationId, ended).ConfigureAwait(false);
    }

    private static async Task<RunEnd> SettleRunAsync(ITx tx, DraftObject live, JsonObjectValue run, ConversationId conversationId, TaskId taskId,
        RunSettlement end)
    {
        var inputs = ((JsonArrayValue)run["inputs"]).Select(id => new SubmissionId(Id(id))).ToImmutableArray();
        EntryId? first = run.TryGetValue("first", out var start) && start is JsonNumberValue ? new EntryId(Id(start)) : null;
        if (end.Answer is { } answer)
        {
            foreach (var id in inputs) tx.SettleSubmission(id, SubmissionSettlement.Done(answer));
            return new AnsweredRunEnd
            {
                TaskId = taskId,
                Reason = end.AnswerReason,
                First = first ?? answer,
                Answer = answer,
                Last = end.AnswerLast ?? answer,
                Cut = end.Cut,
            };
        }
        var reason = end.Reason!.Value;
        var settlement = end.Settlement ?? SubmissionSettlement.Unanswered(RunFailure.ReasonName(reason),
            end.Detail is { } detail ? JsonValue.String(detail) : null);
        foreach (var id in inputs) tx.SettleSubmission(id, settlement);
        live.Set("runFailure", new RunFailure(taskId, inputs, reason, end.Detail, first).ToJson());
        var last = end.Last ?? await RunEnds.ConversationTailAsync(tx, conversationId).ConfigureAwait(false);
        return new UnansweredRunEnd
        {
            TaskId = taskId,
            Reason = reason,
            Detail = end.Detail,
            First = first,
            Last = last,
        };
    }

    /// <summary>How a run that answered before its end (held for <c>afterRun</c> or yielding to <c>onYield</c>) answered (upstream
    /// <c>answerOf</c>).</summary>
    internal static GenerationPhases.Answered? AnswerOf(JsonValue? runValue, GenerationPhases.Answered? fallback)
    {
        if (runValue is JsonObjectValue run)
        {
            if (run.TryGetValue("yield", out var yielded) && yielded is JsonObjectValue held &&
                held.TryGetValue("answer", out var answered) && answered is JsonNumberValue answer)
                return GenerationPhases.PlainAnswer(new EntryId((long)answer.Value));
            if (run.TryGetValue("afterRun", out var afterRun) && afterRun is JsonObjectValue after &&
                after.TryGetValue("summary", out var summary))
                return GenerationPhases.Answered.FromRunSummary(RunSummary.FromJson(summary));
        }
        return fallback;
    }

    /// <summary><c>runFailure</c> of a <c>pi.live</c> value: why its conversation's newest run ended without an answer; null when no run ended
    /// so, or a later one started.</summary>
    public static RunFailure? RunFailureOf(JsonObjectValue? live) =>
        live is not null && live.TryGetValue("runFailure", out var failure) ? RunFailure.FromJson(failure) : null;

    /// <summary>Adds the status <c>{taskId, trigger, blocking, attempt, retry?}</c> of a compaction task created in this commit; statuses stay
    /// in task ID order (upstream <c>addCompactionStatus</c>).</summary>
    public static void AddCompactionStatus(DraftObject live, JsonObjectValue status)
    {
        if (!live.ContainsKey("compactions")) live.Set("compactions", JsonArrayValue.Empty);
        live.GetArray("compactions").Add(status);
    }

    /// <summary>The status of compaction task <paramref name="taskId"/>, if listed (upstream <c>compactionStatus</c>).</summary>
    public static DraftObject? CompactionStatus(DraftObject live, TaskId taskId)
    {
        if (!live.ContainsKey("compactions")) return null;
        var statuses = live.GetArray("compactions");
        var index = IndexOf(statuses, "taskId", taskId.Value);
        return index < 0 ? null : statuses.GetObject(index);
    }

    /// <summary>Removes the status of compaction task <paramref name="taskId"/>, and the list once empty (upstream
    /// <c>removeCompactionStatus</c>).</summary>
    public static void RemoveCompactionStatus(DraftObject live, TaskId taskId)
    {
        if (!live.ContainsKey("compactions")) return;
        var statuses = live.GetArray("compactions");
        var index = IndexOf(statuses, "taskId", taskId.Value);
        if (index >= 0) statuses.RemoveAt(index);
        if (statuses.Count == 0) live.Delete("compactions");
    }

    /// <summary>
    /// Removes the status of compaction task <paramref name="taskId"/> and records that it failed with <paramref name="error"/> as
    /// <c>pi.live.compactionFailure</c> <c>{taskId, trigger, error}</c>, the newest failure since a compaction last produced a summary (upstream
    /// <c>failCompactionStatus</c>).
    /// </summary>
    public static void FailCompactionStatus(DraftObject live, TaskId taskId, string error)
    {
        if (CompactionStatus(live, taskId) is { } status)
            live.Set("compactionFailure", JsonValue.Object([
                KeyValuePair.Create("taskId", status.Get("taskId")!),
                KeyValuePair.Create("trigger", status.Get("trigger")!),
                KeyValuePair.Create("error", (JsonValue)error),
            ]));
        RemoveCompactionStatus(live, taskId);
    }

    /// <summary>
    /// The slot of tool task <paramref name="taskId"/>, model-issued or nested, if <c>pi.live</c> still lists it (upstream <c>toolSlot</c>).
    /// Nested slots are found by binary search: a tool may make thousands of nested calls, each of which looks up its slot in several commits.
    /// Their task IDs ascend: each slot is appended in the commit that creates its task, task IDs ascend in commit order, and removal keeps
    /// the order.
    /// </summary>
    public static DraftObject? ToolSlot(DraftObject live, TaskId taskId) => ToolSlot(live, taskId, out _);

    internal static DraftObject? ToolSlot(DraftObject live, TaskId taskId, out bool nestedSlot)
    {
        nestedSlot = false;
        if (live.ContainsKey("tools") && live.Get("tools") is JsonArrayValue)
        {
            var slots = live.GetArray("tools");
            var index = IndexOf(slots, "taskId", taskId.Value);
            if (index >= 0) return slots.GetObject(index);
        }
        if (!live.ContainsKey("nestedTools") || live.Get("nestedTools") is not JsonArrayValue) return null;
        var nested = live.GetArray("nestedTools");
        var low = 0;
        var high = nested.Count - 1;
        while (low <= high)
        {
            var middle = (int)((uint)(low + high) >> 1);
            var candidate = Id(((JsonObjectValue)nested.Get(middle))["taskId"]);
            if (candidate == taskId.Value)
            {
                nestedSlot = true;
                return nested.GetObject(middle);
            }
            if (candidate < taskId.Value) low = middle + 1;
            else high = middle - 1;
        }
        return null;
    }

    /// <summary>The slot of tool task <paramref name="taskId"/> in a <c>pi.live</c> value read outside a commit, as <see cref="ToolSlot"/> finds
    /// it in a draft (upstream <c>toolSlot</c> over a snapshot).</summary>
    internal static JsonObjectValue? ToolSlotOf(JsonObjectValue live, TaskId taskId)
    {
        if (live.TryGetValue("tools", out var tools) && tools is JsonArrayValue slots)
            foreach (var slot in slots.OfType<JsonObjectValue>())
                if (slot.TryGetValue("taskId", out var id) && id is JsonNumberValue number && (long)number.Value == taskId.Value) return slot;
        if (!live.TryGetValue("nestedTools", out var listed) || listed is not JsonArrayValue nested) return null;
        var low = 0;
        var high = nested.Count - 1;
        while (low <= high)
        {
            var middle = (int)((uint)(low + high) >> 1);
            var candidate = (JsonObjectValue)nested[middle];
            var id = Id(candidate["taskId"]);
            if (id == taskId.Value) return candidate;
            if (id < taskId.Value) low = middle + 1;
            else high = middle - 1;
        }
        return null;
    }

    /// <summary>Marks a slot done and clears its running output (upstream <c>finishSlot</c>); the caller sets a model-issued call's result
    /// <c>entry</c>, or a nested call's <c>summary</c>. Neither is set when the task faulted or was orphaned.</summary>
    public static void FinishSlot(DraftObject slot)
    {
        slot.Set("status", "done");
        ClearProgress(slot);
    }

    /// <summary>Removes the nested slots below tool task <paramref name="taskId"/>, transitively, and the list once empty (upstream
    /// <c>removeNestedSlots</c>); the list holds parents before their children.</summary>
    public static void RemoveNestedSlots(DraftObject live, TaskId taskId)
    {
        if (!live.ContainsKey("nestedTools") || live.Get("nestedTools") is not JsonArrayValue) return;
        var nested = live.GetArray("nestedTools");
        var removed = new HashSet<long> { taskId.Value };
        var values = (JsonArrayValue)nested.ToValue();
        foreach (var slot in values.Cast<JsonObjectValue>())
            if (removed.Contains(Id(slot["parentTaskId"]))) removed.Add(Id(slot["taskId"]));
        for (var index = values.Count - 1; index >= 0; index--)
            if (removed.Contains(Id(((JsonObjectValue)values[index])["parentTaskId"]))) nested.RemoveAt(index);
        if (nested.Count == 0) live.Delete("nestedTools");
    }

    /// <summary>Removes what a tool published while running; its result entry or a rerun replaces it (upstream <c>clearProgress</c>).</summary>
    public static void ClearProgress(DraftObject slot)
    {
        ClearOutput(slot);
        slot.Delete("details");
        slot.Delete("diagnostics");
    }

    /// <summary>Removes a slot's running output only: a parked call, and its next run, keep its details and diagnostics (upstream
    /// <c>clearOutput</c>).</summary>
    public static void ClearOutput(DraftObject slot)
    {
        foreach (var key in new[] { "output", "droppedBytes", "droppedLines" }) slot.Delete(key);
    }

    /// <summary>
    /// Harness cleanup for a terminal outcome the scheduler writes itself, <c>faulted</c> or <c>orphaned</c> (upstream
    /// <c>settleSchedulerOutcome</c>). A run task ends its run; a tool task's slot is marked done without an entry, and context derivation
    /// synthesizes the missing result, and the nested slots below it are removed; a compaction task's status is removed and its failure
    /// recorded. Other kinds are ignored, so it never
    /// creates <c>pi.live</c>
    /// elsewhere. A committed generation partial becomes an aborted assistant entry, as in the generation abort handler; the scheduler's
    /// commit has no task scope, so that entry has no <c>byTaskId</c>. Only an abort handler is faulted for the restart limit here (the
    /// built-in phases end themselves): the task was aborted, and keeps that meaning. Its run ends <c>aborted</c>, with the limit as detail
    /// and without the partial (converting it may be what died), and an aborted compaction is no failure.
    /// </summary>
    internal static async Task SettleSchedulerOutcomeAsync(ITx tx, TaskRecord record, TaskOutcome outcome)
    {
        if (record.Kind == ToolTaskKind)
        {
            var slots = await tx.DocAsync(LiveDoc, record.ConversationId).ConfigureAwait(false);
            if (ToolSlot(slots, record.Id) is { } slot) FinishSlot(slot);
            RemoveNestedSlots(slots, record.Id);
            return;
        }
        var cutOff = outcome is FaultedTaskOutcome { Error.Detail: JsonObjectValue detail } && detail.TryGetValue("reason", out var reason) &&
            reason is JsonStringValue { Value: "restart_limit" };
        if (record.Kind == CompactionTaskKind)
        {
            var error = outcome switch
            {
                FaultedTaskOutcome faulted => faulted.Error.Message,
                OrphanedTaskOutcome orphaned => orphaned.Reason,
                _ => throw new ArgumentException($"The scheduler settles faulted and orphaned outcomes, not {outcome.Status}"),
            };
            var compactions = await tx.DocAsync(LiveDoc, record.ConversationId).ConfigureAwait(false);
            if (cutOff) RemoveCompactionStatus(compactions, record.Id);
            else FailCompactionStatus(compactions, record.Id, error);
            return;
        }
        if (!RunTaskKinds.Contains(record.Kind)) return;
        var conversationId = record.ConversationId;
        var live = await tx.DocAsync(LiveDoc, conversationId).ConfigureAwait(false);
        if (RunTaskId(live) != record.Id.Value) return;
        // The run answered and waited for its onYield or afterRun tasks: it ends with its answer, without a failure.
        var checkpoint = (record.State as LiveTaskState)?.Checkpoint as JsonObjectValue;
        var answered = AnswerOf(live.Get("run"), checkpoint is null ? null : GenerationPhases.CheckpointAnswer(checkpoint));
        if (answered is not null)
        {
            var cut = outcome is OrphanedTaskOutcome ? RunCut.Orphaned : cutOff ? RunCut.Aborted : RunCut.Faulted;
            await EndRunAsync(tx, live, conversationId, record.Id,
                RunSettlement.Done(answered.Reason, answered.Answer, answered.Last, cut)).ConfigureAwait(false);
            return;
        }
        // Cut off, the abort handler may have died converting the partial: the run ends without it.
        if (!cutOff) await HarnessTasks.ConvertPartialAsync(tx, live, conversationId).ConfigureAwait(false);
        await EndRunAsync(tx, live, conversationId, record.Id, outcome switch
        {
            FaultedTaskOutcome faulted => RunSettlement.Unanswered(cutOff ? RunFailureReason.Aborted : RunFailureReason.Faulted, faulted.Error.Message),
            // The run fails as orphaned, with why as its detail; its inputs keep the orphan reason as their settlement.
            OrphanedTaskOutcome orphaned => RunSettlement.Unanswered(RunFailureReason.Orphaned, orphaned.Reason, SubmissionSettlement.Unanswered(orphaned.Reason)),
            _ => throw new ArgumentException($"The scheduler settles faulted and orphaned outcomes, not {outcome.Status}"),
        }).ConfigureAwait(false);
    }

    private static long? RunTaskId(DraftObject live) =>
        live.ContainsKey("run") && live.Get("run") is JsonObjectValue run && run.TryGetValue("taskId", out var id) && id is JsonNumberValue number
            ? (long)number.Value : null;

    private static int IndexOf(DraftArray items, string key, long id)
    {
        for (var index = 0; index < items.Count; index++)
            if (items.Get(index) is JsonObjectValue item && item.TryGetValue(key, out var value) && value is JsonNumberValue number && number.Value == id)
                return index;
        return -1;
    }

    private static long Id(JsonValue value) => (long)((JsonNumberValue)value).Value;
}

/// <summary>
/// Why a run ended without an answer (upstream <c>RunFailureReason</c>; <see cref="RunFailure.ReasonName"/> is the persisted spelling).
/// Every Pi v1.5.0 value is declared, and the Harness produces each.
/// </summary>
public enum RunFailureReason
{
    /// <summary><c>model_error</c>: the model's response failed, after any retries, or the compaction a request needed failed.</summary>
    ModelError,
    /// <summary><c>no_model</c>: no model is configured, or the configured one is not available.</summary>
    NoModel,
    /// <summary><c>aborted</c>: the run was aborted (<c>IConversation.AbortAsync</c>, <c>IHarness.AbortTaskAsync</c>).</summary>
    Aborted,
    /// <summary><c>reset</c>: a queued reset started a new context at the post-tools boundary, before an answer (a tool's handoff continues
    /// the run).</summary>
    Reset,
    /// <summary><c>faulted</c>: the run's task threw where it cannot recover, or storage rejected its commit.</summary>
    Faulted,
    /// <summary><c>orphaned</c>: the run's task was aborted while no registered definition could take it.</summary>
    Orphaned,
    /// <summary><c>interrupted</c>: the host stopped while the model was answering, more often than <c>settings.retry</c> retries.</summary>
    Interrupted,
    /// <summary><c>restart_limit</c>: the run's generation was cut off <c>settings.restartLimit</c> times in a row.</summary>
    RestartLimit,
    /// <summary><c>nothing_to_answer</c>: the context did not end in a user message or tool results (empty, or ending in an answer), so no
    /// request was sent.</summary>
    NothingToAnswer,
    /// <summary><c>turn_limit</c>: a tool round reached the conversation's <c>maxTurns</c> (<see cref="Agent.MaxTurns"/>); a continue resumes on
    /// its results.</summary>
    TurnLimit,
}

/// <summary>
/// The newest run that ended without an answer (upstream <c>RunFailure</c>, spec §8.2): <c>pi.live.runFailure</c>, <c>{taskId, inputs,
/// reason, detail?, first?}</c>. Set in the commit that ends the run; removed when a later commit starts a run. A run started in the same commit,
/// by <c>afterFailedRun: continue</c> or after a reset, keeps it.
/// </summary>
/// <param name="TaskId">The task that ended the run: the run's task at its end.</param>
/// <param name="Inputs">The run's inputs, settled <c>unanswered</c>.</param>
/// <param name="Reason">Why the run ended without an answer.</param>
/// <param name="Detail"><c>model_error</c>: the error text; <c>no_model</c>: which model is missing; <c>faulted</c>: the error message;
/// <c>orphaned</c>: why the task could not run (<c>missing_task</c>, <c>task_too_old</c>, <c>migration_failed</c>); <c>interrupted</c> and
/// <c>restart_limit</c>: what was cut off, and how often; <c>turn_limit</c>: the tool rounds the run took, <c>"1 turn"</c> or
/// <c>"N turns"</c>.</param>
/// <param name="First">The failed run's <c>run.first</c>, so a continue's <c>afterRun</c> hooks see its history too; null for a run that
/// recorded none.</param>
public sealed record RunFailure(TaskId TaskId, ImmutableArray<SubmissionId> Inputs, RunFailureReason Reason, string? Detail = null,
    EntryId? First = null)
{
    /// <summary>The persisted spelling of <paramref name="reason"/> (<c>model_error</c>, <c>no_model</c>, ...).</summary>
    public static string ReasonName(RunFailureReason reason) => reason switch
    {
        RunFailureReason.ModelError => "model_error",
        RunFailureReason.NoModel => "no_model",
        RunFailureReason.Aborted => "aborted",
        RunFailureReason.Reset => "reset",
        RunFailureReason.Faulted => "faulted",
        RunFailureReason.Orphaned => "orphaned",
        RunFailureReason.Interrupted => "interrupted",
        RunFailureReason.RestartLimit => "restart_limit",
        RunFailureReason.NothingToAnswer => "nothing_to_answer",
        RunFailureReason.TurnLimit => "turn_limit",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "Invalid RunFailureReason"),
    };

    /// <summary>The reason persisted as <paramref name="text"/>.</summary>
    public static bool TryParseReason(string text, out RunFailureReason reason)
    {
        foreach (var candidate in Enum.GetValues<RunFailureReason>())
            if (string.Equals(ReasonName(candidate), text, StringComparison.Ordinal)) { reason = candidate; return true; }
        reason = default;
        return false;
    }

    /// <summary>Upstream's JSON, in its key order: <c>{taskId, inputs, reason, detail?, first?}</c>.</summary>
    public JsonObjectValue ToJson() => new RecordJson.Writer()
        .Add("taskId", TaskId.ToJson())
        .Add("inputs", JsonValue.Array(Inputs.Select(id => (JsonValue)id.ToJson())))
        .Add("reason", ReasonName(Reason))
        .Add("detail", Detail)
        .Add("first", First?.ToJson())
        .Build();

    /// <summary>Reads <see cref="ToJson"/>; fields it does not know (a later version's) are ignored.</summary>
    public static RunFailure FromJson(JsonValue json)
    {
        const string what = "pi.live.runFailure";
        var value = RecordJson.Object(json, what);
        var text = RecordJson.String(value, "reason", what);
        if (!TryParseReason(text, out var reason)) throw RecordJson.Invalid(what, $"unknown reason \"{text}\"");
        var inputs = RecordJson.Array(RecordJson.Required(value, "inputs", what), "inputs", what);
        return new RunFailure(RecordJson.Id<TaskId>(value, "taskId", what),
            [.. inputs.Select(id => SubmissionId.FromNumber(RecordJson.Integer(id, "inputs", what)))], reason,
            RecordJson.OptionalString(value, "detail", what), RecordJson.OptionalId<EntryId>(value, "first", what));
    }

    /// <inheritdoc/>
    public bool Equals(RunFailure? other) => other is not null && JsonValue.DeepEquals(ToJson(), other.ToJson());

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(TaskId, Reason, Detail, First);
}

/// <summary>
/// How a run ends (upstream <c>RunSettlement</c>): with an answer (<see cref="Done"/>), settling its inputs <c>done</c>, or without one
/// (<see cref="Unanswered"/>), settling them <c>unanswered</c> and recording why in <c>pi.live.runFailure</c>.
/// </summary>
public sealed class RunSettlement
{
    private RunSettlement(EntryId? answer, RunSummaryReason answerReason, EntryId? answerLast, RunCut? cut,
        RunFailureReason? reason, string? detail, SubmissionSettlement? settlement, EntryId? last)
    {
        Answer = answer; AnswerReason = answerReason; AnswerLast = answerLast; Cut = cut;
        Reason = reason; Detail = detail; Settlement = settlement; Last = last;
    }

    /// <summary>The run answered with <paramref name="answer"/>.</summary>
    public static RunSettlement Done(EntryId answer) => Done(RunSummaryReason.Answer, answer, answer);

    /// <summary>The run answered with <paramref name="reason"/>, <paramref name="answer"/>, and last entry <paramref name="last"/>.</summary>
    public static RunSettlement Done(RunSummaryReason reason, EntryId answer, EntryId last, RunCut? cut = null) =>
        new(answer, reason, last, cut, null, null, null, null);

    /// <summary>The run ended without an answer, for <paramref name="reason"/>, with <paramref name="detail"/>. <paramref name="settlement"/>
    /// is its inputs' settlement; default <c>unanswered</c> with the reason and the detail.</summary>
    public static RunSettlement Unanswered(RunFailureReason reason, string? detail = null, SubmissionSettlement? settlement = null,
        EntryId? last = null)
    {
        if (settlement is not null && settlement.Status != SubmissionStatus.Unanswered)
            throw new ArgumentException("A run without an answer settles its inputs unanswered", nameof(settlement));
        return new(null, default, null, null, reason, detail, settlement, last);
    }

    /// <summary>The answer of a run that answered.</summary>
    public EntryId? Answer { get; }
    /// <summary>How an answered run ended (<c>answer</c> or <c>terminate</c>).</summary>
    public RunSummaryReason AnswerReason { get; }
    /// <summary>The answered run's last entry.</summary>
    public EntryId? AnswerLast { get; }
    /// <summary>How the after-answer tasks were cut short, if they were.</summary>
    public RunCut? Cut { get; }
    /// <summary>Why a run without an answer ended.</summary>
    public RunFailureReason? Reason { get; }
    /// <summary>The failure's detail, if any.</summary>
    public string? Detail { get; }
    /// <summary>The inputs' settlement of a run without an answer, when it is not the default.</summary>
    public SubmissionSettlement? Settlement { get; }
    /// <summary>The unanswered run's last entry when the commit also placed entries of a later run.</summary>
    public EntryId? Last { get; }
}
