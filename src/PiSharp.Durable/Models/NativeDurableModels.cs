// Pi 06a466935536f8c9bcacb2d5efc0fc021be1bdff (MIT): packages/ai/src/models.ts (createModels, setProvider, getModels/getModel,
// applyAuth, streamSimple, completeSimple, streamDeferred, fetchDeferred, cancelDeferred), packages/ai/src/api/lazy.ts (lazyStream: setup
// failures end the stream with an error message), packages/ai/src/auth/helpers.ts (envApiKeyAuth: a stored key, else the first set
// variable) and packages/ai/src/env-api-keys.ts. The provider set is pi-ai's builtinProviders() with their catalog shards; requests run
// over PiSharp.AI's native transports (see NativeModelRoutes).
// Re-pinned from Pi v1.1.0 (abe508e1) in work list area d: models.ts' only change since, a refresh context's baseUrl, touches none of these.
// The same file's getModelsOfType, getAvailableOfType, getModelOfType, classify and generateImages, which pi-durable 1.2.0's code mode calls
// for scripts' models.* (work list area d), run over PiSharp.AI's ModelOperationsRegistry (the coding agent's port of the same functions) with
// the registered providers' catalogs.
// Pi v1.5.0 sync (area model-requests): a request's identity reaches its ChatRequest (pi-ai's StreamOptions.identity, adc5fa9f8), and its
// onPayload (pi-ai's StreamOptions.onPayload, which pi-durable 1.5.0's beforeProviderRequest hook uses, d280e1ffa) applies to the JSON
// request bodies of its native routes, and of its host routes whose HTTP handler is wrapped for it (PayloadHandler). PiSharp.AI's own
// payload hooks are per transport and fixed when the transport is built, so they cannot carry a per-request callback.
// Pi v1.5.0 sync (area telemetry): as pi-ai's Models does (models.ts' observeModelRequest around lazyStream, 2ec55d808), a request with
// telemetry records one pi.ai.request span around the whole stream, setup failures included, and a deferred poll (streamDeferred,
// fetchDeferred) one pi.ai.poll span, through PiSharp.AI's AiTelemetry; cancelDeferred records none. The request's ChatRequest carries no
// span, so the chat run does not record a second one. A failing telemetry adapter never changes a request: observation stops and its span
// settles. Classifier and image calls forward the span with their options; as pi-ai's, they record no span of their own.
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using PiSharp.AI;
using PiSharp.AI.Catalogs;
using PiSharp.AI.ModelOperations;
using PiSharp.AI.Providers;
using PiSharp.Contracts;
using PiSharp.Contracts.ModelOperations;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Internal.PiAi;
using PiSharp.Telemetry;

namespace PiSharp.Durable;

/// <summary>Options of <see cref="NativeDurableModels"/>.</summary>
public sealed record NativeDurableModelsOptions
{
    /// <summary>The built-in providers to register (pi-ai <c>setProvider</c> for each); null registers every built-in provider with a
    /// catalog. Unknown ids are refused.</summary>
    public IReadOnlyCollection<string>? Providers { get; init; }

    /// <summary>Host catalogs (a models.json layer, a remote catalog); each registers its provider and replaces that provider's built-in
    /// catalog.</summary>
    public IReadOnlyList<FrozenModelCatalog>? Catalogs { get; init; }

    /// <summary>Reads one environment variable for the provider key lookup; an empty value is absent. Null: no environment keys. The
    /// portable core never reads the process environment itself (as PiSharp.AI's <see cref="ProviderEnvironmentKeys"/>), so a host that
    /// wants pi-ai's process.env behavior passes System.Environment's GetEnvironmentVariable.</summary>
    public Func<string, string?>? Environment { get; init; }

    /// <summary>
    /// The host's API key for a request (a stored credential, an OAuth access token): consulted first, as pi-ai's stored credential
    /// wins over the environment. Null or empty falls back to the provider's environment variables.
    /// </summary>
    public Func<DurableModel, CancellationToken, ValueTask<string?>>? ResolveApiKey { get; init; }

    /// <summary>The HTTP handler every request is sent through; caller-owned. Null: a handler owned by the instance (redirects off).</summary>
    public HttpMessageHandler? HttpHandler { get; init; }

    /// <summary>
    /// The host's own route for a request (the CLI adapter's live routes: per-request auth such as GitHub Copilot token exchange, OpenAI
    /// Codex OAuth, Amazon Bedrock and Google Vertex ambient credentials, Azure endpoint configuration, stored OAuth, models.json providers
    /// and headers), consulted before the native routes and before the provider check. A returned transport streams the request with this
    /// adapter's request shaping (the transcript, the thinking level clamped to the transport's <see cref="IThinkingLevelTransport"/> levels,
    /// the session ID) and its <c>TimeoutMs</c> idle deadline; the host applies the other options when it builds the transport (an output cap
    /// or cache retention other than the model's main request selects its summary route). Null falls back to the native routes. The
    /// transport stays host-owned; a throw is the stream's setup error.
    /// </summary>
    public Func<DurableModel, DurableStreamOptions?, CancellationToken, ValueTask<IChatTransport?>>? HostTransport { get; init; }

