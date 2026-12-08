// Pi faac585884ae2c013a6b1400f3e9e77f10b34bac (MIT): packages/ai/src/api/openai-completions.ts (buildParams sampling merge, detectCompat).
using System.Collections.Immutable;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.AI.Providers;
using PiSharp.Contracts;

namespace PiSharp.AI.Protocols.OpenAICompletions;

public enum CompletionsCacheRetention { None, Short, Long }
public enum CompletionsReasoningFormat { OpenAI, OpenRouter }
public sealed record CompletionsKeyAuthRequestOptions(double? MaxTokens = null, double? Temperature = null,
    string MaxTokensField = "max_completion_tokens", bool SupportsStore = true, bool SupportsUsageInStreaming = true,
    bool SupportsReasoningEffort = true, string? ReasoningEffort = null, CompletionsCacheRetention CacheRetention = CompletionsCacheRetention.Short,
    bool SupportsLongCacheRetention = true, string? SessionId = null, bool SendSessionAffinityHeaders = false,
    string SessionAffinityFormat = "openai", JsonData? ToolChoice = null, JsonData? ModelHeaders = null, JsonData? Headers = null,
    int MaximumKeyCharacters = 4096, int MaximumEndpointCharacters = 4096, int MaximumModelCharacters = 1024,
    int MaximumPayloadBytes = PiRequestBudget.RequestPayloadBytes, int MaximumPayloadDepth = PiSharp.Contracts.JsonData.MaximumDepth, int MaximumHeaders = 128,
    int MaximumHeaderCharacters = 8192, int MaximumTotalHeaderCharacters = 32_768, double MaximumTokenMagnitude = PiRequestBudget.OutputTokens,
    double MaximumTemperatureMagnitude = 2)
{
    /// <summary>Null inherits model compatibility; otherwise explicitly overrides it. Effective default is false.</summary>
    public bool? RequiresToolsWithToolHistory { get; init; }
    /// <summary>Null inherits model compatibility; auto uses OpenAI or supported long retention, enabled allows compatible proxies,
    /// disabled omits the cache key. Caching must be active. Sampling parameters still merge last.</summary>
    public string? PromptCacheKeyMode { get; init; }
    /// <summary>Explicit provider mode; null detects OpenRouter from provider identity or endpoint.</summary>
    public CompletionsReasoningFormat? ReasoningFormat { get; init; }
    /// <summary>Owned source model mappings for off/minimal/low/medium/high/xhigh/max; string or null values.</summary>
    public JsonData? ThinkingLevelMap { get; init; }
    /// <summary>Opt-in immutable Source model metadata, including existing FrozenCatalogModel.Raw. Model compatibility is authoritative
    /// except for explicitly supplied RequiresToolsWithToolHistory, RequiresNonNullAssistantContent projection and PromptCacheKeyMode overrides.</summary>
    public JsonData? ModelMetadata { get; init; }
    /// <summary>Source per-request sampling fields; merged after model sampling defaults and named fields.</summary>
    public JsonData? SamplingParams { get; init; }
    /// <summary>Source minimal/low/medium/high token budgets; xhigh and max use the high budget.</summary>
    public JsonData? ThinkingBudgets { get; init; }
    /// <summary>The body's model field when it differs from the catalog id, as Pi 06a46693 providers/azure.ts withDeploymentName
    /// sends an Azure deployment name. The model identity, metadata binding and hooks keep the catalog id.</summary>
    public string? RequestModelId { get; init; }
    /// <summary>PiSharp-only: <c>service_tier</c> (OpenAI and OpenRouter: auto, default, flex, priority, fast, ultrafast); null omits it.</summary>
    public string? ServiceTier { get; init; }
    /// <summary>PiSharp-only: whether to send <c>max_completion_tokens</c> / <c>max_tokens</c> (mirrors <c>compat.supportsMaxOutputTokens</c> on Responses/Codex). Default true; set false via <c>compat.supportsMaxOutputTokens: false</c> to omit it.</summary>
    public bool SupportsMaxOutputTokens { get; init; } = true;
    /// <summary>PiSharp-only: optional HTTP header name (such as <c>api-key</c> for Azure OpenAI / APIM gateways) to carry the API key
    /// instead of <c>Authorization: Bearer</c>. Null keeps the default <c>Authorization: Bearer</c> header.</summary>
    public string? ApiKeyHeaderName { get; init; }
    /// <summary>Source StreamOptions.identity (Pi 1.5.0 identity.ts): the User-Agent and attribution headers, below the model,
    /// session and request headers. Null: a detailed User-Agent and no attribution.</summary>
    public ClientIdentity? Identity { get; init; }
}

/// <summary>Pure configured key request construction. No send, environment, clock, credential discovery or retry.</summary>
public sealed class CompletionsKeyAuthRequestFactory
{
    private readonly Uri _endpoint;
    private readonly ModelDescriptor _model;
    private readonly CompletionsTranscriptProjectionOptions _projectionOptions;
    private readonly CompletionsKeyAuthRequestOptions _options;
    private readonly CompletionsTranscriptProjector _transcript;
    private readonly CompletionsToolDeclarationProjector _tools;
    private readonly ImmutableArray<KeyValuePair<string, string?>> _headers;
    private readonly JsonData? _toolChoice;
    private readonly string? _cacheKey;
    private readonly string _thinkingFormat;
    private readonly ImmutableDictionary<string, string?> _thinkingLevelMap;
    private readonly ImmutableDictionary<string, double> _thinkingBudgets;
    private readonly string? _thinkingTokenBudgetField;
    private readonly double? _modelMaxTokens;
    private readonly JsonData? _chatTemplateKwargs, _chatTemplateArgs;
    private readonly bool _zaiToolStream;
    private readonly CompletionsToolDeclarationProjectionOptions _toolProjectionOptions;
    private readonly string? _cacheControlFormat;
    private readonly JsonData? _openRouterRouting, _modelSamplingParams, _levelSamplingParams, _samplingParams, _priority;
    /// <summary>Resolved existing wire configuration for this bound model. Callers may clone it to set stream resource limits.</summary>
    public OpenAICompletionsWireOptions ResolvedWireOptions { get; }

