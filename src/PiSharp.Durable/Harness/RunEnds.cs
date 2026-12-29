// Pi 145f6b3a1f9239e82e587ad60a17290227ae1b55 (MIT): packages/durable/src/harness/run-ends.ts.
// Run ends: the commit that ends a run notes how it ended, and once that commit is published the Harness hands the end
// to the OnRunEnd hooks of the extensions its conversation selected (spec §8.8). Nothing is stored for it: the call is
// made by the process that published the commit, or by none.
using PiSharp.Durable.Chord;

namespace PiSharp.Durable;

/// <summary>What the Harness reads and reports through, for the hooks and their <see cref="IRunEndApi"/>.</summary>
internal interface IRunEndsHost
{
    IDocumentReader Documents { get; }
    Task<EntryRecord?> EntryAsync(ConversationId conversationId, EntryId id, DurableContext context);
    Task<Page<EntryRecord>> EntriesAsync(ConversationId conversationId, EntryQueryBounds query, int limit, JsonObjectValue? cursor,
        DurableContext context);
    IRegistrySnapshot Snapshot();
    Settings Settings();
    IDurableModels Models();
    double Now();
    void Report(Exception error, ReportInfo info, DurableContext? context = null);
    IDisposable FollowNotes(Action<IReadOnlyList<object>, DurableContext> listener);
    IDisposable SubscribeClose(Action listener);
    void Defer(Action work);
}

internal static class RunEnds
{
    private sealed record RunEndNote(ConversationId ConversationId, RunEnd End, JsonValue? Extensions);

    private sealed record HookCall(RunEndNote Note, string Extension, Func<RunEnd, IRunEndApi, DurableContext, Task> Observe, IRunEndApi Api);

    /// <summary>
    /// Notes in the commit that ends a run how it ended, with the extensions its conversation selects as of that commit; the Harness calls
    /// their <see cref="GenerationHooks.OnRunEnd"/> hooks once the commit is published.
    /// </summary>
    public static async Task NoteRunEndAsync(ITx tx, ConversationId conversationId, RunEnd end)
    {
        var extensions = (await tx.DocAsync(Agents.AgentDoc, conversationId).ConfigureAwait(false)).Get("extensions");
        ((Transaction)tx).Note(new RunEndNote(conversationId, end, extensions));
    }

    /// <summary>The newest entry visible from <paramref name="conversationId"/>, the commit's own appends included.</summary>
    public static Task<EntryId?> ConversationTailAsync(ITx tx, ConversationId conversationId) =>
        ((Transaction)tx).TailAsync(conversationId);

    /// <summary>
    /// Delivers run ends for the Harness behind <paramref name="host"/>: for the ends a published commit noted, calls the
    /// <see cref="GenerationHooks.OnRunEnd"/> hooks of the extensions each conversation selected, resolved against the registry and settings
    /// then, in extension order, each started at once and never awaited.
    /// </summary>
    public static void FollowRunEnds(IRunEndsHost host, DurableContext context)
    {
        var closing = new CancellationSignal();
        var hookContext = context.WithoutCancellation().WithSignal(closing);
        host.SubscribeClose(() => closing.Cancel(null));
        host.FollowNotes((notes, _) => host.Defer(() => Deliver(host, notes.OfType<RunEndNote>().ToList(), hookContext)));
    }

