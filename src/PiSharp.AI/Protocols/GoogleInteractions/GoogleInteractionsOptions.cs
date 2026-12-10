// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): packages/ai/src/api/google-interactions.ts.
using System.Collections.Immutable;
using PiSharp.AI.Protocols.GoogleGenerativeAI;
using PiSharp.AI.Protocols.ProviderShared;
using PiSharp.Contracts;

namespace PiSharp.AI.Protocols.GoogleInteractions;

/// <summary>Response observation for <see cref="GoogleInteractionsHooks"/>.</summary>
public sealed record GoogleInteractionsResponseObservation(int Status, ImmutableDictionary<string, string> Headers);

/// <summary>Hooks for testing/observing Google Interactions requests and SSE events.</summary>
public sealed record GoogleInteractionsHooks
{
    public Func<JsonData, ModelDescriptor, CancellationToken, ValueTask<JsonData?>>? OnPayload { get; init; }
    public Func<GoogleInteractionsResponseObservation, ModelDescriptor, CancellationToken, ValueTask>? OnResponse { get; init; }
    public Func<JsonData, ModelDescriptor, CancellationToken, ValueTask>? OnProviderStreamEvent { get; init; }
}

/// <summary>Options for <see cref="GoogleInteractionsHttpTransport"/>.</summary>
public sealed record GoogleInteractionsOptions(JsonData ModelMetadata)
{
    public string? ToolChoice { get; init; }
    public string? ThinkingLevel { get; init; }
    public double? MaxTokens { get; init; }
    public JsonData? Headers { get; init; }
    public JsonData? ThinkingBudgets { get; init; }
    public int MaxRetries { get; init; } = 3;
    public int MaxRetryDelayMs { get; init; } = 60_000;
    public TimeSpan? Timeout { get; init; }
    public ClientIdentity? Identity { get; init; }
    public Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }
    public GoogleInteractionsHooks Hooks { get; init; } = new();
    public int MaximumMessages { get; init; } = PiRequestBudget.RequestMessages;
    public int MaximumEntryCharacters { get; init; } = PiRequestBudget.RequestPayloadBytes;
    public int MaximumPayloadBytes { get; init; } = PiRequestBudget.RequestPayloadBytes;
    public int MaximumFrameCharacters { get; init; } = PiRequestBudget.StreamCharacters;
    public long MaximumStreamCharacters { get; init; } = PiRequestBudget.StreamTotalCharacters;
    public int MaximumContentSlots { get; init; } = int.MaxValue;
    public int MaximumContentCharacters { get; init; } = PiRequestBudget.StreamCharacters;
    public int ReadBufferBytes { get; init; } = 64 * 1024;
    public ImmutableDictionary<string, string?>? AuthHeaders { get; init; }

    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(ModelMetadata);
        if (ToolChoice is not (null or "auto" or "none" or "any"))
            throw new ArgumentException($"Unsupported toolChoice: {ToolChoice}");
        if (MaxTokens is { } max && (!double.IsFinite(max) || max <= 0))
            throw new ArgumentException("maxTokens must be positive finite.");
        if (MaxRetries < 0) throw new ArgumentException("maxRetries must be non-negative.");
        if (MaxRetryDelayMs < 0) throw new ArgumentException("maxRetryDelayMs must be non-negative.");
    }
}
