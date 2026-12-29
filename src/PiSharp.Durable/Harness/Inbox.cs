// Pi f9a26365568127461c47a07a37dcb42c140a3ac5 (MIT): packages/durable/src/harness/inbox.ts. Items are stored as upstream's JSON:
// {id, mode: "steer" | "followUp", content, entry?} (entry the input's InputEntry as {kind, data?}) or {id, mode: "write", entry}, where
// entry is the write's EntryDraft as plain JSON {kind, head?, model?, data?, edits?} (head an entry ID or "self"). The conversation view of
// the inbox is view.ts's. Pi v1.6.0 sync (faac585884ae2c013a6b1400f3e9e77f10b34bac): an input item may carry onAbort: "keep", and
// an abort withdraws only the others (WithdrawAbortedInputsAsync); a failed run still withdraws every queued input.
using System.Collections.Immutable;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Chord.Delta;
using PiSharp.Durable.Internal;

namespace PiSharp.Durable;

/// <summary>The built-in inbox (upstream <c>inbox.ts</c>).</summary>
public static class Inbox
{
    /// <summary>Built-in queue of one conversation's submissions waiting for a boundary, in ID order: <c>{items: []}</c> (upstream
    /// <c>InboxDoc</c>).</summary>
    public static ConversationDocToken InboxDoc { get; } = Documents.DefineConversationDoc("pi.inbox", 1, DocumentFork.Initial,
        () => JsonValue.Object([KeyValuePair.Create("items", (JsonValue)JsonArrayValue.Empty)]),
        checkpointWhen: (value, _, _) => value["items"] is JsonArrayValue { Count: 0 });

    /// <summary>
    /// What a boundary reads before the commit's first table write, and the newest head it has seen so far (upstream <c>Boundary</c>).
    /// </summary>
    internal sealed class Boundary(ConversationId conversationId, DraftObject inbox, QueueMode steeringMode, QueueMode followUpMode, EntryId? head)
    {
        public ConversationId ConversationId { get; } = conversationId;
        public DraftObject Inbox { get; } = inbox;
        public QueueMode SteeringMode { get; } = steeringMode;
        public QueueMode FollowUpMode { get; } = followUpMode;
        /// <summary>Start of the active range, the newest head marker's <c>head</c>; advanced by heads written in this commit.</summary>
        public EntryId? Head { get; set; } = head;
    }

    /// <summary>Selected user items, in ID order, the first entry the boundary placed, a write's or a user item's (a run it starts begins
    /// there, <c>LiveRun.first</c>), and whether a <c>head: "self"</c> write (a reset) was placed (upstream <c>BoundaryResult</c>).</summary>
    internal sealed record BoundaryResult(ImmutableArray<SubmissionId> Users, EntryId? First, bool Reset);

    /// <summary>
    /// Reads what a boundary needs, with the queue modes of <paramref name="settings"/> (upstream <c>prepareBoundary</c>). Table reads must
    /// precede the commit's first table write, so callers prepare the boundary at the start of their commit.
    /// </summary>
    internal static async Task<Boundary> PrepareBoundaryAsync(ITx tx, ConversationId conversationId, Settings settings)
    {
        var head = (await tx.LatestHeadMarkerAsync(conversationId).ConfigureAwait(false))?.Head;
        var inbox = await tx.DocAsync(InboxDoc, conversationId).ConfigureAwait(false);
        return new Boundary(conversationId, inbox, settings.SteeringMode, settings.FollowUpMode, head);
    }

    /// <summary>
    /// Places the queued items a boundary selects (upstream <c>applyBoundary</c>, spec §6): every write, the first or all steers, and at
    /// <c>final</c> the first or all follow-ups. A selected reset turns a <c>postTools</c> boundary into <c>final</c>. Writes are placed
    /// first and user items after them, each in ID order, so user items queued before a reset run in the new context. A write whose head
    /// targets an entry before the active range, including a range started earlier in this commit, is stale. Selected and stale items are
    /// removed positionally.
    /// </summary>
    internal static async Task<BoundaryResult> ApplyBoundaryAsync(ITx tx, Boundary boundary, bool final, double now)
    {
        var items = boundary.Inbox.GetArray("items");
        var snapshot = Enumerable.Range(0, items.Count).Select(index => (JsonObjectValue)items.Get(index)).ToList();
        var reset = HasQueuedReset(snapshot);
        final = final || reset;
        List<int> Pick(string mode, QueueMode queueMode)
        {
            var indexes = snapshot.Select((item, index) => (item, index)).Where(pair => Mode(pair.item) == mode).Select(pair => pair.index).ToList();
            return queueMode == QueueMode.All ? indexes : [.. indexes.Take(1)];
        }
        var writes = snapshot.Select((item, index) => (item, index)).Where(pair => Mode(pair.item) == "write").Select(pair => pair.index).ToList();
        var users = Pick("steer", boundary.SteeringMode).Concat(final ? Pick("followUp", boundary.FollowUpMode) : []).Order().ToList();

        EntryId? first = null;
        foreach (var index in writes)
        {
            var item = snapshot[index];
            var draft = EntryDraftFromJson((JsonObjectValue)item["entry"]);
            if (IsStale(boundary, draft))
            {
                tx.SettleSubmission(ItemSubmission(item), SubmissionSettlement.Unanswered("stale"));
                continue;
            }
            var entry = await tx.AppendEntryAsync(boundary.ConversationId, draft).ConfigureAwait(false);
            if (draft.Head is { } head) boundary.Head = head.IsSelf ? entry.Id : head.Id;
            tx.PlaceSubmission(ItemSubmission(item), entry.Id);
            first ??= entry.Id;
        }
        var placed = ImmutableArray.CreateBuilder<SubmissionId>();
        foreach (var index in users)
        {
            var item = snapshot[index];
            var entry = await AppendInputAsync(tx, boundary.ConversationId, item["content"],
                item.TryGetValue("entry", out var placedAs) ? InputEntryFromJson((JsonObjectValue)placedAs) : null, now).ConfigureAwait(false);
            tx.PlaceSubmission(ItemSubmission(item), entry.Id);
            placed.Add(ItemSubmission(item));
            first ??= entry.Id;
        }
        foreach (var index in writes.Concat(users).OrderDescending()) items.RemoveAt(index);
        return new BoundaryResult(placed.ToImmutable(), first, reset);
    }