    private static void Deliver(IRunEndsHost host, List<RunEndNote> notes, DurableContext context)
    {
        if (notes.Count == 0) return;
        Settings settings;
        try
        {
            settings = host.Settings();
        }
        catch (Exception error)
        {
            host.Report(error, ReportInfo.HostError(HostCallback.Settings), context);
            return;
        }
        List<HookCall> calls;
        try
        {
            var snapshot = host.Snapshot();
            calls = [.. notes.SelectMany(note => HookCalls(host, note, snapshot, settings))];
        }
        catch (Exception error)
        {
            host.Report(error, ReportInfo.HostError(HostCallback.Registry), context);
            return;
        }
        foreach (var call in calls)
        {
            var (conversationId, end, _) = call.Note;
            void Report(Exception error) =>
                host.Report(error, new ReportInfo(ReportKind.ExtensionError) { Extension = call.Extension, ConversationId = conversationId }, context);
            Task pending;
            try
            {
                pending = call.Observe(end, call.Api, context);
            }
            catch (Exception error)
            {
                Report(error);
                continue;
            }
            if (pending is not null)
            {
                _ = pending.ContinueWith(
                    task =>
                    {
                        if (context.IsCancellationRequested) return;
                        Report(task.Exception!.InnerExceptions.Count == 1 ? task.Exception.InnerExceptions[0] : task.Exception);
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    private static List<HookCall> HookCalls(IRunEndsHost host, RunEndNote note, IRegistrySnapshot snapshot, Settings settings)
    {
        var extensions = Agents.Select(note.Extensions, snapshot, settings);
        var hooks = Agents.AgentHooks(extensions, HarnessTasks.GenerationTask.Definition.Name);
        var calls = new List<HookCall>();
        IRunEndApi? api = null;
        foreach (var (extension, handlers) in hooks)
        {
            if (handlers is not GenerationHooks { OnRunEnd: { } observe }) continue;
            api ??= new RunEndApiImpl(host, note.ConversationId);
            calls.Add(new HookCall(note, extension, observe, api));
        }
        return calls;
    }

    private sealed class RunEndApiImpl(IRunEndsHost host, ConversationId conversationId) : IRunEndApi
    {
        public ConversationId ConversationId => conversationId;
        public IDurableModels Models => host.Models();
        public double Now() => host.Now();

        public Task<JsonObjectValue?> SnapshotAsync(SessionDocToken token, DurableContext context) =>
            host.Documents.SnapshotAsync(token, context);
        public Task<JsonObjectValue?> SnapshotAsync(ConversationDocToken token, ConversationId cid, DurableContext context) =>
            host.Documents.SnapshotAsync(token, cid, context);
        public Task<JsonObjectValue?> SnapshotAsync(TaskDocToken token, TaskId taskId, DurableContext context) =>
            host.Documents.SnapshotAsync(token, taskId, context);
        public Task<JsonObjectValue?> SnapshotAsync(SessionDocFamilyToken token, string key, DurableContext context) =>
            host.Documents.SnapshotAsync(token, key, context);
        public Task<JsonObjectValue?> SnapshotAsync(ConversationDocFamilyToken token, ConversationId cid, string key, DurableContext context) =>
            host.Documents.SnapshotAsync(token, cid, key, context);
        public Task<JsonObjectValue?> SnapshotAsync(TaskDocFamilyToken token, TaskId taskId, string key, DurableContext context) =>
            host.Documents.SnapshotAsync(token, taskId, key, context);
        public Task<JsonObjectValue?> SnapshotAsOfAsync(RewindableConversationDocToken token, ConversationId cid, EntryId at, DurableContext context) =>
            host.Documents.SnapshotAsOfAsync(token, cid, at, context);
        public Task<JsonObjectValue?> SnapshotAsOfAsync(RewindableConversationDocFamilyToken token, ConversationId cid, string key, EntryId at,
            DurableContext context) => host.Documents.SnapshotAsOfAsync(token, cid, key, at, context);

        public Task<EntryRecord?> EntryAsync(EntryId id, DurableContext context) =>
            host.EntryAsync(conversationId, id, context);

        public async Task<EntryRecord?> EntryAsync(Entry token, EntryId id, DurableContext context)
        {
            ArgumentNullException.ThrowIfNull(token);
            var entry = await host.EntryAsync(conversationId, id, context).ConfigureAwait(false);
            return entry is not null && string.Equals(entry.Kind, token.Kind, StringComparison.Ordinal) ? entry : null;
        }

        public async Task<TypedEntry<TData>?> EntryAsync<TData>(Entry<TData> token, EntryId id, DurableContext context) where TData : JsonValue
        {
            ArgumentNullException.ThrowIfNull(token);
            var entry = await host.EntryAsync(conversationId, id, context).ConfigureAwait(false);
            return entry is not null && string.Equals(entry.Kind, token.Kind, StringComparison.Ordinal) ? new TypedEntry<TData>(entry) : null;
        }

        public Task<Page<EntryRecord>> EntriesAsync(EntryQueryBounds query, int limit, JsonObjectValue? cursor, DurableContext context) =>
            host.EntriesAsync(conversationId, query, limit, cursor, context);
    }
}
