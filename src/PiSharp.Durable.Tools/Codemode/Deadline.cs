// Pi 145f6b3a1f9239e82e587ad60a17290227ae1b55 (MIT): packages/durable/src/codemode/deadline.ts.
// The deadline of a parked script (timeout_ms): a task the code mode call owns that sleeps until the script's original absolute deadline,
// so a script waiting on parked nested calls still ends at its deadline.
using PiSharp.Durable.Chord;

namespace PiSharp.Durable.Tools;

internal static class CodemodeDeadline
{
    /// <summary>The key a code mode call creates its deadline task under, beside its nested calls' <c>c&lt;id&gt;</c> keys.</summary>
    public const string Key = "deadline";

    /// <summary>Ends the deadline task before its time: the call has its outcome. Private to code mode.</summary>
    private static readonly SignalToken Disarm = Signals.DefineSignal(new SignalDefinition
    {
        Name = "pi.codemode.deadline-disarm",
        Version = 1,
        Schema = (JsonObjectValue)JsonValue.Parse("""{"type":"null"}"""),
    });

    /// <summary>
    /// The deadline task: sleeps until <c>until</c> or the disarm signal, whichever comes first, then completes. Its ending is all it tells:
    /// the woken call compares the clock with the deadline itself.
    /// </summary>
    public static DurableTask Task { get; } = Tasks.DefineTask(new TaskDefinition
    {
        Name = "pi.codemode.deadline",
        Version = 1,
        Initial = _ => JsonValue.Parse("""{"phase":"arm"}"""),
        Phases = new Dictionary<string, TaskPhaseHandler>(StringComparer.Ordinal)
        {
            ["arm"] = (task, runtime, context) => runtime.CommitAsync((_, _) =>
            {
                var until = ((JsonNumberValue)((JsonObjectValue)task.Input)["until"]).Value;
                return (TaskState?)NextTaskState.Sleeping(JsonValue.Parse("""{"phase":"end"}"""), until, [Disarm.Key("disarm")]);
            }, context),
            ["end"] = (_, runtime, context) => runtime.CommitAsync((_, _) =>
                (TaskState?)NextTaskState.Completed(JsonValue.Null), context),
        },
        Abort = (_, runtime, context) => runtime.CommitAsync((_, _) =>
            (TaskState?)NextTaskState.Aborted(), context),
    });

    /// <summary>Disarms <paramref name="taskId"/> in the caller's commit, before the commit's first table write. Idempotent.</summary>
    public static Task DisarmAsync(ITx tx, TaskId taskId) => tx.SignalAsync(taskId, Disarm, "disarm", JsonValue.Null);
}