    /// <summary>Clock of request timestamps, <c>durationMs</c> and the <c>timeoutMs</c> deadline; default <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>
    /// The models of every type and the classifier and image calls behind <see cref="IDurableModels.GetModelsOfType"/>,
    /// <see cref="IDurableModels.ClassifyAsync"/> and <see cref="IDurableModels.GenerateImagesAsync"/> (code mode's <c>models.*</c>): a host's
    /// registry, with its own credentials. Null: the registered providers' catalogs with pi-ai's built-in classifier and image APIs, whose
    /// auth is a provider's environment variable read through <see cref="Environment"/> (<see cref="ResolveApiKey"/> resolves chat models
    /// only).
    /// </summary>
    public ModelOperationsRegistry? ModelOperations { get; init; }

    /// <summary>Default identity for every request. Request identity overrides individual fields; null adds no attribution.</summary>
    public ClientIdentity? Identity { get; init; }
}

/// <summary>
/// Production <see cref="IDurableModels"/> over PiSharp.AI (a port of pi-ai <c>createModels()</c> with the built-in providers registered).
/// Models come from the built-in catalog shards (or host catalogs); API keys come from <see cref="NativeDurableModelsOptions.ResolveApiKey"/>,
/// else the provider's environment variables read through <see cref="NativeDurableModelsOptions.Environment"/>. Each request binds the model's native protocol with that key and streams through
/// <see cref="ChatClient"/>, so a request failure always ends the stream with an <c>error</c> or <c>aborted</c> message.
/// </summary>
/// <remarks>
/// <para>Streams <c>openai-completions</c>, <c>openai-responses</c>, <c>anthropic-messages</c>, <c>google-generative-ai</c>,
/// <c>mistral-conversations</c> and <c>pi-messages</c> models. Providers whose auth resolves per request (github-copilot, openai-codex,
/// amazon-bedrock, google-vertex, cloudflare-workers-ai, cloudflare-ai-gateway, azure) and Anthropic OAuth or auth tokens need the
/// host's authentication: a host routes them with <see cref="NativeDurableModelsOptions.HostTransport"/> (PiSharp.Cli's durable adapter
/// does, P12); without a host route their requests end with an error naming the gap.</para>
/// <para><see cref="DurableStreamOptions"/> mapping. Supported: <c>Reasoning</c> (clamped to the model's levels; null is <c>off</c>),
/// <c>SessionId</c>, <c>Headers</c>, <c>CacheRetention</c>, <c>MaxTokens</c> (default the model's <c>maxTokens</c>), <c>Metadata.user_id</c>
/// (anthropic-messages), and <c>TimeoutMs</c>, which this adapter enforces as an idle deadline (no event for that long ends the request
/// with <c>error</c> "Request timed out."). <c>MaxRetries</c> and <c>MaxRetryDelayMs</c> reach google-generative-ai only; the other
/// native transports make one attempt, so durable generation retries own retrying. Unsupported: <c>Transport</c> (only openai-codex
/// reads it upstream), other <c>Metadata</c> fields (no upstream provider reads them) and <c>Deferred</c> (no pi-ai 1.2.0 provider
/// implements deferred responses; the request runs in the foreground, as upstream providers without deferred support do). The output cap
/// is reduced to the estimated remaining context, reserving 4096 tokens as pi-ai <c>clampMaxTokensToContext</c> does.</para>
/// </remarks>
public sealed class NativeDurableModels : IDurableModels, IDisposable
{
    private readonly ImmutableDictionary<string, FrozenModelCatalog?> providers;
    private readonly Func<string, string?> environment;
    private readonly Func<DurableModel, CancellationToken, ValueTask<string?>>? resolveApiKey;
    private readonly Func<DurableModel, DurableStreamOptions?, CancellationToken, ValueTask<IChatTransport?>>? hostTransport;
    private readonly HttpMessageHandler handler;
    private readonly bool ownsHandler;
    private readonly TimeProvider time;
    private readonly ModelCache models = new();
    private readonly Lazy<ModelOperationsRegistry> operations;
    private readonly ClientIdentity? identity;
    private readonly HttpMessageInvoker operationHttp;
    private int disposed;

