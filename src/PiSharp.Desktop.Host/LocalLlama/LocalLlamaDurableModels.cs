// IDurableModels decorator routing local-llama/<id> requests through LocalLlamaManager (with on-demand GPU load,
// LRU idle eviction, and active-request leasing across the full streaming lifecycle).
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

namespace PiSharp.Desktop.Host.LocalLlama;

/// <summary>Intercepts <c>local-llama</c> chat model lookups and streams, leasing a managed <c>llama-server</c> instance per request.</summary>
internal sealed class LocalLlamaDurableModels : IDurableModels, IAsyncDisposable
{
    private static readonly AsyncLocal<LocalLlamaLease?> ActiveLease = new();

    private readonly IDurableModels inner;
    private readonly LocalLlamaManager manager;
    private readonly SocketsHttpHandler httpHandler;
    private readonly NativeDurableModels localNative;
    private int disposed;

    public LocalLlamaDurableModels(IDurableModels inner, LocalLlamaManager manager)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(manager);
        this.inner = inner;
        this.manager = manager;
        httpHandler = new SocketsHttpHandler { AllowAutoRedirect = false };
        localNative = new NativeDurableModels(new NativeDurableModelsOptions
        {
            Environment = null,
            ResolveApiKey = null,
            HttpHandler = httpHandler,
            HostTransport = RouteLeasedAsync,
        });
    }

    public DurableModel? GetModel(string provider, string modelId)
    {
        if (provider == LocalLlamaManager.ProviderId)
            return manager.FindConfig(modelId) is { } cfg ? ToDurableModel(cfg) : null;
        return inner.GetModel(provider, modelId);
    }

    public async IAsyncEnumerable<StreamEvent> StreamSimple(DurableModel model, ImmutableArray<ChordJson> messages, DurableStreamOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (model.Provider != LocalLlamaManager.ProviderId)
        {
            await foreach (var item in inner.StreamSimple(model, messages, options, cancellationToken).ConfigureAwait(false))
                yield return item;
            yield break;
        }

        LocalLlamaLease? lease = null;
        StopReason failReason = StopReason.Error;
        string? failText = null;
        try
        {
            lease = await manager.AcquireLeaseAsync(model.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            failReason = StopReason.Aborted;
            failText = "Request was aborted.";
        }
        catch (Exception error)
        {
            failText = error.Message;
        }
        if (lease is null)
        {
            yield return new StreamError(failReason, ErrorMessage(model, failReason, failText ?? "Failed to acquire local model."));
            yield break;
        }

        await using (lease.ConfigureAwait(false))
        {
            var previous = ActiveLease.Value;
            ActiveLease.Value = lease;
            try
            {
                await foreach (var item in localNative.StreamSimple(model, messages, options, cancellationToken).ConfigureAwait(false))
                    yield return item;
            }
            finally
            {
                ActiveLease.Value = previous;
            }
        }
    }

    public async Task<AssistantMessage> CompleteSimpleAsync(DurableModel model, ImmutableArray<ChordJson> messages, DurableStreamOptions? options,
        CancellationToken cancellationToken)
    {
        if (model.Provider != LocalLlamaManager.ProviderId)
            return await inner.CompleteSimpleAsync(model, messages, options, cancellationToken).ConfigureAwait(false);

        LocalLlamaLease lease;
        try
        {
            lease = await manager.AcquireLeaseAsync(model.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ErrorMessage(model, StopReason.Aborted, "Request was aborted.");
        }
        catch (Exception error)
        {
            return ErrorMessage(model, StopReason.Error, error.Message);
        }

        await using (lease.ConfigureAwait(false))
        {
            var previous = ActiveLease.Value;
            ActiveLease.Value = lease;
            try
            {
                return await localNative.CompleteSimpleAsync(model, messages, options, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ActiveLease.Value = previous;
            }
        }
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

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            localNative.Dispose();
            httpHandler.Dispose();
        }
        return ValueTask.CompletedTask;
    }

    private ValueTask<IChatTransport?> RouteLeasedAsync(DurableModel model, DurableStreamOptions? streamOptions, CancellationToken cancellationToken)
    {
        var lease = ActiveLease.Value
            ?? throw new InvalidOperationException($"No active llama-server lease for local model \"{model.Id}\".");
        var baseUrl = lease.BaseUrl.ToString().TrimEnd('/');
        var metadata = JsonData.Parse(BuildMetadataJson(lease.Config, baseUrl));
        var images = !string.IsNullOrWhiteSpace(lease.Config.MmprojPath);
        double? maxTokens = streamOptions?.MaxTokens is { } cap && double.IsFinite(cap) && cap >= 1
            ? Math.Min(cap, int.MaxValue)
            : null;
        var retention = streamOptions?.CacheRetention switch
        {
            "none" => CompletionsCacheRetention.None,
            "long" => CompletionsCacheRetention.Long,
            _ => CompletionsCacheRetention.Short,
        };
        var provider = NativeProviderFactory.CreateCatalogCompletions(
            model.Descriptor,
            baseUrl,
            lease.ApiKey,
            new CompletionsTranscriptProjectionOptions(
                Reasoning: lease.Config.Reasoning,
                SupportsDeveloperRole: false,
                ToolDeclarations: new())
            {
                ModelSupportsImages = images,
            },
            new CompletionsKeyAuthRequestOptions(
                MaxTokens: maxTokens,
                MaxTokensField: "max_tokens",
                SupportsStore: false,
                SupportsUsageInStreaming: true,
                SupportsReasoningEffort: lease.Config.Reasoning,
                CacheRetention: retention)
            {
                ThinkingBudgets = streamOptions?.ThinkingBudgets?.ToData(),
            },
            metadata,
            httpHandler,
            thinkingProfile: true);
        return ValueTask.FromResult<IChatTransport?>(new OwnedTransport(provider));
    }

    private static DurableModel ToDurableModel(LocalLlamaModelConfig cfg)
    {
        const string placeholderBase = "http://127.0.0.1/v1";
        var wire = ChordJson.Parse(BuildMetadataJson(cfg, placeholderBase)) as JsonObjectValue;
        var input = !string.IsNullOrWhiteSpace(cfg.MmprojPath)
            ? ImmutableArray.Create("text", "image")
            : ImmutableArray.Create("text");
        var context = Math.Max(512, cfg.ContextSize);
        return new DurableModel
        {
            Id = cfg.Id,
            Name = string.IsNullOrWhiteSpace(cfg.Name) ? cfg.Id : cfg.Name,
            Api = "openai-completions",
            Provider = LocalLlamaManager.ProviderId,
            BaseUrl = placeholderBase,
            Reasoning = cfg.Reasoning,
            Input = input,
            ContextWindow = context,
            MaxTokens = context,
            Wire = wire,
        };
    }

    private static string BuildMetadataJson(LocalLlamaModelConfig cfg, string baseUrl)
    {
        var input = new JsonArray("text");
        if (!string.IsNullOrWhiteSpace(cfg.MmprojPath)) input.Add("image");
        var context = Math.Max(512, cfg.ContextSize);
        var root = new JsonObject
        {
            ["id"] = cfg.Id,
            ["name"] = string.IsNullOrWhiteSpace(cfg.Name) ? cfg.Id : cfg.Name,
            ["api"] = "openai-completions",
            ["provider"] = LocalLlamaManager.ProviderId,
            ["baseUrl"] = baseUrl,
            ["reasoning"] = cfg.Reasoning,
            ["input"] = input,
            ["contextWindow"] = context,
            ["maxTokens"] = context,
            ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0 },
            ["compat"] = new JsonObject
            {
                ["maxTokensField"] = "max_tokens",
                ["supportsStore"] = false,
                ["supportsDeveloperRole"] = false,
                ["supportsReasoningEffort"] = cfg.Reasoning,
                ["supportsUsageInStreaming"] = true,
            },
        };
        if (cfg.Reasoning)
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