    public CompletionsKeyAuthRequestFactory(Uri endpoint, ModelDescriptor expectedModel,
        CompletionsTranscriptProjectionOptions? projectionOptions = null, CompletionsKeyAuthRequestOptions? options = null)
    {
        _options = options ?? new(); _projectionOptions = projectionOptions ?? new();
        _withScope = (session, tier, identity) => new(endpoint, expectedModel, projectionOptions,
            _options with { SessionId = session ?? _options.SessionId, ServiceTier = tier ?? _options.ServiceTier, Identity = identity ?? _options.Identity });
        if (endpoint is null || expectedModel is null || !endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") ||
            endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0 ||
            expectedModel.Api != "openai-completions" || !Identity(expectedModel.Id) || !Identity(expectedModel.Provider) ||
            _options.MaximumKeyCharacters <= 0 || _options.MaximumEndpointCharacters <= 0 || _options.MaximumModelCharacters <= 0 ||
            _options.MaximumPayloadBytes < 2 || _options.MaximumPayloadDepth is < 1 or > PiSharp.Contracts.JsonData.MaximumDepth || _options.MaximumHeaders <= 0 ||
            _options.MaximumHeaderCharacters <= 0 || _options.MaximumTotalHeaderCharacters <= 0 ||
            !double.IsFinite(_options.MaximumTokenMagnitude) || _options.MaximumTokenMagnitude <= 0 ||
            !double.IsFinite(_options.MaximumTemperatureMagnitude) || _options.MaximumTemperatureMagnitude <= 0 ||
            _options.MaxTokens is { } max && !double.IsFinite(max) || _options.Temperature is { } temperature && !double.IsFinite(temperature) ||
            !Enum.IsDefined(_options.CacheRetention) || _options.PromptCacheKeyMode is not (null or "auto" or "enabled" or "disabled") || _options.MaxTokensField is not ("max_tokens" or "max_completion_tokens") ||
            _options.SessionAffinityFormat is not ("openai" or "openai-nosession" or "openrouter") ||
            _options.ReasoningFormat is { } format && !Enum.IsDefined(format)) throw Fail(CompletionsRequestFailure.InvalidConfiguration);
        if (_options.RequestModelId is { } requestModel && !Identity(requestModel)) throw Fail(CompletionsRequestFailure.InvalidConfiguration);
        if (_options.ApiKeyHeaderName is { } configuredKeyHeader) ValidateApiKeyHeaderName(configuredKeyHeader);
        if (endpoint.AbsoluteUri.Length > _options.MaximumEndpointCharacters || expectedModel.Id.Length > _options.MaximumModelCharacters ||
            _options.RequestModelId?.Length > _options.MaximumModelCharacters ||
            expectedModel.Provider.Length > _options.MaximumModelCharacters || Math.Abs(_options.MaxTokens ?? 0) > _options.MaximumTokenMagnitude ||
            Math.Abs(_options.Temperature ?? 0) > _options.MaximumTemperatureMagnitude) throw Fail(CompletionsRequestFailure.ResourceLimit);
        CompletionsJson.Unicode(expectedModel.Id); CompletionsJson.Unicode(expectedModel.Provider);
        if (_options.RequestModelId is { } deployment) CompletionsJson.Unicode(deployment);
        if (_options.ReasoningEffort is not (null or "minimal" or "low" or "medium" or "high" or "xhigh" or "max"))
            throw Fail(CompletionsRequestFailure.UnsupportedContent);
        _endpoint = endpoint; _model = expectedModel;
        _thinkingFormat = (_options.ReasoningFormat ?? (expectedModel.Provider == "openrouter" ||
            endpoint.AbsoluteUri.Contains("openrouter.ai", StringComparison.Ordinal) ? CompletionsReasoningFormat.OpenRouter : CompletionsReasoningFormat.OpenAI)) ==
            CompletionsReasoningFormat.OpenRouter ? "openrouter" : "openai";
        _cacheControlFormat = expectedModel.Provider == "openrouter" && expectedModel.Id.StartsWith("anthropic/", StringComparison.Ordinal) ? "anthropic" : null;
        ResolvedWireOptions = new() { SupportsOpenAIGrammarTools = _projectionOptions.ToolDeclarations?.SupportsOpenAIGrammarTools == true,
            OpenRouterReportedCost = ProviderShared.ProviderCost.IsOpenRouter(expectedModel.Provider, endpoint.AbsoluteUri) };
        if (_options.ModelMetadata is { } metadata)
        {
            var binding = BindModelMetadata(metadata);
            _options = binding.Options; _projectionOptions = binding.Projection;
            _cacheControlFormat = binding.CacheControlFormat; _openRouterRouting = binding.Routing;
            _modelSamplingParams = binding.Sampling; _priority = binding.Priority; ResolvedWireOptions = binding.Wire;
            if (binding.SamplingByLevel is { } byLevel)
            {
                if (!ThinkingLevelSampling.TrySelect(byLevel.Value, binding.Projection.Reasoning, binding.Options.ThinkingLevelMap?.Value ?? default,
                    _options.ReasoningEffort ?? "off", out var selected)) throw Fail(CompletionsRequestFailure.InvalidConfiguration);
                if (selected.ValueKind == JsonValueKind.Object) _levelSamplingParams = JsonData.FromElement(selected);
            }
            _thinkingFormat = binding.ThinkingFormat; _thinkingTokenBudgetField = binding.BudgetField;
            _modelMaxTokens = binding.MaxTokens; _chatTemplateKwargs = binding.TemplateKwargs;
            _chatTemplateArgs = binding.TemplateArgs; _zaiToolStream = binding.ToolStream;
        }
        _samplingParams = ReadOwnedObject(_options.SamplingParams);
        _thinkingLevelMap = ReadThinkingLevelMap(_options.ThinkingLevelMap);
        _thinkingBudgets = ReadThinkingBudgets(_options.ThinkingBudgets);
        ValidateTemplate(_thinkingFormat == "chat-template" ? _chatTemplateKwargs : _thinkingFormat == "baseten" ? _chatTemplateArgs : null);
        var depth = Math.Min(_projectionOptions.MaximumJsonDepth, _options.MaximumPayloadDepth);
        _projectionOptions = _projectionOptions with { MaximumJsonDepth = depth,
            MaximumOutputBytes = Math.Min(_projectionOptions.MaximumOutputBytes, _options.MaximumPayloadBytes),
            MaximumOutputCharacters = Math.Min(_projectionOptions.MaximumOutputCharacters, _options.MaximumPayloadBytes) };
        _transcript = new(_projectionOptions);
        var declarations = _projectionOptions.ToolDeclarations ?? new();
        _toolProjectionOptions = declarations with { MaximumMessages = Math.Min(declarations.MaximumMessages, _projectionOptions.MaximumMessages),
            MaximumEntryCharacters = Math.Min(declarations.MaximumEntryCharacters, _projectionOptions.MaximumEntryCharacters),
            MaximumInputCharacters = Math.Min(declarations.MaximumInputCharacters, _projectionOptions.MaximumInputCharacters),
            MaximumJsonDepth = Math.Min(declarations.MaximumJsonDepth, depth),
            MaximumOutputCharacters = Math.Min(declarations.MaximumOutputCharacters, _options.MaximumPayloadBytes),
            MaximumOutputBytes = Math.Min(declarations.MaximumOutputBytes, _options.MaximumPayloadBytes) };
        _tools = new(_toolProjectionOptions);
        ResolvedWireOptions = ResolvedWireOptions with { ToolDeclarations = _toolProjectionOptions };
        if (_options.ToolChoice is { } choice)
        {
            try
            {
                if (choice.ToString().Length > _options.MaximumPayloadBytes) throw Fail(CompletionsRequestFailure.ResourceLimit);
                _toolChoice = CompletionsJson.Source(CompletionsJson.Strict(choice, depth, CancellationToken.None),
                    _options.MaximumPayloadBytes, _options.MaximumPayloadBytes, depth, CancellationToken.None);
                var value = _toolChoice.Value;
                if (value.ValueKind == JsonValueKind.Null) _toolChoice = null;
                else if (value.ValueKind == JsonValueKind.String)
                { if (CompletionsJson.Text(value) is not ("none" or "auto" or "required")) throw Fail(CompletionsRequestFailure.UnsupportedContent); }
                else if (value.ValueKind != JsonValueKind.Object) throw Fail(CompletionsRequestFailure.UnsupportedContent);
                else
                {
                    var kind = CompletionsJson.String(value, "type");
                    if (kind == "function" || kind == "custom" && _toolProjectionOptions.SupportsOpenAIGrammarTools)
                    {
                        if (!Identity(CompletionsJson.String(value.GetProperty(kind), "name"))) throw Fail(CompletionsRequestFailure.UnsupportedContent);
                    }
                    else if (kind == "allowed_tools" && _toolProjectionOptions.SupportsOpenAIGrammarTools)
                    {
                        var allowed = value.GetProperty("allowed_tools");
                        if (CompletionsJson.String(allowed, "mode") is not ("auto" or "required") ||
                            !allowed.TryGetProperty("tools", out var allowedTools) || allowedTools.ValueKind != JsonValueKind.Array ||
                            allowedTools.EnumerateArray().Any(tool => tool.ValueKind != JsonValueKind.Object)) throw Fail(CompletionsRequestFailure.UnsupportedContent);
                    }
                    else throw Fail(CompletionsRequestFailure.UnsupportedContent);
                }
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
            { throw Fail(CompletionsRequestFailure.InvalidConfiguration); }
        }
        var headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["accept"] = "application/json" };
        // Pi 1.5.0 openai-completions.ts createClient: defaultHeaders { ...getIdentityHeaders(model, identity), ...model.headers }.
        foreach (var (name, value) in ClientIdentities.GetIdentityHeaders(expectedModel.Provider, endpoint.AbsoluteUri, _options.Identity)) headers[name] = value;
        headers["x-stainless-retry-count"] = "0";
        long supplied = 0;
        ReadHeaders(_options.ModelHeaders, headers, ref supplied);
        if (_options.SessionId is { } session)
        {
            CompletionsJson.Unicode(session);
            if (session.Length > _options.MaximumHeaderCharacters) throw Fail(CompletionsRequestFailure.ResourceLimit);
            _cacheKey = ClampCacheKey(session);
            if (_options.CacheRetention != CompletionsCacheRetention.None && _options.SendSessionAffinityHeaders && session.Length != 0)
            {
                HeaderValue(session);
                if (_options.SessionAffinityFormat == "openrouter") headers["x-session-id"] = session;
                else
                {
                    if (_options.SessionAffinityFormat == "openai") headers["session_id"] = session;
                    headers["x-client-request-id"] = session; headers["x-session-affinity"] = session;
                }
            }
        }
        foreach (var (name, value) in PiSharp.AI.Providers.ProviderHeaderPolicies.OpenCodeSessionHeaders(expectedModel.Provider, endpoint, _options.SessionId)) headers[name] = value;
        ReadHeaders(_options.Headers, headers, ref supplied); CheckHeaders(headers, includeAuthorization: false);
        _headers = headers.ToImmutableArray();
    }