    /// <summary>Creates the collection.</summary>
    public NativeDurableModels(NativeDurableModelsOptions? options = null)
    {
        options ??= new();
        var builder = ImmutableDictionary.CreateBuilder<string, FrozenModelCatalog?>(StringComparer.Ordinal);
        foreach (var id in options.Providers ?? DurableBuiltinCatalog.Providers)
        {
            ArgumentNullException.ThrowIfNull(id);
            if (!DurableBuiltinCatalog.Providers.Contains(id, StringComparer.Ordinal)) throw new ArgumentException($"Unknown built-in provider: {id}", nameof(options));
            builder[id] = null; // Loaded on first use.
        }
        foreach (var catalog in options.Catalogs ?? [])
        {
            ArgumentNullException.ThrowIfNull(catalog);
            builder[catalog.Provider] = catalog;
        }
        providers = builder.ToImmutable();
        environment = options.Environment ?? (_ => null);
        resolveApiKey = options.ResolveApiKey;
        hostTransport = options.HostTransport;
        identity = options.Identity;
        // Disposing the wrapper disposes the inner handler; a caller-owned handler's wrapper is never disposed.
        handler = new PayloadHandler(options.HttpHandler ?? new SocketsHttpHandler { AllowAutoRedirect = false });
        ownsHandler = options.HttpHandler is null;
        operationHttp = new HttpMessageInvoker(handler, disposeHandler: false);
        time = options.TimeProvider ?? TimeProvider.System;
        var host = options.ModelOperations;
        operations = new(() => host ?? ModelOperationsRegistry.CreateBuiltin(
            providers.Keys.Order(StringComparer.Ordinal).Select(Catalog).OfType<FrozenModelCatalog>(), EnvironmentAuthAsync));
    }

    /// <summary>The registered provider ids, in ordinal order (pi-ai <c>getProviders</c>).</summary>
    public IReadOnlyList<string> Providers => [.. providers.Keys.Order(StringComparer.Ordinal)];