    /// <summary>
    /// Appends the entry an input is placed as (upstream <c>appendInput</c>): <paramref name="entry"/>'s kind and data, or <c>pi.user</c>, with
    /// the user message of <paramref name="content"/>.
    /// </summary>
    internal static Task<EntryRecord> AppendInputAsync(ITx tx, ConversationId conversationId, JsonValue content, InputEntry? entry, double now)
    {
        var message = JsonValue.Object([
            KeyValuePair.Create("role", (JsonValue)"user"),
            KeyValuePair.Create("content", content),
            KeyValuePair.Create("timestamp", (JsonValue)now),
        ]);
        if (entry is null) return tx.AppendEntryAsync(Entries.UserEntry, conversationId, new TypedEntryDraft { Model = JsonValue.Array(message) });
        // Upstream's `{ ...pickInputEntry(entry), model: [message] }`.
        return tx.AppendEntryAsync(conversationId, new EntryDraft
        {
            Kind = entry.Kind, Data = entry.Data, Model = JsonValue.Array(message), KeyOrder = ["kind", "data", "model"],
        });
    }

    /// <summary>The kind and data of an input's entry as strict JSON <c>{kind, data?}</c> (upstream <c>pickInputEntry</c>).</summary>
    internal static JsonObjectValue PickInputEntry(InputEntry entry) => entry.Data is null
        ? JsonValue.Object([KeyValuePair.Create("kind", (JsonValue)entry.Kind)])
        : JsonValue.Object([KeyValuePair.Create("kind", (JsonValue)entry.Kind), KeyValuePair.Create("data", entry.Data)]);

    /// <summary>The input entry a queued input item carries.</summary>
    internal static InputEntry InputEntryFromJson(JsonObjectValue value) =>
        new(((JsonStringValue)value["kind"]).Value, value.TryGetValue("data", out var data) ? data : null);

    /// <summary>
    /// Whether a write is display-only: it has no <c>Model</c>, <c>Head</c> or <c>Edits</c> (present counts, even if empty), so it changes
    /// nothing the model sees and needs no boundary (upstream <c>isDisplayOnly</c>).
    /// </summary>
    internal static bool IsDisplayOnly(EntryDraft entry) => entry.Model is null && entry.Head is null && entry.Edits is null;

    /// <summary>Whether a reset (<c>head: "self"</c> write) is queued; entries appended before it leave the active range when it lands
    /// (upstream <c>hasQueuedReset</c>).</summary>
    internal static bool HasQueuedReset(IEnumerable<JsonObjectValue> items) => items.Any(item => Mode(item) == "write" &&
        ((JsonObjectValue)item["entry"]).TryGetValue("head", out var head) && head is JsonStringValue { Value: "self" });

    /// <summary>Whether a head write targets an entry before the active range, so placing it would bring back cut history (upstream
    /// <c>isStale</c>).</summary>
    internal static bool IsStale(Boundary boundary, EntryDraft entry) =>
        entry.Head is { IsSelf: false } head && boundary.Head is { } start && head.Id!.Value.Value < start.Value;

    /// <summary>Removes a withdrawn submission's item; the caller settles the submission (upstream <c>removeInboxItem</c>).</summary>
    public static async Task RemoveInboxItemAsync(ITx tx, ConversationId conversationId, SubmissionId id)
    {
        var items = (await tx.DocAsync(InboxDoc, conversationId).ConfigureAwait(false)).GetArray("items");
        for (var index = 0; index < items.Count; index++)
        {
            if (ItemId(items.Get(index)) != id.Value) continue;
            items.RemoveAt(index);
            return;
        }
    }

