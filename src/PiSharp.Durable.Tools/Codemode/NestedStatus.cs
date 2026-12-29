// Pi 145f6b3a1f9239e82e587ad60a17290227ae1b55 (MIT): packages/durable/src/codemode/nested-status.ts.
// The status of a code mode call's nested calls, as their pi.live slots show it, so the call learns when the last call its script waits for
// parks without reading every call's task on every commit.
using PiSharp.Durable.Chord;
using PiSharp.Durable.Chord.Delta;

namespace PiSharp.Durable.Tools;

internal sealed class NestedStatusWatch(IToolExecutionApi api, Action changed)
{
    private readonly Lock gate = new();
    private Task? arming;
    private IWatchHandle<JsonObjectValue>? watch;
    private bool stopped;

    /// <summary>Whether a slot status is a parked call's: <c>sleeping</c> or <c>waiting</c>.</summary>
    public static bool ParkedStatus(JsonValue? status) => status is JsonStringValue { Value: "sleeping" or "waiting" };

    /// <summary>Whether the watch is armed: <see cref="Status"/> answers from it.</summary>
    public bool Armed => Volatile.Read(ref watch) is not null;

    /// <summary>
    /// Arms the watch once; completes once every later commit that may park a nested call is sure to reach <paramref name="changed"/>.
    /// </summary>
    public Task ArmAsync(DurableContext context)
    {
        lock (gate)
        {
            return arming ??= ArmCoreAsync(context);
        }
    }

    private async Task ArmCoreAsync(DurableContext context)
    {
        var handle = await api.WatchDocAsync(Live.LiveDoc, api.ConversationId, context).ConfigureAwait(false);
        if (handle is null) throw new InvalidOperationException("pi.live is absent while a tool runs");
        bool shouldStop;
        lock (gate)
        {
            shouldStop = stopped;
            if (!shouldStop) Volatile.Write(ref watch, handle);
        }
        if (shouldStop)
        {
            await handle.StopAsync().ConfigureAwait(false);
            return;
        }
        handle.Start((call, _) =>
        {
            if (call is WatchValueCall<JsonObjectValue> valueCall && valueCall.Ops.Any(MayHaveParked)) changed();
            return Task.CompletedTask;
        });
    }

    /// <summary>The status of <paramref name="taskId"/>'s nested slot in the latest value the watch delivered; null while absent.</summary>
    public JsonValue? Status(TaskId taskId)
    {
        var handle = Volatile.Read(ref watch);
        if (handle is null) return null;
        if (!handle.Value.TryGetValue("nestedTools", out var nested) || nested is not JsonArrayValue slots) return null;
        var low = 0;
        var high = slots.Count - 1;
        while (low <= high)
        {
            var middle = (low + high) >>> 1;
            var slot = (JsonObjectValue)slots[middle];
            var found = (long)((JsonNumberValue)slot["taskId"]).Value;
            if (found == taskId.Value) return slot.TryGetValue("status", out var status) ? status : null;
            if (found < taskId.Value) low = middle + 1;
            else high = middle - 1;
        }
        return null;
    }

    /// <summary>Stops the watch, if armed.</summary>
    public async Task StopAsync()
    {
        Task? toAwaitArming;
        IWatchHandle<JsonObjectValue>? toStop;
        lock (gate)
        {
            stopped = true;
            toAwaitArming = arming;
            toStop = watch;
        }
        if (toAwaitArming is not null)
        {
            try { await toAwaitArming.ConfigureAwait(false); }
            catch (Exception) { }
        }
        toStop ??= Volatile.Read(ref watch);
        if (toStop is not null) await toStop.StopAsync().ConfigureAwait(false);
    }

    private static bool MayHaveParked(Op op)
    {
        if (op is ReplaceOp) return true;
        if (op is not PathOp pathOp || pathOp.Path.Length == 0 || pathOp.Path[0].Key != "nestedTools") return false;
        var path = pathOp.Path;
        if (op is SetOp setOp)
        {
            if (path.Length == 3 && path[2].Key == "status") return ParkedStatus(setOp.Value);
            if (path.Length <= 2) return HoldsParked(setOp.Value);
            return false;
        }
        if (op is SpliceOp spliceOp && path.Length == 1) return spliceOp.Items.Any(ParkedSlot);
        return false;
    }

    private static bool HoldsParked(JsonValue value) => value is JsonArrayValue array ? array.Any(ParkedSlot) : ParkedSlot(value);

    private static bool ParkedSlot(JsonValue value) =>
        value is JsonObjectValue obj && obj.TryGetValue("status", out var status) && ParkedStatus(status);
}