    /// <summary>The environment variables that may hold <paramref name="provider"/>'s API key, in lookup order; empty for a provider without
    /// one (pi-ai <c>getApiKeyEnvVars</c>; for anthropic only <c>ANTHROPIC_API_KEY</c> is used here).</summary>
    public static IReadOnlyList<string> ApiKeyVariables(string provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider == "anthropic") return [ProviderEnvironmentKeys.AnthropicApiKey];
        return ProviderEnvironmentKeys.GetApiKeyVariables(provider) ?? [];
    }

    /// <summary>Whether this adapter can stream <paramref name="model"/> (its API has a native route and its provider needs no host auth).</summary>
    public static bool Supports(DurableModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return NativeModelRoutes.Supports(model.Provider, model.Api);
    }

    /// <summary>The chat models of one registered provider, or of every registered provider (pi-ai <c>getModels</c>); a catalog that fails to
    /// load yields no models.</summary>
    public IReadOnlyList<DurableModel> GetModels(string? provider = null)
    {
        if (provider is not null) return Catalog(provider) is { } catalog ? models.Of(catalog) : [];
        return [.. providers.Keys.Order(StringComparer.Ordinal).SelectMany(id => Catalog(id) is { } catalog ? models.Of(catalog) : [])];
    }

    /// <inheritdoc/>
    public DurableModel? GetModel(string provider, string modelId)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(modelId);
        return GetModels(provider).FirstOrDefault(model => model.Id == modelId);
    }

    /// <summary>A catalog row as a <see cref="DurableModel"/> carrying its wire JSON.</summary>
    internal static DurableModel FromCatalog(FrozenCatalogModel model)
    {
        var raw = model.Raw.Value;
        double Number(string name) => raw.TryGetProperty(name, out var value) && value.TryGetDouble(out var number) ? number : 0;
        var wire = (JsonObjectValue)Chord.JsonValue.FromData(model.Raw);
        return new DurableModel
        {
            Id = model.Id, Name = model.Name, Api = model.DeclaredApi, Provider = model.Provider, BaseUrl = model.BaseUrl,
            Reasoning = raw.TryGetProperty("reasoning", out var reasoning) && reasoning.ValueKind == System.Text.Json.JsonValueKind.True,
            Input = [.. raw.GetProperty("input").EnumerateArray().Select(value => value.GetString()!)],
            ContextWindow = Number("contextWindow"), MaxTokens = Number("maxTokens"),
            InputLimits = DurableModelInputLimits.FromJson(wire.TryGetValue("inputLimits", out var limits) ? limits : null),
            Wire = wire,
        };
    }

    private FrozenModelCatalog? Catalog(string provider)
    {
        if (!providers.TryGetValue(provider, out var catalog)) return null;
        if (catalog is not null) return catalog;
        try { return DurableBuiltinCatalog.Get(provider); }
        catch (Exception error) when (error is InvalidOperationException or CatalogReadException) { return null; }
    }

    // ─── Models of every type, classify and generateImages (Pi v1.2.0, code mode's models.*) ───

    /// <summary>models.ts auth for the classifier and image calls: an explicit key, else the provider's first environment variable that is
    /// set; null when the provider has none (not configured).</summary>
    private ValueTask<ProviderAuthResult?> EnvironmentAuthAsync(ProviderAuthRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.IsNullOrEmpty(request.ApiKey)) return ValueTask.FromResult<ProviderAuthResult?>(new ProviderAuthResult(request.ApiKey));
        foreach (var name in ApiKeyVariables(request.Provider))
            if (environment(name) is { Length: > 0 } key) return ValueTask.FromResult<ProviderAuthResult?>(new ProviderAuthResult(key));
        return ValueTask.FromResult<ProviderAuthResult?>(null);
    }

    private static ModelType TypeOf(string type) => type switch
    {
        "chat" => ModelType.Chat,
        "image" => ModelType.Image,
        "classifier" => ModelType.Classifier,
        _ => throw new ArgumentException($"Unknown model type {type}", nameof(type)),
    };

    private static JsonObjectValue Json(OperationModel model) => (JsonObjectValue)Chord.JsonValue.FromData(model.ToJson());

    /// <inheritdoc/>
    public ImmutableArray<JsonObjectValue> GetModelsOfType(string type, string? provider) =>
        [.. operations.Value.GetModelsOfType(TypeOf(type), provider).Select(Json)];

    /// <inheritdoc/>
    public async Task<ImmutableArray<JsonObjectValue>> GetAvailableOfTypeAsync(string type, string? provider, CancellationToken cancellationToken) =>
        [.. (await operations.Value.GetAvailableOfTypeAsync(TypeOf(type), provider, cancellationToken).ConfigureAwait(false)).Select(Json)];

    /// <inheritdoc/>
    public JsonObjectValue? GetModelOfType(string type, string provider, string id) =>
        operations.Value.GetModelOfType(TypeOf(type), provider, id) is { } model ? Json(model) : null;

    /// <inheritdoc/>
    public Task<JsonObjectValue> ClassifyAsync(JsonObjectValue model, JsonObjectValue context, CancellationToken cancellationToken) =>
        ClassifyAsync(model, context, null, cancellationToken);

    /// <inheritdoc/>
    public async Task<JsonObjectValue> ClassifyAsync(JsonObjectValue model, JsonObjectValue context, DurableRequestOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(context);
        ClassifierModel classifier;
        ClassifierContext parsed;
        try
        {
            classifier = OperationModel.FromJson(model.ToData()) as ClassifierModel ?? throw new FormatException("The model is not a classifier model.");
            parsed = ModelOperationJson.ParseClassifierContext(context.ToData().Value);
        }
        catch (Exception error) when (error is FormatException or ArgumentException or InvalidOperationException)
        {
            return DurableModelOperations.ClassifierError(model, error.Message, cancellationToken.IsCancellationRequested);
        }
        var request = new ClassifierOptions
        {
            Telemetry = options?.Telemetry, Identity = ClientIdentities.Merge(identity, options?.Identity),
            Http = operationHttp, TimeProvider = time,
        };
        var result = await operations.Value.ClassifyAsync(classifier, parsed, request, cancellationToken).ConfigureAwait(false);
        return (JsonObjectValue)Chord.JsonValue.FromData(ModelOperationJson.WriteClassifierResult(result));
    }

    /// <inheritdoc/>
    public Task<JsonObjectValue> GenerateImagesAsync(JsonObjectValue model, JsonObjectValue context, CancellationToken cancellationToken) =>
        GenerateImagesAsync(model, context, null, cancellationToken);

    /// <inheritdoc/>
    public async Task<JsonObjectValue> GenerateImagesAsync(JsonObjectValue model, JsonObjectValue context, DurableRequestOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(context);
        ImageModel image;
        ImagesContext parsed;
        try
        {
            image = OperationModel.FromJson(model.ToData()) as ImageModel ?? throw new FormatException("The model is not an image model.");
            parsed = ModelOperationJson.ParseImagesContext(context.ToData().Value);
        }
        catch (Exception error) when (error is FormatException or ArgumentException or InvalidOperationException)
        {
            return DurableModelOperations.ImagesError(model, error.Message, cancellationToken.IsCancellationRequested);
        }
        var request = new ImagesOptions
        {
            Telemetry = options?.Telemetry, Identity = ClientIdentities.Merge(identity, options?.Identity),
            Http = operationHttp, TimeProvider = time,
        };
        var result = await operations.Value.GenerateImagesAsync(image, parsed, request, cancellationToken).ConfigureAwait(false);
        return (JsonObjectValue)Chord.JsonValue.FromData(ModelOperationJson.WriteAssistantImages(result));
    }

    /// <inheritdoc/>
    public IAsyncEnumerable<StreamEvent> StreamSimple(DurableModel model, ImmutableArray<Chord.JsonValue> messages, DurableStreamOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (identity is not null) options = (options ?? new DurableStreamOptions()) with { Identity = ClientIdentities.Merge(identity, options?.Identity) };
        var stream = StreamAsync(model, messages, options, cancellationToken);
        return options?.Telemetry is { } telemetry ? ObserveAsync(stream, model, telemetry, options.Reasoning, poll: false) : stream;
    }

    /// <summary>pi-ai's <c>observeModelRequest</c> around a lazy stream: a <c>pi.ai.request</c> (<c>pi.ai.poll</c>) span under
    /// <paramref name="telemetry"/> from the stream's start to its end, fed every event and the final message, or none when the reader stops
    /// early. A throwing adapter ends the observation and settles the span; the stream is unchanged.</summary>
    private async IAsyncEnumerable<StreamEvent> ObserveAsync(IAsyncEnumerable<StreamEvent> events, DurableModel model, ITelemetrySpan telemetry,
        string? reasoning, bool poll, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        AiRequestObserver? observer;
        try { observer = AiTelemetry.ObserveModelRequest(model.Descriptor, telemetry, reasoning, poll, time); }
        catch (Exception) { observer = null; }
        AssistantMessage? final = null;
        try
        {
            await foreach (var value in events.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (observer is not null)
                {
                    try { observer.OnEvent(value); }
                    catch (Exception)
                    {
                        Settle(observer, null);
                        observer = null;
                    }
                }
                if (value is StreamTerminalEvent terminal) final = terminal.Message;
                yield return value;
            }
        }
        finally
        {
            if (observer is not null) Settle(observer, final);
        }

        static void Settle(AiRequestObserver observer, AssistantMessage? message)
        {
            try { observer.OnResult(message); }
            catch (Exception) { /* The span settled in OnResult's own finally; the failure is the adapter's. */ }
        }
    }

    private async IAsyncEnumerable<StreamEvent> StreamAsync(DurableModel model, ImmutableArray<Chord.JsonValue> messages, DurableStreamOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var timestamp = time.GetUtcNow().ToUnixTimeMilliseconds();
        Prepared? prepared = null;
        string? failure = null;
        try { prepared = await PrepareAsync(model, messages, options, timestamp, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { failure = "Request was aborted"; }
        catch (Exception error) { failure = error.Message; }
        if (prepared is null)
        {
            // lazyStream: a setup failure (unknown provider, missing auth, unroutable API, invalid transcript) is the stream's error event.
            var reason = cancellationToken.IsCancellationRequested ? StopReason.Aborted : StopReason.Error;
            yield return new StreamError(reason, ErrorMessage(model, timestamp, reason, failure ?? "Request failed"));
            yield break;
        }
        using var provider = prepared.Provider;
        using var deadline = new CancellationTokenSource(Timeout.InfiniteTimeSpan, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var idle = options?.TimeoutMs is { } milliseconds && double.IsFinite(milliseconds) && milliseconds > 0
            ? TimeSpan.FromMilliseconds(Math.Min(milliseconds, int.MaxValue)) : (TimeSpan?)null;
        var client = new ChatClient(prepared.Transport) { TimeProvider = time };
        // The run's producer starts here and carries the payload scope to every HTTP send of this request.
        var started = PayloadHandler.Start(options?.OnPayload is { } onPayload ? new PayloadScope(onPayload, model) : null,
            () => client.StartWithAbortSettlementAsync(prepared.Request, linked.Token, timestamp));
        await using var run = await started.ConfigureAwait(false);
        await using var events = run.ReadEventsAsync().GetAsyncEnumerator(CancellationToken.None);
        while (true)
        {
            // The deadline runs only while waiting for the next event, never while the caller handles one.
            if (idle is { } span) deadline.CancelAfter(span);
            if (!await events.MoveNextAsync().ConfigureAwait(false)) yield break;
            if (idle is not null && !deadline.IsCancellationRequested) deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            var value = events.Current;
            if (value is StreamTerminalEvent terminal)
            {
                if (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested && terminal.Reason == StopReason.Aborted)
                    value = TimedOut(terminal);
                yield return value;
                yield break;
            }
            yield return value;
        }
    }

    /// <summary>An idle deadline that cancelled the request: an <c>error</c> (retryable) instead of a caller abort, as an SDK timeout is.</summary>
    private static StreamError TimedOut(StreamTerminalEvent terminal)
    {
        var properties = (terminal.Message.ExtraProperties ?? JsonFields.Empty).Set("errorMessage", JsonData.Parse("\"Request timed out.\""));
        return new StreamError(StopReason.Error, terminal.Message with { StopReason = StopReason.Error, ExtraProperties = properties })
        { IsRetryableTransportFailure = true };
    }

    /// <summary>A prepared request: the transport it streams through, the native provider that owns it (null for a host route) and the
    /// request.</summary>
    private sealed record Prepared(IChatTransport Transport, NativeHttpModelProvider? Provider, ChatRequest Request);

    /// <summary>pi-ai <c>applyAuth</c> and the provider's <c>streamSimple</c> setup: provider, catalog row, key, binding, level.</summary>
    private async Task<Prepared> PrepareAsync(DurableModel model, ImmutableArray<Chord.JsonValue> messages, DurableStreamOptions? options,
        long timestamp, CancellationToken cancellationToken)
    {
        if (hostTransport is not null && await hostTransport(model, options, cancellationToken).ConfigureAwait(false) is { } routed)
        {
            var levels = routed is IThinkingLevelTransport capability ? capability.GetSupportedThinkingLevels(model.Descriptor) : ["off"];
            var hosted = ThinkingLevels.Clamp(levels, options?.Reasoning ?? "off");
            return new(routed, null, new ChatRequest(model.Descriptor, Transcript(messages), timestamp)
            {
                ThinkingLevel = hosted, SessionId = options?.SessionId, ServiceTier = options?.ServiceTier, Identity = options?.Identity,
            });
        }
        if (!providers.ContainsKey(model.Provider)) throw new InvalidOperationException($"Unknown provider: {model.Provider}");
        var metadata = Metadata(model);
        var descriptor = model.Descriptor;
        if (!NativeModelRoutes.Supports(model.Provider, model.Api))
            throw new NotSupportedException(NativeModelRoutes.Apis.Contains(model.Api)
                ? $"Provider {model.Provider} needs host authentication that NativeDurableModels does not provide"
                : $"The {model.Api} API of provider {model.Provider} has no durable route in PiSharp yet");
        var transcript = Transcript(messages);
        var key = await ApiKeyAsync(model, cancellationToken).ConfigureAwait(false);
        var raw = metadata.Value;
        var maximum = options?.MaxTokens is { } requested && double.IsFinite(requested) && requested >= 1
            ? (int)Math.Min(Math.Floor(requested), int.MaxValue)
            : raw.TryGetProperty("maxTokens", out var cap) && cap.TryGetDouble(out var modelCap) && modelCap >= 1 ? (int)Math.Min(modelCap, int.MaxValue) : 4096;
        var contextWindow = raw.TryGetProperty("contextWindow", out var window) && window.TryGetDouble(out var size) ? size : model.ContextWindow;
        var available = contextWindow > 0 ? Math.Max(1, contextWindow - PiAiEstimate.EstimateContextTokens(messages) - 4096) : int.MaxValue;
        int Clamp(int value) => (int)Math.Min(value, Math.Floor(available));
        maximum = Clamp(maximum);
        var settings = Settings(options, maximum);
        var provider = NativeModelRoutes.Bind(descriptor, metadata, key, settings, handler);
        try
        {
            var level = ThinkingLevels.Clamp(provider.GetSupportedThinkingLevels(descriptor), options?.Reasoning ?? "off");
            var thinkingCap = Clamp(NativeModelRoutes.ThinkingCap(raw, model.Api, level, maximum, options?.ThinkingBudgets));
            if (thinkingCap != maximum)
            {
                provider.Dispose();
                provider = NativeModelRoutes.Bind(descriptor, metadata, key, settings with { MaxTokens = thinkingCap }, handler);
            }
            var request = new ChatRequest(descriptor, transcript, timestamp)
            {
                ThinkingLevel = level, SessionId = options?.SessionId, ServiceTier = options?.ServiceTier, Identity = options?.Identity,
            };
            return new(provider.Transport, provider, request);
        }
        catch
        {
            provider.Dispose();
            throw;
        }
    }

    /// <summary>The request settings of <paramref name="options"/> at output cap <paramref name="maximum"/>.</summary>
    internal static NativeRouteSettings Settings(DurableStreamOptions? options, int maximum) => new()
    {
        MaxTokens = maximum,
        ThinkingBudgets = options?.ThinkingBudgets?.ToData(),
        CacheRetention = options?.CacheRetention is "none" or "long" ? options.CacheRetention : "short",
        Headers = options?.Headers,
        UserId = options?.Metadata is { } metadata && metadata.TryGetValue("user_id", out var user) && user is JsonStringValue text ? text.Value : null,
        MaxRetries = options?.MaxRetries,
        MaxRetryDelayMs = options?.MaxRetryDelayMs,
    };

    /// <summary>The model's catalog row: its wire JSON, else the registered catalog's row, with the model's own <c>baseUrl</c> (pi-ai
    /// streams at <c>model.baseUrl</c>).</summary>
    private JsonData Metadata(DurableModel model)
    {
        var wire = model.Wire;
        if (wire is null)
        {
            var catalog = Catalog(model.Provider);
            if (catalog is null || !catalog.TryGetModel(CatalogModelType.Chat, model.Id, out var row))
                throw new InvalidOperationException($"Unknown model: {model.Provider}/{model.Id}");
            wire = (JsonObjectValue)Chord.JsonValue.FromData(row.Raw);
        }
        if (model.BaseUrl.Length > 0 && !(wire.TryGetValue("baseUrl", out var url) && url is JsonStringValue text && text.Value == model.BaseUrl))
            wire = wire.SetItem("baseUrl", model.BaseUrl);
        return wire.ToData();
    }

    /// <summary>pi-ai wire messages as transcript entries (the system prompt and tools ride in system messages).</summary>
    internal static ImmutableArray<TranscriptEntry> Transcript(ImmutableArray<Chord.JsonValue> messages)
    {
        if (messages.IsDefault) throw new ArgumentException("The transcript is missing.");
        return [.. messages.Select((message, index) => message is JsonObjectValue body && body.TryGetValue("role", out var role) &&
            role is JsonStringValue name && name.Value.Length > 0
                ? new TranscriptEntry(name.Value, body.ToData())
                : throw new ArgumentException($"Transcript message {index} has no role."))];
    }

    /// <summary>envApiKeyAuth: the host's key, else the first set variable of the provider.</summary>
    private async ValueTask<string> ApiKeyAsync(DurableModel model, CancellationToken cancellationToken)
    {
        if (resolveApiKey is not null && await resolveApiKey(model, cancellationToken).ConfigureAwait(false) is { Length: > 0 } stored) return stored;
        foreach (var name in ApiKeyVariables(model.Provider))
            if (ProviderEnvironmentKeys.Value(environment, name) is { } value) return value;
        if (model.Provider == "anthropic" && (ProviderEnvironmentKeys.Value(environment, ProviderEnvironmentKeys.AnthropicOAuthToken) is not null ||
            ProviderEnvironmentKeys.Value(environment, ProviderEnvironmentKeys.AnthropicAuthToken) is not null))
            throw new InvalidOperationException("Provider is not configured: anthropic (ANTHROPIC_OAUTH_TOKEN and ANTHROPIC_AUTH_TOKEN need the " +
                "host's Anthropic authentication; set ANTHROPIC_API_KEY)");
        throw new InvalidOperationException($"Provider is not configured: {model.Provider}");
    }

    /// <summary>lazy.ts createSetupErrorMessage.</summary>
    internal static AssistantMessage ErrorMessage(DurableModel model, long timestamp, StopReason reason, string text) =>
        new(model.Api, model.Provider, model.Id, timestamp, [], TokenUsage.Zero, reason,
            JsonFields.Empty.Set("errorMessage", JsonData.Parse(JsonSerializer.Serialize(text))));

    /// <inheritdoc/>
    public async Task<AssistantMessage> CompleteSimpleAsync(DurableModel model, ImmutableArray<Chord.JsonValue> messages, DurableStreamOptions? options,
        CancellationToken cancellationToken)
    {
        StreamTerminalEvent? final = null;
        await foreach (var value in StreamSimple(model, messages, options, cancellationToken).ConfigureAwait(false))
            if (value is StreamTerminalEvent terminal) final = terminal;
        if (final is null) throw new InvalidOperationException("The stream ended without a terminal event.");
        return final.IsRetryableTransportFailure && !final.Message.IsRetryableTransportFailure
            ? final.Message with { IsRetryableTransportFailure = true }
            : final.Message;
    }

    /// <summary>pi-ai <c>streamDeferred</c>: no PiSharp.AI transport implements deferred responses (nor does any pi-ai 1.2.0 provider but the faux test provider), so the
    /// stream ends with an error message naming the gap, as pi-ai's does for a provider without <c>fetchDeferred</c>.</summary>
    public IAsyncEnumerable<StreamEvent> StreamDeferred(DurableModel model, DurableDeferredHandle handle, CancellationToken cancellationToken) =>
        StreamDeferred(model, handle, null, cancellationToken);

    /// <summary><see cref="StreamDeferred(DurableModel, DurableDeferredHandle, CancellationToken)"/>; with telemetry, the poll is a
    /// <c>pi.ai.poll</c> span.</summary>
    public IAsyncEnumerable<StreamEvent> StreamDeferred(DurableModel model, DurableDeferredHandle handle, DurableRequestOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(handle);
        var stream = DeferredAsync(model, cancellationToken);
        return options?.Telemetry is { } telemetry ? ObserveAsync(stream, model, telemetry, null, poll: true) : stream;
    }

    private async IAsyncEnumerable<StreamEvent> DeferredAsync(DurableModel model, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        yield return new StreamError(StopReason.Error, ErrorMessage(model, time.GetUtcNow().ToUnixTimeMilliseconds(), StopReason.Error, DeferredGap(model)));
    }

    /// <summary>pi-ai <c>fetchDeferred</c>: the error message of <see cref="StreamDeferred(DurableModel, DurableDeferredHandle, CancellationToken)"/>.</summary>
    public Task<AssistantMessage> FetchDeferredAsync(DurableModel model, DurableDeferredHandle handle, CancellationToken cancellationToken) =>
        FetchDeferredAsync(model, handle, null, cancellationToken);

    /// <summary><see cref="FetchDeferredAsync(DurableModel, DurableDeferredHandle, CancellationToken)"/>; with telemetry, the poll is a
    /// <c>pi.ai.poll</c> span.</summary>
    public async Task<AssistantMessage> FetchDeferredAsync(DurableModel model, DurableDeferredHandle handle, DurableRequestOptions? options,
        CancellationToken cancellationToken)
    {
        AssistantMessage? final = null;
        await foreach (var value in StreamDeferred(model, handle, options, cancellationToken).ConfigureAwait(false))
            if (value is StreamTerminalEvent terminal) final = terminal.Message;
        return final!;
    }

    /// <summary>pi-ai <c>cancelDeferred</c>: throws <see cref="NotSupportedException"/>, as pi-ai throws for a provider without
    /// <c>cancelDeferred</c>.</summary>
    public Task CancelDeferredAsync(DurableModel model, DurableDeferredHandle handle, CancellationToken cancellationToken) =>
        CancelDeferredAsync(model, handle, null, cancellationToken);

    /// <summary><see cref="CancelDeferredAsync(DurableModel, DurableDeferredHandle, CancellationToken)"/>; as pi-ai's, it records no
    /// span.</summary>
    public Task CancelDeferredAsync(DurableModel model, DurableDeferredHandle handle, DurableRequestOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(handle);
        return Task.FromException(new NotSupportedException(DeferredGap(model)));
    }

    private string DeferredGap(DurableModel model) => providers.ContainsKey(model.Provider)
        ? $"Provider {model.Provider} does not support deferred responses (PiSharp.AI has no deferred fetch or cancel)"
        : $"Unknown provider: {model.Provider}";

    /// <summary>Releases the owned HTTP handler; a caller-supplied handler stays open.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        operationHttp.Dispose();
        if (ownsHandler) handler.Dispose();
    }

    /// <summary>The <see cref="DurableModel"/>s of each loaded catalog, built once.</summary>
    private sealed class ModelCache
    {
        private readonly ConditionalWeakTable<FrozenModelCatalog, IReadOnlyList<DurableModel>> cache = new();

        public IReadOnlyList<DurableModel> Of(FrozenModelCatalog catalog) => cache.GetValue(catalog, owned =>
            [.. owned.Models.Where(model => model.Type == CatalogModelType.Chat).Select(FromCatalog)]);
    }

    /// <summary>Wraps a host route's provider handler so the current request's payload callback runs at its HTTP boundary.
    /// The host owns the returned handler and its inner handler. No callback is stored on the handler.</summary>
    public static HttpMessageHandler WrapProviderHandler(HttpMessageHandler? inner) => PayloadHandler.Wrap(inner);

    /// <summary>Whether the current async request has a provider payload callback. Host routes may use this to select HTTP
    /// instead of a WebSocket transport, whose frames do not pass through an HTTP handler.</summary>
    public static bool HasActiveProviderPayloadHook => PayloadHandler.HasActiveHook;

    /// <summary>The <see cref="DurableStreamOptions.OnPayload"/> of the request whose HTTP sends run in this scope, and its model.</summary>
    internal sealed record PayloadScope(Func<Chord.JsonValue, DurableModel, CancellationToken, Task<Chord.JsonValue?>> OnPayload, DurableModel Model);

    /// <summary>
    /// Applies a request's <see cref="DurableStreamOptions.OnPayload"/> at the HTTP boundary, as PiSharp.Cli's extension provider hooks do:
    /// a JSON request body sent inside the request's scope is the provider payload, and a replacement is sent in its place (a SigV4-signed
    /// request is signed again over it). The body is read only when a scope is active; an unchanged payload sends the original bytes. Wrap a
    /// host route's handler with <see cref="Wrap"/> so the same callback reaches it.
    /// </summary>
    internal sealed class PayloadHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private static readonly AsyncLocal<PayloadScope?> Current = new();
        internal static bool HasActiveHook => Current.Value is not null;
        private static readonly HttpRequestOptionsKey<bool> Applied = new("PiSharp.Durable.PayloadApplied");

        /// <summary><paramref name="inner"/> (null: a handler of its own that follows no redirects) with the request scope's payload
        /// callback applied.</summary>
        internal static HttpMessageHandler Wrap(HttpMessageHandler? inner) => new PayloadHandler(inner ?? new SocketsHttpHandler { AllowAutoRedirect = false });

        /// <summary>Runs <paramref name="start"/> in <paramref name="scope"/>, so the work it starts carries it; a null scope clears an
        /// enclosing one, so a request made inside a payload callback runs none.</summary>
        internal static T Start<T>(PayloadScope? scope, Func<T> start)
        {
            var previous = Current.Value;
            Current.Value = scope;
            try { return start(); }
            finally { Current.Value = previous; }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Current.Value is { } scope && request.Content is { } content && !request.Options.TryGetValue(Applied, out _) &&
                content.Headers.ContentType?.MediaType?.EndsWith("json", StringComparison.OrdinalIgnoreCase) == true)
            {
                request.Options.Set(Applied, true);
                // The callback and the send run outside the scope: a request the callback makes is not this request's payload.
                Current.Value = null;
                var compressed = content.Headers.ContentEncoding.Any(value => value.Equals("zstd", StringComparison.OrdinalIgnoreCase));
                var text = compressed
                    ? Encoding.UTF8.GetString(PiSharp.AI.Compression.ZstdDecoder.Decompress(await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false)))
                    : await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                Chord.JsonValue? payload = null;
                try { payload = Chord.JsonValue.Parse(text); }
                catch (FormatException) { }
                if (payload is not null && await scope.OnPayload(payload, scope.Model, cancellationToken).ConfigureAwait(false) is { } replaced &&
                    !ReferenceEquals(replaced, payload))
                {
                    HttpContent body = compressed
                        ? new ByteArrayContent(PiSharp.AI.Compression.Zstd.Compress(Encoding.UTF8.GetBytes(replaced.ToJson())))
                        : new StringContent(replaced.ToJson(), Encoding.UTF8);
                    foreach (var header in content.Headers)
                        if (!header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && !header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                            body.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    body.Headers.ContentType = content.Headers.ContentType;
                    request.Content = body;
                    content.Dispose();
                    if (request.Options.TryGetValue(ProviderRequestSigning.Resign, out var resign)) await resign(request, cancellationToken).ConfigureAwait(false);
                }
            }
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }
}