    // StreamOptions.sessionId per request: a factory configured without a session id binds the request's (cached per id). PiSharp-only:
    // the request's service tier (ChatRequest.ServiceTier) also selects a factory configured with that tier. StreamOptions.identity
    // (ChatRequest.Identity) merges over the configured identity the same way.
    private readonly Func<string?, string?, ClientIdentity?, CompletionsKeyAuthRequestFactory> _withScope;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string?, string?, ClientIdentity?), CompletionsKeyAuthRequestFactory> _scoped = new();
    private CompletionsKeyAuthRequestFactory? ScopedTo(ChatRequest? request)
    {
        var session = _options.SessionId is null ? request?.SessionId : null;
        var tier = request?.ServiceTier is { } requested && ServiceTiers.OpenAI(requested, _model.Provider) is { } wire && wire != _options.ServiceTier ? wire : null;
        var identity = request?.Identity is { } asked && ClientIdentities.Merge(_options.Identity, asked) is { } merged && merged != _options.Identity ? merged : null;
        if (session is null && tier is null && identity is null) return null;
        if (_scoped.Count > 32) _scoped.Clear();
        return _scoped.GetOrAdd((session, tier, identity), key => _withScope(key.Item1, key.Item2, key.Item3));
    }

    public HttpRequestMessage Create(ChatRequest request, string explicitApiKey, CancellationToken cancellationToken = default)
    {
        if (ScopedTo(request) is { } scoped) return scoped.Create(request, explicitApiKey, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (request is null || request.Model != _model) throw Fail(CompletionsRequestFailure.InvalidRequest);
        if (string.IsNullOrEmpty(explicitApiKey)) throw Fail(CompletionsRequestFailure.InvalidKey);
        if (explicitApiKey.Length > _options.MaximumKeyCharacters) throw Fail(CompletionsRequestFailure.ResourceLimit);
        foreach (var character in explicitApiKey)
        { cancellationToken.ThrowIfCancellationRequested(); if (character is < '!' or > '~') throw Fail(CompletionsRequestFailure.InvalidKey); }
        var messages = _transcript.Project(request, cancellationToken);
        var tools = _tools.ProjectRequestTools(request, _projectionOptions.SupportsMidConversationSystemMessages &&
            _projectionOptions.SupportsMidConversationToolAdditions, cancellationToken);
        if (_cacheControlFormat == "anthropic" &&
            _options.CacheRetention != CompletionsCacheRetention.None)
            (messages, tools) = ApplyAnthropicCacheControl(messages, tools, cancellationToken);
        var fields = new List<KeyValuePair<string, JsonData>>(); var fieldIndices = new Dictionary<string, int>(StringComparer.Ordinal); long bytes = 2;
        void Add(string name, JsonData value)
        {
            cancellationToken.ThrowIfCancellationRequested(); CompletionsJson.Check(value.Value, 1, _options.MaximumPayloadDepth, cancellationToken);
            var replaces = fieldIndices.TryGetValue(name, out var index);
            var overhead = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(name)) + 1L + ((replaces ? index : fields.Count) == 0 ? 0 : 1);
            var previous = replaces ? overhead + Encoding.UTF8.GetByteCount(fields[index].Value.ToString()) : 0;
            var size = overhead + Encoding.UTF8.GetByteCount(value.ToString());
            if (size > _options.MaximumPayloadBytes - (bytes - previous)) throw Fail(CompletionsRequestFailure.ResourceLimit);
            bytes += size - previous;
            if (replaces) fields[index] = new(name, value);
            else { fieldIndices.Add(name, fields.Count); fields.Add(new(name, value)); }
        }
        JsonData Text(string text) => JsonData.Parse(JsonSerializer.Serialize(text, CompletionsJson.Output));
        Add("model", Text(_options.RequestModelId ?? _model.Id)); Add("messages", messages); Add("stream", JsonData.Parse("true"));
        if (_cacheKey is not null && _options.CacheRetention != CompletionsCacheRetention.None &&
            (_options.PromptCacheKeyMode == "enabled" || (_options.PromptCacheKeyMode is null or "auto") &&
                (_endpoint.AbsoluteUri.Contains("api.openai.com", StringComparison.Ordinal) ||
                 _options.CacheRetention == CompletionsCacheRetention.Long && _options.SupportsLongCacheRetention))) Add("prompt_cache_key", Text(_cacheKey));
        if (_options.CacheRetention == CompletionsCacheRetention.Long && _options.SupportsLongCacheRetention) Add("prompt_cache_retention", Text("24h"));
        if (_options.SupportsUsageInStreaming) Add("stream_options", JsonData.Parse("{\"include_usage\":true}"));
        if (_options.SupportsStore) Add("store", JsonData.Parse("false"));
        // Direct stream truthiness omits zero, but retains finite negative/fractional supplied values.
        if (_options.SupportsMaxOutputTokens && _options.MaxTokens is { } count && count != 0) Add(_options.MaxTokensField, Number(count, cancellationToken));
        if (_options.Temperature is { } temperature) Add("temperature", Number(temperature, cancellationToken));
        if (tools.Value.GetArrayLength() != 0 || _options.RequiresToolsWithToolHistory == true && HasToolHistory(request)) Add("tools", tools);
        if (_zaiToolStream && tools.Value.GetArrayLength() != 0) Add("tool_stream", JsonData.Parse("true"));
        if (_priority is not null) Add("priority", _priority);
        if (_options.ServiceTier is { } serviceTier) Add("service_tier", Text(serviceTier));
        if (_toolChoice is not null) Add("tool_choice", _toolChoice);
        AddThinkingFields(Add, cancellationToken);
        if (_openRouterRouting is not null) Add("provider", _openRouterRouting);
        // Model defaults, then the effective thinking level's overrides, then request keys; later values win per key.
        foreach (var sampling in new[] { _modelSamplingParams, _levelSamplingParams, _samplingParams })
            if (sampling is not null) foreach (var property in CompletionsJson.Properties(sampling.Value))
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Source Object.assign invokes Object.prototype.__proto__'s setter. It creates no own JSON field.
                if (property.Name != "__proto__") Add(property.Name, JsonData.FromElement(property.Value));
            }
        var headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["content-type"] = "application/json" };
        if (_options.ApiKeyHeaderName is { Length: > 0 } keyHeader) headers[keyHeader] = explicitApiKey;
        else headers["authorization"] = "Bearer " + explicitApiKey;
        foreach (var pair in _headers) headers[pair.Key] = pair.Value?.Trim(' ', '\t');
        CheckHeaders(headers, includeAuthorization: _options.ApiKeyHeaderName is null);
        if (_options.ApiKeyHeaderName is { Length: > 0 } requiredKeyHeader && !headers.ContainsKey(requiredKeyHeader))
            throw Fail(CompletionsRequestFailure.ResourceLimit);
        using var buffer = new MemoryStream((int)bytes);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = CompletionsJson.Output.Encoder }))
        {
            writer.WriteStartObject();
            foreach (var field in fields) { cancellationToken.ThrowIfCancellationRequested(); writer.WritePropertyName(field.Key); writer.WriteRawValue(field.Value.ToString(), skipInputValidation: true); }
            writer.WriteEndObject();
        }
        if (buffer.Length > _options.MaximumPayloadBytes) throw Fail(CompletionsRequestFailure.ResourceLimit);
        cancellationToken.ThrowIfCancellationRequested(); HttpRequestMessage? result = null; HttpContent? content = null;
        try
        {
            content = new ByteArrayContent(buffer.ToArray()); content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            result = new(HttpMethod.Post, _endpoint) { Content = content }; content = null;
            foreach (var header in headers)
                if (header.Value is not null && !header.Key.Equals("content-type", StringComparison.OrdinalIgnoreCase) && !result.Headers.TryAddWithoutValidation(header.Key, header.Value))
                    throw Fail(CompletionsRequestFailure.UnsupportedContent);
            cancellationToken.ThrowIfCancellationRequested(); return result;
        }
        catch { result?.Dispose(); content?.Dispose(); throw; }
    }

    /// <summary>Awaits an owned payload callback before transfer/send. Null retains the payload; an owned object replaces it.</summary>
    public async ValueTask<HttpRequestMessage> CreateAsync(ChatRequest request, string explicitApiKey,
        CompletionsLifecycleHooks hooks, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hooks);
        var owned = Create(request, explicitApiKey, cancellationToken);
        try
        {
            if (hooks.OnPayload is not { } callback) return owned;
            var bytes = await owned.Content!.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (bytes.Length > _options.MaximumPayloadBytes) throw Fail(CompletionsRequestFailure.ResourceLimit);
            var payload = JsonData.Parse(new UTF8Encoding(false, true).GetString(bytes));
            var undefined = new[] { "prompt_cache_key", "prompt_cache_retention" }
                .Where(name => !payload.Value.TryGetProperty(name, out _)).Select(name => "/" + name).ToImmutableArray();
            var replacement = await callback(new(payload, undefined), _model, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (replacement is not null)
            {
                var raw = replacement.ToString();
                if (raw.Length > _options.MaximumPayloadBytes || Encoding.UTF8.GetByteCount(raw) > _options.MaximumPayloadBytes)
                    throw Fail(CompletionsRequestFailure.ResourceLimit);
                JsonData admitted;
                try
                {
                    admitted = CompletionsJson.Strict(replacement, _options.MaximumPayloadDepth, cancellationToken);
                    if (admitted.Value.ValueKind != JsonValueKind.Object) throw Fail(CompletionsRequestFailure.InvalidRequest);
                    FinitePayload(admitted.Value, cancellationToken);
                }
                catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
                { throw Fail(CompletionsRequestFailure.InvalidRequest); }
                var serialized = CompletionsJson.Source(admitted, _options.MaximumPayloadBytes, _options.MaximumPayloadBytes,
                    _options.MaximumPayloadDepth, cancellationToken);
                var content = new ByteArrayContent(Encoding.UTF8.GetBytes(serialized.ToString()));
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                var previous = owned.Content; owned.Content = content; previous!.Dispose();
            }
            cancellationToken.ThrowIfCancellationRequested(); return owned;
        }
        catch { owned.Dispose(); throw; }
    }

    private sealed record BoundModel(CompletionsKeyAuthRequestOptions Options, CompletionsTranscriptProjectionOptions Projection,
        string? CacheControlFormat, JsonData? Routing, JsonData? Sampling, JsonData? Priority, OpenAICompletionsWireOptions Wire,
        string ThinkingFormat, string? BudgetField, double? MaxTokens, JsonData? TemplateKwargs, JsonData? TemplateArgs, bool ToolStream,
        JsonData? SamplingByLevel = null);

    private JsonData? ReadOwnedObject(JsonData? source)
    {
        if (source is null || source.Value.ValueKind == JsonValueKind.Null) return null;
        var raw = source.ToString();
        if (raw.Length > _options.MaximumPayloadBytes || Encoding.UTF8.GetByteCount(raw) > _options.MaximumPayloadBytes)
            throw Fail(CompletionsRequestFailure.ResourceLimit);
        try
        {
            var owned = CompletionsJson.Strict(source, _options.MaximumPayloadDepth, CancellationToken.None);
            if (owned.Value.ValueKind != JsonValueKind.Object) throw Fail(CompletionsRequestFailure.InvalidConfiguration);
            FinitePayload(owned.Value, CancellationToken.None);
            return CompletionsJson.Source(owned, _options.MaximumPayloadBytes, _options.MaximumPayloadBytes, _options.MaximumPayloadDepth, CancellationToken.None);
        }
        catch (CompletionsRequestException error) when (error.Failure is CompletionsRequestFailure.InvalidTranscript or CompletionsRequestFailure.InvalidRequest)
        { throw Fail(CompletionsRequestFailure.InvalidConfiguration); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        { throw Fail(CompletionsRequestFailure.InvalidConfiguration); }
    }

    private BoundModel BindModelMetadata(JsonData source)
    {
        try
        {
            var model = ReadOwnedObject(source)?.Value ?? throw Fail(CompletionsRequestFailure.InvalidConfiguration);
            string Required(string name)
            {
                if (!model.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
                    throw Fail(CompletionsRequestFailure.InvalidConfiguration);
                return value.GetString()!;
            }
            var provider = Required("provider"); var id = Required("id"); var baseUrl = Required("baseUrl");
            var queryIndex = baseUrl.IndexOf('?');
            var expectedUrl = queryIndex < 0 ? baseUrl.TrimEnd('/') + "/chat/completions" : baseUrl[..queryIndex].TrimEnd('/') + "/chat/completions" + baseUrl[queryIndex..];
            if (provider != _model.Provider || id != _model.Id || Required("api") != _model.Api ||
                !Uri.TryCreate(expectedUrl, UriKind.Absolute, out var endpoint) || endpoint != _endpoint)
                throw Fail(CompletionsRequestFailure.InvalidConfiguration);
            if (model.TryGetProperty("type", out var type) && (type.ValueKind != JsonValueKind.String || type.GetString() != "chat"))
                throw Fail(CompletionsRequestFailure.UnsupportedContent);
            if (!model.TryGetProperty("reasoning", out var reasoning) || reasoning.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !model.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Array ||
                input.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String || item.GetString() is not ("text" or "image")))
                throw Fail(CompletionsRequestFailure.InvalidConfiguration);
            var compat = model.TryGetProperty("compat", out var declared) && declared.ValueKind != JsonValueKind.Null ? declared : JsonData.Parse("{}").Value;
            if (compat.ValueKind != JsonValueKind.Object) throw Fail(CompletionsRequestFailure.InvalidConfiguration);
            bool Flag(string name, bool fallback)
            {
                if (!compat.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return fallback;
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Fail(CompletionsRequestFailure.InvalidConfiguration);
                return value.GetBoolean();
            }
            string? Text(string name, string? fallback)
            {
                if (!compat.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return fallback;
                if (value.ValueKind != JsonValueKind.String) throw Fail(CompletionsRequestFailure.InvalidConfiguration);
                return value.GetString();
            }
            JsonData? Object(JsonElement parent, string name) => parent.TryGetProperty(name, out var value) ? ReadOwnedObject(JsonData.FromElement(value)) : null;
            // Pin-compatible detection; explicit model compatibility remains authoritative.
            var isZai = provider is "zai" or "zai-coding-cn" || baseUrl.Contains("api.z.ai", StringComparison.Ordinal) || baseUrl.Contains("open.bigmodel.cn", StringComparison.Ordinal);
            var isTogether = provider == "together" || baseUrl.Contains("api.together.ai", StringComparison.Ordinal) || baseUrl.Contains("api.together.xyz", StringComparison.Ordinal);
            var isMoonshot = provider is "moonshotai" or "moonshotai-cn" || baseUrl.Contains("api.moonshot.", StringComparison.Ordinal);
            var isOpenRouter = provider == "openrouter" || baseUrl.Contains("openrouter.ai", StringComparison.Ordinal);
            var isWorkers = provider == "cloudflare-workers-ai" || baseUrl.Contains("api.cloudflare.com", StringComparison.Ordinal);
            var isGateway = provider == "cloudflare-ai-gateway" || baseUrl.Contains("gateway.ai.cloudflare.com", StringComparison.Ordinal);
            var isNvidia = provider == "nvidia" || baseUrl.Contains("integrate.api.nvidia.com", StringComparison.Ordinal);
            var isAntLing = provider == "ant-ling" || baseUrl.Contains("api.ant-ling.com", StringComparison.Ordinal);
            var isCerebras = provider == "cerebras" || baseUrl.Contains("cerebras.ai", StringComparison.Ordinal);
            var isDeepSeek = provider == "deepseek" || baseUrl.Contains("deepseek.com", StringComparison.OrdinalIgnoreCase);
            var isGrok = provider == "xai" || baseUrl.Contains("api.x.ai", StringComparison.Ordinal);
            // Pi 1.6.0 detectCompat (#10741): the developer role is OpenAI's. Other hosts' chat templates often reject it (Groq's Qwen
            // answers 400 "Unexpected message role") and every host accepts system, so only OpenAI's own API gets developer by default;
            // Azure, OpenRouter (its anthropic/ and openai/ models included) and custom hosts get system. compat.supportsDeveloperRole overrides.
            var isOpenAI = provider == "openai" || baseUrl.Contains("api.openai.com", StringComparison.Ordinal);
            var nonStandard = isNvidia || isCerebras || isGrok || isTogether || baseUrl.Contains("chutes.ai", StringComparison.Ordinal) || isDeepSeek || isZai || isMoonshot ||
                provider == "opencode" || baseUrl.Contains("opencode.ai", StringComparison.Ordinal) || isWorkers || isGateway || isAntLing;
            var useMaxTokens = baseUrl.Contains("chutes.ai", StringComparison.Ordinal) || isDeepSeek || isMoonshot || isGateway || isTogether || isNvidia || isAntLing || isZai;
            var detectedFormat = isDeepSeek ? "deepseek" : isZai ? "zai" : isTogether ? "together" : isAntLing ? "deepseek" : isOpenRouter ? "openrouter" : "openai";
            var thinkingFormat = Text("thinkingFormat", detectedFormat)!;
            if (thinkingFormat == "ant-ling") thinkingFormat = "deepseek";
            if (thinkingFormat is not ("openai" or "openrouter" or "zai" or "qwen" or "qwen-chat-template" or
                "chat-template" or "baseten" or "deepseek" or "together" or "string-thinking"))
                throw Fail(CompletionsRequestFailure.UnsupportedContent);
            var grammarTools = Flag("supportsOpenAIGrammarTools", false);
            var budgetField = Text("thinkingTokenBudgetField", null);
            var supportsBudget = Flag("supportsThinkingTokenBudget", false);
            if (string.IsNullOrEmpty(budgetField)) budgetField = supportsBudget ? "thinking_token_budget" : null;
            if (budgetField is not (null or "thinking_token_budget" or "thinking_budget" or "thinking_budget_tokens"))
                throw Fail(CompletionsRequestFailure.UnsupportedContent);
            double? modelMaxTokens = null;
            if (model.TryGetProperty("maxTokens", out var ceiling))
            {
                if (ceiling.ValueKind != JsonValueKind.Number || !ceiling.TryGetDouble(out var number) || !double.IsFinite(number))
                    throw Fail(CompletionsRequestFailure.InvalidConfiguration);
                modelMaxTokens = number;
            }
            var affinityFormat = Text("sessionAffinityFormat", isOpenRouter ? "openrouter" : "openai");
            var maxTokensField = Text("maxTokensField", useMaxTokens ? "max_tokens" : "max_completion_tokens");
            var cacheFormat = Text("cacheControlFormat", provider == "openrouter" && id.StartsWith("anthropic/", StringComparison.Ordinal) ? "anthropic" : null);
            if (affinityFormat is not ("openai" or "openai-nosession" or "openrouter") || maxTokensField is not ("max_tokens" or "max_completion_tokens") || cacheFormat is not (null or "anthropic"))
                throw Fail(CompletionsRequestFailure.InvalidConfiguration);
            var cacheKeyMode = Text("promptCacheKeyMode", "auto");
            if (cacheKeyMode is not ("auto" or "enabled" or "disabled")) throw Fail(CompletionsRequestFailure.InvalidConfiguration);
            var apiKeyHeader = Text("apiKeyHeader", null);
            if (apiKeyHeader is not null) ValidateApiKeyHeaderName(apiKeyHeader);
            var requiresTools = Flag("requiresToolsWithToolHistory", false);
            var requiresContent = Flag("requiresNonNullAssistantContent", false);
            var options = _options with
            {
                PromptCacheKeyMode = _options.PromptCacheKeyMode ?? cacheKeyMode,
                RequiresToolsWithToolHistory = _options.RequiresToolsWithToolHistory ?? requiresTools,
                SupportsStore = Flag("supportsStore", !nonStandard), SupportsUsageInStreaming = Flag("supportsUsageInStreaming", true),
                SupportsReasoningEffort = Flag("supportsReasoningEffort", !isGrok && !isZai && !isMoonshot && !isTogether && !isGateway && !isNvidia && !isAntLing),
                SupportsMaxOutputTokens = Flag("supportsMaxOutputTokens", _options.SupportsMaxOutputTokens),
                ApiKeyHeaderName = _options.ApiKeyHeaderName ?? apiKeyHeader,
                MaxTokensField = maxTokensField, SendSessionAffinityHeaders = Flag("sendSessionAffinityHeaders", isOpenRouter), SessionAffinityFormat = affinityFormat,
                SupportsLongCacheRetention = Flag("supportsLongCacheRetention", !isTogether && !isWorkers && !isGateway && !isNvidia && !isAntLing),
                ReasoningFormat = thinkingFormat == "openrouter" ? CompletionsReasoningFormat.OpenRouter : CompletionsReasoningFormat.OpenAI,
                ThinkingLevelMap = Object(model, "thinkingLevelMap"), ModelHeaders = Object(model, "headers")
            };
            var projection = _projectionOptions with
            {
                RequiresNonNullAssistantContent = _projectionOptions.RequiresNonNullAssistantContent ?? requiresContent,
                Reasoning = reasoning.GetBoolean(), ModelSupportsImages = input.EnumerateArray().Any(item => item.GetString() == "image"),
                SupportsDeveloperRole = Flag("supportsDeveloperRole", isOpenAI),
              SupportsMidConversationSystemMessages = Flag("supportsMidConvoSystemMessages", false), RequiresToolResultName = Flag("requiresToolResultName", false),
              SupportsMidConversationToolAdditions = Flag("supportsMidConvoToolAdditions", false),
                RequiresAssistantAfterToolResult = Flag("requiresAssistantAfterToolResult", false), RequiresThinkingAsText = Flag("requiresThinkingAsText", false),
                RequiresReasoningContentOnAssistantMessages = Flag("requiresReasoningContentOnAssistantMessages", isDeepSeek),
                ToolDeclarations = (_projectionOptions.ToolDeclarations ?? new()) with
                    { SupportsStrictMode = Flag("supportsStrictMode", false), SupportsOpenAIGrammarTools = grammarTools }
            };
            if (!model.TryGetProperty("cost", out var cost) || cost.ValueKind != JsonValueKind.Object) throw Fail(CompletionsRequestFailure.InvalidConfiguration);
            decimal Rate(string name, JsonElement? table = null)
            {
                if (!(table ?? cost).TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number) || number < 0)
                    throw Fail(CompletionsRequestFailure.InvalidConfiguration);
                if (!value.TryGetDecimal(out var rate) || (double)rate != number) throw Fail(CompletionsRequestFailure.UnsupportedContent);
                return rate;
            }
            // Pi abe508 models.ts calculateCost: source-ordered prompt-length tiers.
            var tiers = ImmutableArray.CreateBuilder<TokenRateTier>();
            if (cost.TryGetProperty("tiers", out var declaredTiers) && declaredTiers.ValueKind != JsonValueKind.Null)
            {
                if (declaredTiers.ValueKind != JsonValueKind.Array) throw Fail(CompletionsRequestFailure.InvalidConfiguration);
                foreach (var tier in declaredTiers.EnumerateArray())
                {
                    if (tier.ValueKind != JsonValueKind.Object || !tier.TryGetProperty("inputTokensAbove", out var threshold) || threshold.ValueKind != JsonValueKind.Number ||
                        !threshold.TryGetDouble(out var above) || !double.IsFinite(above)) throw Fail(CompletionsRequestFailure.InvalidConfiguration);
                    if (!threshold.TryGetDecimal(out var exact) || (double)exact != above) throw Fail(CompletionsRequestFailure.UnsupportedContent);
                    tiers.Add(new(exact, Rate("input", tier), Rate("output", tier), Rate("cacheRead", tier), Rate("cacheWrite", tier)));
                }
            }
            JsonData? priority = null;
            if (compat.TryGetProperty("vllmPriority", out var priorityValue))
            {
                if (priorityValue.ValueKind is not (JsonValueKind.Number or JsonValueKind.Null)) throw Fail(CompletionsRequestFailure.InvalidConfiguration);
                priority = JsonData.FromElement(priorityValue);
            }
            return new(options, projection, cacheFormat, Object(compat, "openRouterRouting"), Object(model, "samplingParams"), priority,
                new(SupportsFinishReason: Flag("supportsFinishReason", true), Rates: new(Rate("input"), Rate("output"), Rate("cacheRead"), Rate("cacheWrite")) { Tiers = tiers.ToImmutable() })
                    { SupportsOpenAIGrammarTools = grammarTools, OpenRouterReportedCost = isOpenRouter }, thinkingFormat, budgetField, modelMaxTokens,
                Object(compat, "chatTemplateKwargs"), Object(compat, "chatTemplateArgs"), Flag("zaiToolStream", false),
                Object(model, "samplingParamsByThinkingLevel"));
        }
        catch (CompletionsRequestException error) when (error.Failure is CompletionsRequestFailure.InvalidTranscript or CompletionsRequestFailure.InvalidRequest)
        { throw Fail(CompletionsRequestFailure.InvalidConfiguration); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException or FormatException or OverflowException)
        { throw Fail(CompletionsRequestFailure.InvalidConfiguration); }
    }

    private (JsonData Messages, JsonData Tools) ApplyAnthropicCacheControl(JsonData messages, JsonData tools, CancellationToken token)
    {
        // Only owned request projections are changed. Source canonical history and declarations stay borrowed.
        token.ThrowIfCancellationRequested();
        var projectedMessages = JsonNode.Parse(messages.ToString(), documentOptions: PiSharp.Contracts.JsonData.DocumentOptions)!.AsArray();
        var projectedTools = JsonNode.Parse(tools.ToString(), documentOptions: PiSharp.Contracts.JsonData.DocumentOptions)!.AsArray();
        JsonObject CacheControl() => _options.CacheRetention == CompletionsCacheRetention.Long && _options.SupportsLongCacheRetention
            ? new() { ["type"] = "ephemeral", ["ttl"] = "1h" } : new() { ["type"] = "ephemeral" };
        bool Mark(JsonObject message)
        {
            token.ThrowIfCancellationRequested();
            if (message["content"] is JsonValue value && value.TryGetValue<string>(out var text))
            {
                if (text.Length == 0) return false;
                message["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text, ["cache_control"] = CacheControl() });
                return true;
            }
            if (message["content"] is not JsonArray parts) return false;
            for (var index = parts.Count - 1; index >= 0; index--)
            {
                token.ThrowIfCancellationRequested();
                if (parts[index] is JsonObject part && part["type"]?.GetValue<string>() == "text")
                { part["cache_control"] = CacheControl(); return true; }
            }
            return false;
        }
        foreach (var node in projectedMessages)
        {
            token.ThrowIfCancellationRequested(); var message = node!.AsObject();
            if (message["role"]!.GetValue<string>() is "system" or "developer") { Mark(message); break; }
        }
        if (projectedTools.Count != 0) projectedTools[^1]!.AsObject()["cache_control"] = CacheControl();
        for (var index = projectedMessages.Count - 1; index >= 0; index--)
        {
            token.ThrowIfCancellationRequested(); var message = projectedMessages[index]!.AsObject();
            if (message["role"]!.GetValue<string>() is "user" or "assistant" or "tool" && Mark(message)) break;
        }
        // Added content nesting and marker bytes go through the existing projection and total payload bounds.
        return (CompletionsJson.Source(JsonData.Parse(projectedMessages.ToJsonString(CompletionsJson.Output)),
                _projectionOptions.MaximumOutputCharacters, _projectionOptions.MaximumOutputBytes, _projectionOptions.MaximumJsonDepth, token),
            CompletionsJson.Source(JsonData.Parse(projectedTools.ToJsonString(CompletionsJson.Output)),
                _toolProjectionOptions.MaximumOutputCharacters, _toolProjectionOptions.MaximumOutputBytes, _toolProjectionOptions.MaximumJsonDepth, token));
    }

    private void AddThinkingFields(Action<string, JsonData> add, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var requested = _options.ReasoningEffort;
        var enabled = requested is not null;
        var budget = ResolveThinkingBudget();
        JsonData Text(string value) => JsonData.Parse(JsonSerializer.Serialize(value, CompletionsJson.Output));
        JsonData Effort(string value) => JsonData.Parse("{\"effort\":" + Text(value) + "}");
        void RequestedEffort(bool preserveNull = false)
        {
            if (!enabled || !_options.SupportsReasoningEffort) return;
            var present = _thinkingLevelMap.TryGetValue(requested!, out var mapped);
            var value = preserveNull && present ? mapped : mapped ?? requested;
            if (value is not null) add("reasoning_effort", Text(value));
        }
        void OffEffort()
        {
            if (_options.SupportsReasoningEffort && _thinkingLevelMap.TryGetValue("off", out var off) && off is not null)
                add("reasoning_effort", Text(off));
        }
        void Template(string field, JsonData? values)
        {
            if (ResolveTemplate(values, budget, token) is { } resolved) add(field, resolved);
        }
        if (_projectionOptions.Reasoning)
        {
            switch (_thinkingFormat)
            {
                case "zai":
                    add("thinking", JsonData.Parse(enabled ? "{\"type\":\"enabled\",\"clear_thinking\":false}" : "{\"type\":\"disabled\"}"));
                    RequestedEffort(preserveNull: true);
                    break;
                case "qwen":
                    add("enable_thinking", JsonData.Parse(enabled ? "true" : "false"));
                    RequestedEffort();
                    break;
                case "qwen-chat-template":
                    add("chat_template_kwargs", JsonData.Parse("{\"enable_thinking\":" + (enabled ? "true" : "false") + ",\"preserve_thinking\":true}"));
                    break;
                case "chat-template":
                    Template("chat_template_kwargs", _chatTemplateKwargs);
                    break;
                case "baseten":
                    Template("chat_template_args", _chatTemplateArgs);
                    if (enabled) RequestedEffort(preserveNull: true); else OffEffort();
                    break;
                case "deepseek":
                    if (enabled) add("thinking", JsonData.Parse("{\"type\":\"enabled\"}"));
                    else if (!_thinkingLevelMap.TryGetValue("off", out var off) || off is not null)
                        add("thinking", JsonData.Parse("{\"type\":\"disabled\"}"));
                    RequestedEffort();
                    break;
                case "openrouter":
                    if (enabled) add("reasoning", Effort(_thinkingLevelMap.GetValueOrDefault(requested!) ?? requested!));
                    else if (!_thinkingLevelMap.TryGetValue("off", out var off) || off is not null)
                        add("reasoning", Effort(off ?? "none"));
                    break;
                case "together":
                    add("reasoning", JsonData.Parse("{\"enabled\":" + (enabled ? "true" : "false") + "}"));
                    RequestedEffort();
                    break;
                case "string-thinking":
                    if (enabled) add("thinking", Text(_thinkingLevelMap.GetValueOrDefault(requested!) ?? requested!));
                    else if (!_thinkingLevelMap.TryGetValue("off", out var off) || off is not null)
                        add("thinking", Text(off ?? "none"));
                    break;
                default:
                    if (enabled) RequestedEffort(); else OffEffort();
                    break;
            }
        }
        if (_thinkingTokenBudgetField is { } field && budget is { } count) add(field, Number(count, token));
    }

    private double? ResolveThinkingBudget()
    {
        if (!_projectionOptions.Reasoning || _options.ReasoningEffort is not { } level) return null;
        var ceiling = _options.MaxTokens is { } maximum && maximum != 0 ? maximum : _modelMaxTokens;
        if (ceiling is null) return null;
        var budget = _thinkingBudgets[level is "xhigh" or "max" ? "high" : level];
        var clamped = Math.Min(budget, Math.Max(0, ceiling.Value - 1024));
        return clamped > 0 ? clamped : null;
    }

    // Capability admission uses the same resolved wire profile as AddThinkingFields, for every provider route.
    internal bool SupportsNativeThinkingControl(string level)
    {
        if (!_projectionOptions.Reasoning) return false;
        var ceiling = _options.MaxTokens is { } maximum && maximum != 0 ? maximum : _modelMaxTokens;
        var hasBudget = ceiling is { } cap && Math.Min(_thinkingBudgets[level is "xhigh" or "max" ? "high" : level], Math.Max(0, cap - 1024)) > 0;
        bool HasTemplateControl(JsonData? template) => template is { } raw && raw.Value.EnumerateObject().Any(property =>
            IsOwnTemplateField(property.Name) && property.Value.ValueKind == JsonValueKind.Object && property.Value.TryGetProperty("$var", out var variable) &&
            (variable.GetString() is "thinking.enabled" or "thinking.effort" || variable.GetString() == "thinking.budget" && hasBudget));
        var formatControl = _thinkingFormat switch
        {
            "zai" or "qwen" or "qwen-chat-template" or "deepseek" or "together" or "string-thinking" or "openrouter" => true,
            "chat-template" => HasTemplateControl(_chatTemplateKwargs),
            "baseten" => HasTemplateControl(_chatTemplateArgs) || _options.SupportsReasoningEffort,
            _ => _options.SupportsReasoningEffort
        };
        return formatControl || _thinkingTokenBudgetField is not null && hasBudget;
    }

    internal void AdmitNativeThinkingOff()
    {
        if (_projectionOptions.Reasoning && _thinkingLevelMap.TryGetValue("off", out var off) && off != "none")
            throw new ArgumentException("Native thinking off is unsupported by the configured profile.");
    }

    private ImmutableDictionary<string, double> ReadThinkingBudgets(JsonData? source)
    {
        var result = ImmutableDictionary.CreateBuilder<string, double>(StringComparer.Ordinal);
        result.Add("minimal", 1024); result.Add("low", 2048); result.Add("medium", 8192); result.Add("high", 16384);
        if (ReadOwnedObject(source) is { } owned)
            foreach (var property in owned.Value.EnumerateObject())
            {
                if (property.Name is not ("minimal" or "low" or "medium" or "high") ||
                    property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetDouble(out var number) || !double.IsFinite(number))
                    throw Fail(CompletionsRequestFailure.InvalidConfiguration);
                result[property.Name] = number;
            }
        return result.ToImmutable();
    }

    private static void ValidateTemplate(JsonData? source)
    {
        if (source is null) return;
        foreach (var property in source.Value.EnumerateObject())
        {
            var value = property.Value;
            if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null) continue;
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("$var", out var variable) || variable.ValueKind != JsonValueKind.String ||
                variable.GetString() is not ("thinking.enabled" or "thinking.effort" or "thinking.budget") ||
                value.TryGetProperty("omitWhenOff", out var omit) && omit.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw Fail(CompletionsRequestFailure.InvalidConfiguration);
        }
    }

    private static bool IsOwnTemplateField(string name) => name != "__proto__";

    private JsonData? ResolveTemplate(JsonData? source, double? budget, CancellationToken token)
    {
        if (source is null) return null;
        var result = new JsonObject(); var requested = _options.ReasoningEffort;
        foreach (var property in source.Value.EnumerateObject())
        {
            token.ThrowIfCancellationRequested(); var value = property.Value;
            // Assignment to the ordinary Source object invokes its prototype setter.
            // Every supported resolved value is primitive, so this key is never an own field.
            if (!IsOwnTemplateField(property.Name)) continue;
            if (value.ValueKind != JsonValueKind.Object) { result[property.Name] = JsonNode.Parse(value.GetRawText(), documentOptions: PiSharp.Contracts.JsonData.DocumentOptions); continue; }
            if (requested is null && value.TryGetProperty("omitWhenOff", out var omit) && omit.GetBoolean()) continue;
            switch (value.GetProperty("$var").GetString())
            {
                case "thinking.enabled": result[property.Name] = requested is not null; break;
                case "thinking.budget": if (budget is { } count) result[property.Name] = count; break;
                case "thinking.effort":
                    var present = _thinkingLevelMap.TryGetValue(requested ?? "off", out var mapped);
                    var effort = present ? mapped : requested;
                    if (effort is not null) result[property.Name] = effort;
                    break;
            }
        }
        return result.Count == 0 ? null : CompletionsJson.Source(JsonData.Parse(result.ToJsonString(CompletionsJson.Output)),
            _options.MaximumPayloadBytes, _options.MaximumPayloadBytes, _options.MaximumPayloadDepth, token);
    }

    private static void FinitePayload(JsonElement value, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (value.ValueKind == JsonValueKind.Number && (!value.TryGetDouble(out var number) || !double.IsFinite(number)))
            throw Fail(CompletionsRequestFailure.InvalidRequest);
        if (value.ValueKind == JsonValueKind.Object) foreach (var item in value.EnumerateObject()) FinitePayload(item.Value, token);
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) FinitePayload(item, token);
    }
    private static JsonData Number(double value, CancellationToken token) => CompletionsJson.Source(
        JsonData.Parse(JsonSerializer.Serialize(value)), 4096, 4096, 1, token);
    private ImmutableDictionary<string, string?> ReadThinkingLevelMap(JsonData? source)
    {
        if (source is null) return ImmutableDictionary<string, string?>.Empty;
        if (source.ToString().Length > _options.MaximumPayloadBytes || Encoding.UTF8.GetByteCount(source.ToString()) > _options.MaximumPayloadBytes)
            throw Fail(CompletionsRequestFailure.ResourceLimit);
        try
        {
            var owned = CompletionsJson.Strict(source, _options.MaximumPayloadDepth, CancellationToken.None);
            if (owned.Value.ValueKind != JsonValueKind.Object) throw Fail(CompletionsRequestFailure.InvalidConfiguration);
            var result = ImmutableDictionary.CreateBuilder<string, string?>(StringComparer.Ordinal);
            foreach (var property in owned.Value.EnumerateObject())
            {
                if (property.Name is not ("off" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max") ||
                    property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) throw Fail(CompletionsRequestFailure.InvalidConfiguration);
                var text = property.Value.GetString();
                if (text is not null) CompletionsJson.Unicode(text);
                result.Add(property.Name, text);
            }
            return result.ToImmutable();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        { throw Fail(CompletionsRequestFailure.InvalidConfiguration); }
    }
    private static bool Identity(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');
    private static string ClampCacheKey(string text)
    {
        var end = 0; var count = 0;
        while (end < text.Length && count++ < 64) { if (char.IsHighSurrogate(text[end])) end++; end++; }
        return text[..end];
    }
    private static bool HasToolHistory(ChatRequest request) => request.Messages.Any(message => message.Role == "toolResult" ||
        message.Role == "assistant" && message.WireBody.Value.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array &&
        content.EnumerateArray().Any(part => part.ValueKind == JsonValueKind.Object && part.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "toolCall"));
    private void ReadHeaders(JsonData? source, Dictionary<string, string?> headers, ref long supplied)
    {
        if (source is null) return;
        supplied += source.ToString().Length;
        if (supplied > _options.MaximumTotalHeaderCharacters) throw Fail(CompletionsRequestFailure.ResourceLimit);
        try
        {
            var owned = CompletionsJson.Strict(source, _options.MaximumPayloadDepth, CancellationToken.None);
            if (owned.Value.ValueKind != JsonValueKind.Object) throw Fail(CompletionsRequestFailure.InvalidConfiguration);
            foreach (var property in owned.Value.EnumerateObject())
            {
                HeaderName(property.Name);
                if (property.Name.Equals("host", StringComparison.OrdinalIgnoreCase) || property.Name.Equals("content-length", StringComparison.OrdinalIgnoreCase) ||
                    property.Name.Equals("transfer-encoding", StringComparison.OrdinalIgnoreCase) || property.Name.Equals("connection", StringComparison.OrdinalIgnoreCase))
                    throw Fail(CompletionsRequestFailure.UnsupportedContent);
                if (property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) throw Fail(CompletionsRequestFailure.InvalidConfiguration);
                var text = property.Value.GetString(); if (text is not null) HeaderValue(text);
                if (property.Name.Length > _options.MaximumHeaderCharacters || text?.Length > _options.MaximumHeaderCharacters) throw Fail(CompletionsRequestFailure.ResourceLimit);
                headers[property.Name] = text; if (headers.Count > _options.MaximumHeaders) throw Fail(CompletionsRequestFailure.ResourceLimit);
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
        { throw Fail(CompletionsRequestFailure.InvalidConfiguration); }
    }
    private void CheckHeaders(Dictionary<string, string?> headers, bool includeAuthorization)
    {
        long total = 0;
        foreach (var header in headers)
        {
            HeaderName(header.Key); if (header.Value is null) continue; HeaderValue(header.Value); total += header.Key.Length + (long)header.Value.Length;
            if (header.Key.Length > _options.MaximumHeaderCharacters || header.Value.Length > _options.MaximumHeaderCharacters ||
                total > _options.MaximumTotalHeaderCharacters) throw Fail(CompletionsRequestFailure.ResourceLimit);
        }
        if (headers.Count > _options.MaximumHeaders || includeAuthorization && !headers.ContainsKey("authorization")) throw Fail(CompletionsRequestFailure.ResourceLimit);
    }
    private static void HeaderName(string value)
    { if (value.Length == 0 || value.Any(character => !(char.IsAsciiLetterOrDigit(character) || "!#$%&'*+-.^_`|~".Contains(character)))) throw Fail(CompletionsRequestFailure.InvalidConfiguration); }
    private static void ValidateApiKeyHeaderName(string value)
    {
        HeaderName(value);
        if (value.Equals("host", StringComparison.OrdinalIgnoreCase) || value.Equals("content-length", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("content-type", StringComparison.OrdinalIgnoreCase) || value.Equals("transfer-encoding", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("connection", StringComparison.OrdinalIgnoreCase))
            throw Fail(CompletionsRequestFailure.InvalidConfiguration);
    }
    private static void HeaderValue(string value)
    { if (value.Any(character => character is not '\t' && (character is < ' ' or > '~'))) throw Fail(CompletionsRequestFailure.InvalidConfiguration); }
    private static CompletionsRequestException Fail(CompletionsRequestFailure failure) => CompletionsJson.Fail(failure);
}