    /// <summary>
    /// Withdraws the queued inputs of a conversation as <c>Conversation.AbortAsync()</c> and abort cascades do (upstream
    /// <c>withdrawAbortedInputs</c>): each settles <c>unanswered</c> with reason <c>aborted</c> and leaves the inbox, except those submitted
    /// with <see cref="InputOnAbort.Keep"/>; queued writes stay for later placement.
    /// </summary>
    public static Task<ImmutableArray<WithdrawnInput>> WithdrawAbortedInputsAsync(ITx tx, ConversationId conversationId) =>
        WithdrawInputsAsync(tx, conversationId, "aborted", static item => !(item.TryGetValue("onAbort", out var onAbort) && onAbort is JsonStringValue { Value: "keep" }));

    /// <summary>
    /// Withdraws every queued input of a conversation, as a failed run does under <see cref="AfterFailedRun.Withdraw"/> (upstream
    /// <c>withdrawQueuedInputs</c>): each settles <c>unanswered</c> with <paramref name="reason"/> and leaves the inbox; queued writes stay
    /// for later placement.
    /// </summary>
    public static Task<ImmutableArray<WithdrawnInput>> WithdrawQueuedInputsAsync(ITx tx, ConversationId conversationId, string reason) =>
        WithdrawInputsAsync(tx, conversationId, reason, static _ => true);

    /// <summary>Settles and removes the queued inputs <paramref name="withdraws"/> selects, keeping the order of the items that stay
    /// (upstream <c>withdrawInputs</c>); returns them in ID order.</summary>
    private static async Task<ImmutableArray<WithdrawnInput>> WithdrawInputsAsync(ITx tx, ConversationId conversationId, string reason,
        Func<JsonObjectValue, bool> withdraws)
    {
        var items = (await tx.DocAsync(InboxDoc, conversationId).ConfigureAwait(false)).GetArray("items");
        var withdrawn = new List<WithdrawnInput>();
        for (var index = items.Count - 1; index >= 0; index--)
        {
            var item = (JsonObjectValue)items.Get(index);
            if (item["mode"] is JsonStringValue { Value: "write" } || !withdraws(item)) continue;
            var id = new SubmissionId(ItemId(item));
            tx.SettleSubmission(id, SubmissionSettlement.Unanswered(reason));
            withdrawn.Add(new WithdrawnInput(
                conversationId,
                id,
                Mode(item)!,
                item["content"],
                item.TryGetValue("entry", out var entry) ? InputEntryFromJson((JsonObjectValue)entry) : null,
                item.TryGetValue("onAbort", out var onAbort) && onAbort is JsonStringValue { Value: "keep" } ? InputOnAbort.Keep : null));
            items.RemoveAt(index);
        }
        withdrawn.Reverse();
        return [.. withdrawn];
    }

    /// <summary>
    /// An entry draft as the plain JSON an inbox write item stores: <c>{kind, head?, model?, data?, edits?}</c>. Upstream copies the caller's
    /// object, keeping its key order; this is the order of upstream's own write drafts, a reset (<c>{kind, head, model}</c>) and a compaction
    /// summary (<c>{kind, head, model, data}</c>).
    /// </summary>
    internal static JsonObjectValue EntryDraftToJson(EntryDraft draft) => RecordJson.Ordered(new RecordJson.Writer()
        .Add("kind", draft.Kind)
        .Add("head", draft.Head is { } head ? head.IsSelf ? JsonValue.String("self") : head.Id!.Value.ToJson() : null)
        .Add("model", draft.Model)
        .Add("data", draft.Data)
        .Add("edits", draft.Edits is { } edits ? JsonValue.Array(edits.Select(edit => (JsonValue)edit.ToJson())) : null)
        .Build(), draft.KeyOrder);

    /// <summary>The entry draft an inbox write item stores.</summary>
    internal static EntryDraft EntryDraftFromJson(JsonObjectValue value) => new()
    {
        Kind = ((JsonStringValue)value["kind"]).Value,
        Model = value.TryGetValue("model", out var model) ? (JsonArrayValue)model : null,
        Data = value.TryGetValue("data", out var data) ? data : null,
        Head = value.TryGetValue("head", out var head)
            ? head is JsonStringValue { Value: "self" } ? EntryHead.Self : EntryHead.At(new EntryId((long)((JsonNumberValue)head).Value))
            : null,
        Edits = value.TryGetValue("edits", out var edits) ? [.. ((JsonArrayValue)edits).Select(ContextEdit.FromJson)] : null,
        KeyOrder = RecordJson.KeysOf(value),
    };

    private static string? Mode(JsonObjectValue item) => item.TryGetValue("mode", out var mode) && mode is JsonStringValue text ? text.Value : null;

    private static SubmissionId ItemSubmission(JsonObjectValue item) => new(ItemId(item));

    private static long ItemId(JsonValue item) => (long)((JsonNumberValue)((JsonObjectValue)item)["id"]).Value;
}
