// IDurableModels decorator streaming peer-<slug>/<modelId> turns over pinned TLS to a paired GPU host's
// /v1/desk/local-models/{modelId}/v1/chat/completions endpoint (triggering remote VRAM admission, co-residency, and LRU eviction).
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.AI;
using PiSharp.AI.Protocols.OpenAICompletions;
using PiSharp.AI.Providers;
using PiSharp.Contracts;
using PiSharp.Durable;
using PiSharp.Durable.Chord;
using ChordJson = PiSharp.Durable.Chord.JsonValue;

namespace PiSharp.Desktop.Host.Network;

/// <summary>Routes <c>peer-&lt;slug&gt;/&lt;modelId&gt;</c> chat turns to paired GPU hosts over pinned TLS.</summary>
internal sealed class PeerDurableModels : IDurableModels, IAsyncDisposable
{
    private static readonly AsyncLocal<PeerRouteState?> ActiveRoute = new();

    private readonly IDurableModels inner;
    private readonly NetworkManager network;
    private readonly NativeDurableModels native;
    private int disposed;

    private sealed record PeerRouteState(PeerConnectionHandle Handle, string BaseUrl, bool Reasoning, bool Vision, int ContextSize);

    public PeerDurableModels(IDurableModels inner, NetworkManager network)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(network);
        this.inner = inner;
        this.network = network;
        native = new NativeDurableModels(new NativeDurableModelsOptions
        {
            Environment = null,
            ResolveApiKey = null,
            HostTransport = RouteAsync,
        });
    }

    public DurableModel? GetModel(string provider, string modelId)
    {
        if (string.IsNullOrEmpty(provider) || !provider.StartsWith(PeerModelCatalog.ProviderPrefix, StringComparison.Ordinal))
            return inner.GetModel(provider, modelId);

        var slug = provider[PeerModelCatalog.ProviderPrefix.Length..];
        var peer = network.Document.Peers.FirstOrDefault(p => string.Equals(p.Slug, slug, StringComparison.OrdinalIgnoreCase));
        if (peer is null || !peer.UseRemoteGpuModels) return null;

        var info = network.StatusOf(peer.Id).LocalModels.FirstOrDefault(m => m.Id == modelId);
        var name = info?.Name ?? modelId;
        var ctx = Math.Max(512, info?.ContextSize ?? 65536);
        var reasoning = info?.Reasoning ?? false;
        var vision = info?.Vision ?? false;
        var baseUrl = $"{peer.BaseUrl.TrimEnd('/')}/v1/desk/local-models/{Uri.EscapeDataString(modelId)}/v1";
        var wire = ChordJson.Parse(BuildMetadataJson(provider, modelId, name, baseUrl, ctx, reasoning, vision)) as JsonObjectValue;

        return new DurableModel
        {
            Id = modelId,
            Name = name,
            Api = "openai-completions",
            Provider = provider,
            BaseUrl = baseUrl,
            Reasoning = reasoning,
            Input = vision ? ImmutableArray.Create("text", "image") : ImmutableArray.Create("text"),
            ContextWindow = ctx,
            MaxTokens = ctx,
            Wire = wire,
        };
    }

    public async IAsyncEnumerable<StreamEvent> StreamSimple(DurableModel model, ImmutableArray<ChordJson> messages, DurableStreamOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!model.Provider.StartsWith(PeerModelCatalog.ProviderPrefix, StringComparison.Ordinal))
        {
            await foreach (var item in inner.StreamSimple(model, messages, options, cancellationToken).ConfigureAwait(false))
                yield return item;
            yield break;
        }

        PeerRouteState? state = null;
        string? failText = null;
        try { state = ResolveRoute(model); }
        catch (Exception error) { failText = error.Message; }
        if (state is null)
        {
            yield return new StreamError(StopReason.Error, ErrorMessage(model, StopReason.Error, failText ?? "Remote GPU peer is unavailable."));
            yield break;
        }

        var prev = ActiveRoute.Value;
        ActiveRoute.Value = state;
        try
        {
            await foreach (var item in native.StreamSimple(model, messages, options, cancellationToken).ConfigureAwait(false))
                yield return item;
        }
        finally
        {
            ActiveRoute.Value = prev;
        }
    }

    public async Task<AssistantMessage> CompleteSimpleAsync(DurableModel model, ImmutableArray<ChordJson> messages, DurableStreamOptions? options,
        CancellationToken cancellationToken)
    {
        if (!model.Provider.StartsWith(PeerModelCatalog.ProviderPrefix, StringComparison.Ordinal))
            return await inner.CompleteSimpleAsync(model, messages, options, cancellationToken).ConfigureAwait(false);

        PeerRouteState state;
        try { state = ResolveRoute(model); }
        catch (Exception error) { return ErrorMessage(model, StopReason.Error, error.Message); }

        var prev = ActiveRoute.Value;
        ActiveRoute.Value = state;
        try
        {
            return await native.CompleteSimpleAsync(model, messages, options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ActiveRoute.Value = prev;
        }
    }

    public IAsyncEnumerable<StreamEvent> StreamDeferred(DurableModel model, DurableDeferredHandle handle, CancellationToken cancellationToken) =>
        inner.StreamDeferred(model, handle, cancellationToken);
    public Task<AssistantMessage> FetchDeferredAsync(DurableModel model, DurableDeferredHandle handle, CancellationToken cancellationToken) =>
        inner.FetchDeferredAsync(model, handle, cancellationToken);
    public Task CancelDeferredAsync(DurableModel model, DurableDeferredHandle handle, CancellationToken cancellationToken) =>
        inner.CancelDeferredAsync(model, handle, cancellationToken);
    public IAsyncEnumerable<StreamEvent> StreamDeferred(DurableModel model, DurableDeferredHandle handle, DurableRequestOptions? options, CancellationToken cancellationToken) =>
        inner.StreamDeferred(model, handle, options, cancellationToken);
    public Task<AssistantMessage> FetchDeferredAsync(DurableModel model, DurableDeferredHandle handle, DurableRequestOptions? options, CancellationToken cancellationToken) =>
        inner.FetchDeferredAsync(model, handle, options, cancellationToken);
    public Task CancelDeferredAsync(DurableModel model, DurableDeferredHandle handle, DurableRequestOptions? options, CancellationToken cancellationToken) =>
        inner.CancelDeferredAsync(model, handle, options, cancellationToken);
    public ImmutableArray<JsonObjectValue> GetModelsOfType(string type, string? provider) => inner.GetModelsOfType(type, provider);
    public Task<ImmutableArray<JsonObjectValue>> GetAvailableOfTypeAsync(string type, string? provider, CancellationToken cancellationToken) =>
        inner.GetAvailableOfTypeAsync(type, provider, cancellationToken);
    public JsonObjectValue? GetModelOfType(string type, string provider, string id) => inner.GetModelOfType(type, provider, id);
    public Task<JsonObjectValue> ClassifyAsync(JsonObjectValue model, JsonObjectValue context, CancellationToken cancellationToken) =>
        inner.ClassifyAsync(model, context, cancellationToken);
    public Task<JsonObjectValue> ClassifyAsync(JsonObjectValue model, JsonObjectValue context, DurableRequestOptions? options, CancellationToken cancellationToken) =>
        inner.ClassifyAsync(model, context, options, cancellationToken);
    public Task<JsonObjectValue> GenerateImagesAsync(JsonObjectValue model, JsonObjectValue context, CancellationToken cancellationToken) =>
        inner.GenerateImagesAsync(model, context, cancellationToken);
    public Task<JsonObjectValue> GenerateImagesAsync(JsonObjectValue model, JsonObjectValue context, DurableRequestOptions? options, CancellationToken cancellationToken) =>
        inner.GenerateImagesAsync(model, context, options, cancellationToken);

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0) native.Dispose();
        return ValueTask.CompletedTask;
    }

    private PeerRouteState ResolveRoute(DurableModel model)
    {
        var slug = model.Provider[PeerModelCatalog.ProviderPrefix.Length..];
        var peer = network.Document.Peers.FirstOrDefault(p => string.Equals(p.Slug, slug, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Remote GPU peer \"{slug}\" is no longer configured.");
        if (!peer.UseRemoteGpuModels)
            throw new InvalidOperationException($"Remote GPU model sharing is disabled for peer \"{peer.Name}\".");
        var handle = network.GetPeerHandle(peer.Id);
        var baseUrl = $"{peer.BaseUrl.TrimEnd('/')}/v1/desk/local-models/{Uri.EscapeDataString(model.Id)}/v1";
        return new PeerRouteState(handle, baseUrl, model.Reasoning, model.Input.Contains("image"), (int)Math.Max(512, model.ContextWindow));
    }

    private ValueTask<IChatTransport?> RouteAsync(DurableModel model, DurableStreamOptions? streamOptions, CancellationToken cancellationToken)
    {
        var state = ActiveRoute.Value ?? throw new InvalidOperationException($"No active peer route for {model.Provider}/{model.Id}.");
        var metadata = JsonData.Parse(BuildMetadataJson(model.Provider, model.Id, model.Name, state.BaseUrl, state.ContextSize, state.Reasoning, state.Vision));
        double? maxTokens = streamOptions?.MaxTokens is { } cap && double.IsFinite(cap) && cap >= 1 ? Math.Min(cap, int.MaxValue) : null;
        var retention = streamOptions?.CacheRetention switch
        {
            "none" => CompletionsCacheRetention.None,
            "long" => CompletionsCacheRetention.Long,
            _ => CompletionsCacheRetention.Short,
        };
        var provider = NativeProviderFactory.CreateCatalogCompletions(
            model.Descriptor,
            state.BaseUrl,
            state.Handle.PlainToken,
            new CompletionsTranscriptProjectionOptions(
                Reasoning: state.Reasoning,
                SupportsDeveloperRole: false,
                ToolDeclarations: new())
            {
                ModelSupportsImages = state.Vision,
            },
            new CompletionsKeyAuthRequestOptions(
                MaxTokens: maxTokens,
                MaxTokensField: "max_tokens",
                SupportsStore: false,
                SupportsUsageInStreaming: true,
                SupportsReasoningEffort: state.Reasoning,
                CacheRetention: retention)
            {
                ThinkingBudgets = streamOptions?.ThinkingBudgets?.ToData(),
            },
            metadata,
            state.Handle.Handler,
            thinkingProfile: true);
        return ValueTask.FromResult<IChatTransport?>(new OwnedTransport(provider));
    }

    private static string BuildMetadataJson(string provider, string modelId, string name, string baseUrl, int context, bool reasoning, bool vision)
    {
        var input = new JsonArray("text");
        if (vision) input.Add("image");
        var root = new JsonObject
        {
            ["id"] = modelId,
            ["name"] = name,
            ["api"] = "openai-completions",
            ["provider"] = provider,
            ["baseUrl"] = baseUrl,
            ["reasoning"] = reasoning,
            ["input"] = input,
            ["contextWindow"] = context,
            ["maxTokens"] = context,
            ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0 },
            ["compat"] = new JsonObject
            {
                ["maxTokensField"] = "max_tokens",
                ["supportsStore"] = false,
                ["supportsDeveloperRole"] = false,
                ["supportsReasoningEffort"] = reasoning,
                ["supportsUsageInStreaming"] = true,
            },
        };
        if (reasoning)
        {
            root["thinkingLevelMap"] = new JsonObject
            {
                ["off"] = "none",
                ["minimal"] = "minimal",
                ["low"] = "low",
                ["medium"] = "medium",
                ["high"] = "high",
                ["xhigh"] = "xhigh",
            };
        }
        return root.ToJsonString();
    }

    private static AssistantMessage ErrorMessage(DurableModel model, StopReason reason, string text) =>
        new(model.Api, model.Provider, model.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), [], TokenUsage.Zero, reason,
            JsonFields.Empty.Set("errorMessage", JsonData.Parse(JsonSerializer.Serialize(text))));

    private sealed class OwnedTransport(NativeHttpModelProvider provider) : IChatTransport, IThinkingLevelTransport
    {
        public ImmutableArray<string> GetSupportedThinkingLevels(ModelDescriptor model) =>
            provider.Transport is IThinkingLevelTransport levels ? levels.GetSupportedThinkingLevels(model) : ["off"];

        public async IAsyncEnumerable<StreamEvent> StreamAsync(ChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            try
            {
                await foreach (var item in provider.Transport.StreamAsync(request, cancellationToken).ConfigureAwait(false))
                    yield return item;
            }
            finally
            {
                provider.Dispose();
            }
        }
    }
}
