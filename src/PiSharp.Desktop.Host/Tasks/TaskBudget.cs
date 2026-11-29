// Decision 0019 (docs/desktop-host-api.md, section 3, budgetUsd): the per-run cost cap of Agent Tasks. The Workbench Spend Guard (ledger,
// approvals, caps per source) is not registered in this host, so the cap is a decorator over the host's IDurableModels instead: every chat
// request names its session (metadata.pisharp.run, which the desk's SessionStream sets to the session id), and the usage cost of each
// finished answer (its message's usage.cost.total, as the provider or the priced faux models report it) is added to that session's spend.
// For a task run whose task has a budget, a request is not sent once the spend has reached the cap (its stream is one StreamError,
// "budget reached"), and the run is stopped through DurableDeviceOptions.TaskRunStop: aborted and failed with error "budget reached". A
// run's spend is also its costUsd (TaskRunCost). Spend is counted in memory, from the host's start: a run resumed after a restart counts again
// from zero. A request whose usage is unknown (an error, a cancelled stream) counts nothing.
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using PiSharp.Contracts;
using PiSharp.Durable;
using PiSharp.Durable.Chord;
using PiSharp.WebAgent.Spend;

namespace PiSharp.Desktop.Host;

/// <summary>Counts each session's model spend and refuses a task run's requests once its budget is spent.</summary>
/// <param name="inner">The host's models.</param>
/// <param name="budgetOf">The budget (US dollars) of a session's task run, or null when it is not a task run or has none.</param>
/// <param name="onRequest">Runs before each request of a session is sent (the wiring records where a run started).</param>
internal sealed class TaskBudget(IDurableModels inner, Func<string, double?> budgetOf, Func<string, CancellationToken, Task>? onRequest = null)
    : IDurableModels
{
    /// <summary>The error of a run whose budget is spent.</summary>
    public const string Reached = "budget reached";

    private readonly ConcurrentDictionary<string, decimal> spent = new(StringComparer.Ordinal);

    /// <summary>What <paramref name="sessionId"/>'s answers cost so far, or null when it made no request.</summary>
    public double? Spent(string? sessionId) => sessionId is not null && spent.TryGetValue(sessionId, out var total) ? (double)total : null;

    /// <summary>"budget reached" when <paramref name="sessionId"/> is a task run whose spend reached its budget, else null.</summary>
    public string? Stop(string? sessionId) =>
        sessionId is not null && spent.TryGetValue(sessionId, out var total) && budgetOf(sessionId) is { } budget && total >= (decimal)budget ? Reached : null;

    public DurableModel? GetModel(string provider, string modelId) => inner.GetModel(provider, modelId);

    public async IAsyncEnumerable<StreamEvent> StreamSimple(DurableModel model, ImmutableArray<JsonValue> messages, DurableStreamOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var session = SpendMetadata.Read(options).Run;
        if (Refused(session))
        {
            yield return new StreamError(StopReason.Error, Stopped(model));
            yield break;
        }
        await BeforeAsync(session, cancellationToken).ConfigureAwait(false);
        await foreach (var item in inner.StreamSimple(model, messages, options, cancellationToken).ConfigureAwait(false))
        {
            // Counted before the answer is passed on, so the run's next check already sees the spend.
            if (item is StreamTerminalEvent terminal) Count(session, terminal.Message);
            yield return item;
        }
    }

    public async Task<AssistantMessage> CompleteSimpleAsync(DurableModel model, ImmutableArray<JsonValue> messages, DurableStreamOptions? options,
        CancellationToken cancellationToken)
    {
        var session = SpendMetadata.Read(options).Run;
        if (Refused(session)) return Stopped(model);
        await BeforeAsync(session, cancellationToken).ConfigureAwait(false);
        var message = await inner.CompleteSimpleAsync(model, messages, options, cancellationToken).ConfigureAwait(false);
        Count(session, message);
        return message;
    }

    public IAsyncEnumerable<StreamEvent> StreamDeferred(DurableModel model, DurableDeferredHandle handle, CancellationToken cancellationToken) =>
        inner.StreamDeferred(model, handle, cancellationToken);

    public Task<AssistantMessage> FetchDeferredAsync(DurableModel model, DurableDeferredHandle handle, CancellationToken cancellationToken) =>
        inner.FetchDeferredAsync(model, handle, cancellationToken);

    public Task CancelDeferredAsync(DurableModel model, DurableDeferredHandle handle, CancellationToken cancellationToken) =>
        inner.CancelDeferredAsync(model, handle, cancellationToken);

    public IAsyncEnumerable<StreamEvent> StreamDeferred(DurableModel model, DurableDeferredHandle handle, DurableRequestOptions? options,
        CancellationToken cancellationToken) => inner.StreamDeferred(model, handle, options, cancellationToken);

    public Task<AssistantMessage> FetchDeferredAsync(DurableModel model, DurableDeferredHandle handle, DurableRequestOptions? options,
        CancellationToken cancellationToken) => inner.FetchDeferredAsync(model, handle, options, cancellationToken);

    public Task CancelDeferredAsync(DurableModel model, DurableDeferredHandle handle, DurableRequestOptions? options,
        CancellationToken cancellationToken) => inner.CancelDeferredAsync(model, handle, options, cancellationToken);

    public ImmutableArray<JsonObjectValue> GetModelsOfType(string type, string? provider) => inner.GetModelsOfType(type, provider);

    public Task<ImmutableArray<JsonObjectValue>> GetAvailableOfTypeAsync(string type, string? provider, CancellationToken cancellationToken) =>
        inner.GetAvailableOfTypeAsync(type, provider, cancellationToken);

    public JsonObjectValue? GetModelOfType(string type, string provider, string id) => inner.GetModelOfType(type, provider, id);

    public Task<JsonObjectValue> ClassifyAsync(JsonObjectValue model, JsonObjectValue context, CancellationToken cancellationToken) =>
        inner.ClassifyAsync(model, context, cancellationToken);

    public Task<JsonObjectValue> ClassifyAsync(JsonObjectValue model, JsonObjectValue context, DurableRequestOptions? options,
        CancellationToken cancellationToken) => inner.ClassifyAsync(model, context, options, cancellationToken);

    public Task<JsonObjectValue> GenerateImagesAsync(JsonObjectValue model, JsonObjectValue context, CancellationToken cancellationToken) =>
        inner.GenerateImagesAsync(model, context, cancellationToken);

    public Task<JsonObjectValue> GenerateImagesAsync(JsonObjectValue model, JsonObjectValue context, DurableRequestOptions? options,
        CancellationToken cancellationToken) => inner.GenerateImagesAsync(model, context, options, cancellationToken);

    private bool Refused(string? session) => Stop(session) is not null;

    private async Task BeforeAsync(string? session, CancellationToken cancellationToken)
    {
        if (session is null || onRequest is null) return;
        try { await onRequest(session, cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is not OperationCanceledException) { /* Best effort: a run without a start records no changes. */ }
    }

    private void Count(string? session, AssistantMessage? message)
    {
        if (session is null || message is null) return;
        var cost = message.Usage?.Cost?.Total ?? 0m;
        spent.AddOrUpdate(session, cost < 0 ? 0 : cost, (_, total) => total + (cost < 0 ? 0 : cost));
    }

    private static AssistantMessage Stopped(DurableModel model) =>
        GuardedRunExecutor.StoppedMessage(model.Descriptor, "The task run's budget is spent: " + Reached + ".", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
}
