using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.AI.Authentication;
using PiSharp.Contracts;

namespace PiSharp.AI.Protocols.OpenAIResponses;

public sealed record ResponsesKeyAuthRequestOptions(
    bool SupportsMaxOutputTokens = true, int? MaxOutputTokens = null,
    JsonData? PayloadOverrides = null,
    int MaximumOutputTokens = PiRequestBudget.OutputTokens, int MaximumKeyCharacters = 4096,
    int MaximumEndpointCharacters = 4096, int MaximumModelCharacters = 1024,
    int MaximumPayloadBytes = PiRequestBudget.RequestPayloadBytes, int MaximumPayloadDepth = PiSharp.Contracts.JsonData.MaximumDepth,
    string? SessionId = null, double? Temperature = null,
    int MaximumSessionIdCharacters = 4096, double MaximumTemperatureMagnitude = 2,
    string? ReasoningEffort = null, string? ReasoningSummary = null, JsonData? ThinkingLevelMap = null,
    JsonData? ToolChoice = null, string? ServiceTier = null,
    string? CacheRetention = null, bool SupportsLongCacheRetention = true,
    bool SupportsExplicitPromptCacheMode = false, ProviderEnvironmentSnapshot? Environment = null)
{
    /// <summary>Null inherits model compatibility; auto and enabled send the cache key while caching is active; disabled omits it.
    /// Explicit options take precedence over model compatibility. Sampling parameters still merge last.</summary>
    public string? PromptCacheKeyMode { get; init; }
    public JsonData? ModelHeaders { get; init; }
    public JsonData? Headers { get; init; }
    public JsonData? ModelSamplingParams { get; init; }
    /// <summary>Source model samplingParamsByThinkingLevel; the effective level's entry merges between model and request parameters.</summary>
    public JsonData? ModelSamplingParamsByThinkingLevel { get; init; }
    public JsonData? SamplingParams { get; init; }
    /// <summary>compat.sessionAffinityFormat (types.ts SessionAffinityFormat): "openai" adds session-id, "openai-nosession" only
    /// x-client-request-id (as OpenCode's Responses models declare), "openrouter" x-session-id.</summary>
    public string SessionAffinityFormat { get; init; } = "openai";
    public int MaximumHeaders { get; init; } = 128;
    public int MaximumHeaderCharacters { get; init; } = 4096;
    public int MaximumTotalHeaderCharacters { get; init; } = 65_536;
    [System.Text.Json.Serialization.JsonIgnore] public Func<JsonData, ModelDescriptor, CancellationToken, ValueTask<JsonData?>>? OnPayload { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public Func<JsonData, ModelDescriptor, CancellationToken, ValueTask>? OnResponse { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public Func<JsonData, ModelDescriptor, CancellationToken, ValueTask>? OnProviderStreamEvent { get; init; }
    /// <summary>Source StreamOptions.identity (Pi 1.5.0 identity.ts): the User-Agent and attribution headers, below the model,
    /// session and request headers. Null: a detailed User-Agent and no attribution.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public ClientIdentity? Identity { get; init; }
    /// <summary>Pi 1.5.0 openai-responses.ts getCompat <c>supportsMidConvoEffort</c>, from model metadata: the thinking level travels as
    /// configuration_update input items under a fixed <c>reasoning.effort</c>, so a level change keeps the prompt cache.</summary>
    internal bool SupportsMidConversationEffort { get; init; }
    /// <summary>The model metadata's <c>baseUrl</c>, for isChatGPTSignIn.</summary>
    internal string? ModelBaseUrl { get; init; }
    /// <summary>PiSharp-only: optional HTTP header name (such as <c>api-key</c> for Azure OpenAI / APIM gateways) to carry the API key
    /// instead of <c>Authorization: Bearer</c>. Null keeps the default <c>Authorization: Bearer</c> header.</summary>
    public string? ApiKeyHeaderName { get; init; }
}

public enum ResponsesKeyAuthRequestFailure
{
    InvalidConfiguration, UnsupportedOptions, InvalidRequest, InvalidKey, ResourceLimit
}

public sealed class ResponsesKeyAuthRequestException : Exception
{
    public ResponsesKeyAuthRequestFailure Failure { get; }
    internal ResponsesKeyAuthRequestException(ResponsesKeyAuthRequestFailure failure) : base(failure switch
    {
        ResponsesKeyAuthRequestFailure.UnsupportedOptions => "Unsupported Responses key request options.",
        ResponsesKeyAuthRequestFailure.InvalidRequest => "Responses request model does not match the configured profile.",
        ResponsesKeyAuthRequestFailure.InvalidKey => "Invalid explicit Responses API key.",
        ResponsesKeyAuthRequestFailure.ResourceLimit => "Responses key request exceeds configured limits.",
        _ => "Invalid Responses key request configuration."
    }) => Failure = failure;
}

/// <summary>
/// Pure explicit-key request construction for bounded Responses text/tool/reasoning profiles.
/// No client, environment, credential store, request hook, retry or network operation is acquired.
/// The caller owns each returned request and its content.
/// </summary>
public sealed class ResponsesKeyAuthRequestFactory
{
    private readonly Uri _endpoint;
    private readonly ModelDescriptor _model;
    private readonly ResponsesKeyAuthRequestOptions _options;
    private readonly ResponsesTranscriptProjector _projector;
    private readonly string _modelJson;
    private readonly string _suffix;
    private readonly string _reasoningSuffix;
    // Pi 1.5.0 openai-responses.ts CONFIGURATION_UPDATE_REQUEST_EFFORT: the fixed reasoning.effort while configuration_update items
    // carry the thinking level.
    private const string ConfigurationUpdateRequestEffort = "medium";
    private readonly string? _configurationUpdateEffort, _managedReasoningSuffix;
    private readonly ResponsesTranscriptProjector? _managedProjector;
    private readonly string _toolChoiceSuffix;
    private readonly string _cacheRetention;
    private readonly JsonData? _levelSamplingParams;
    internal sealed record ServiceTierBinding(string? RequestedTier);
    internal static readonly HttpRequestOptionsKey<ServiceTierBinding> RequestedServiceTierKey = new("PiSharp.Responses.RequestedServiceTier");
    internal string? RequestedServiceTier => _options.ServiceTier;
    /// <summary>
    /// Pi 1.5.0 openai-responses.ts getConfigurationUpdateEffort for a credential: null unless the model sends its level as
    /// configuration_update items. isChatGPTSignIn: OpenAI API keys start with <c>sk-</c>, so another credential sent to the openai
    /// provider at <c>https://api.openai.com/v1</c> is a Sign in with ChatGPT access token, which rejects those items.
    /// </summary>
    internal string? ConfigurationUpdateEffort(string apiKey) => _configurationUpdateEffort is not null &&
        !(_model.Provider == "openai" && _options.ModelBaseUrl == "https://api.openai.com/v1" && !apiKey.StartsWith("sk-", StringComparison.Ordinal))
        ? _configurationUpdateEffort : null;
    internal ResponsesKeyAuthRequestOptions Policy => _options;
    private const string Prefix = "{\"model\":";
    private const string InputField = ",\"input\":";

    public ResponsesKeyAuthRequestFactory(Uri endpoint, ModelDescriptor expectedModel,
        ResponsesTranscriptProjectionOptions projectionOptions, ResponsesKeyAuthRequestOptions? options = null)
    {
        _options = options ?? new();
        _withScope = (session, tier, identity) => new(endpoint, expectedModel, projectionOptions,
            _options with { SessionId = session ?? _options.SessionId, ServiceTier = tier ?? _options.ServiceTier, Identity = identity ?? _options.Identity });
        if (_options.OnPayload?.GetInvocationList().Length > 1 || _options.OnResponse?.GetInvocationList().Length > 1 ||
            _options.OnProviderStreamEvent?.GetInvocationList().Length > 1)
            throw Failure(ResponsesKeyAuthRequestFailure.InvalidConfiguration);
        if (endpoint is null || expectedModel is null || projectionOptions is null ||
            _options.MaximumOutputTokens < 16 || _options.MaximumKeyCharacters <= 0 ||
            _options.MaximumEndpointCharacters <= 0 || _options.MaximumModelCharacters <= 0 ||
            _options.MaximumPayloadBytes <= 0 || _options.MaximumPayloadDepth is < 1 or > PiSharp.Contracts.JsonData.MaximumDepth ||
            _options.MaximumSessionIdCharacters <= 0 || !double.IsFinite(_options.MaximumTemperatureMagnitude) ||
            _options.MaximumTemperatureMagnitude <= 0)
            throw Failure(ResponsesKeyAuthRequestFailure.InvalidConfiguration);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") ||
            endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0 ||
            expectedModel.Api != "openai-responses" || !ValidIdentity(expectedModel.Id) ||
            !ValidIdentity(expectedModel.Provider))
            throw Failure(ResponsesKeyAuthRequestFailure.InvalidConfiguration);
        if (endpoint.AbsoluteUri.Length > _options.MaximumEndpointCharacters ||
            expectedModel.Id.Length > _options.MaximumModelCharacters ||
            expectedModel.Provider.Length > _options.MaximumModelCharacters)
            throw Failure(ResponsesKeyAuthRequestFailure.ResourceLimit);
        if (_options.CacheRetention is not (null or "none" or "short" or "long") ||
            _options.PromptCacheKeyMode is not (null or "auto" or "enabled" or "disabled") ||
            !ResponsesServiceTier.Supported(_options.ServiceTier) || _options.PayloadOverrides is not null)
            throw Failure(ResponsesKeyAuthRequestFailure.UnsupportedOptions);
        if (_options.Temperature is { } temperature && !double.IsFinite(temperature))
            throw Failure(ResponsesKeyAuthRequestFailure.InvalidConfiguration);
        if ((_options.MaxOutputTokens is { } requested && requested != 0 &&
                Math.Max(requested, 16) > _options.MaximumOutputTokens) ||
            (_options.Temperature is { } boundedTemperature && Math.Abs(boundedTemperature) > _options.MaximumTemperatureMagnitude))
            throw Failure(ResponsesKeyAuthRequestFailure.ResourceLimit);
        if (_options.SessionAffinityFormat is not ("openai" or "openai-nosession" or "openrouter" or "none") ||
            _options.MaximumHeaders <= 0 || _options.MaximumHeaderCharacters <= 0 || _options.MaximumTotalHeaderCharacters <= 0)
            throw Failure(ResponsesKeyAuthRequestFailure.InvalidConfiguration);
        if (_options.ApiKeyHeaderName is { } configuredKeyHeader)
        {
            if (configuredKeyHeader.Length == 0 || configuredKeyHeader.Length > _options.MaximumHeaderCharacters ||
                configuredKeyHeader.Any(character => !(char.IsAsciiLetterOrDigit(character) || "!#$%&'*+-.^_`|~".Contains(character))) ||
                configuredKeyHeader.Equals("host", StringComparison.OrdinalIgnoreCase) || configuredKeyHeader.Equals("content-length", StringComparison.OrdinalIgnoreCase) ||
                configuredKeyHeader.Equals("content-type", StringComparison.OrdinalIgnoreCase) || configuredKeyHeader.Equals("transfer-encoding", StringComparison.OrdinalIgnoreCase) ||
                configuredKeyHeader.Equals("connection", StringComparison.OrdinalIgnoreCase))
                throw Failure(ResponsesKeyAuthRequestFailure.InvalidConfiguration);
        }
        _toolChoiceSuffix = ToolChoiceField();
        _reasoningSuffix = ReasoningFields(projectionOptions.Reasoning, expectedModel.Provider);
        // Pi 1.5.0 openai-responses.ts getConfigurationUpdateEffort: the chosen level through the thinkingLevelMap. Thinking off sends
        // reasoning.effort as before.
        if (_options.SupportsMidConversationEffort && _options.ReasoningEffort is { } chosen)
        {
            var levels = _options.ThinkingLevelMap?.Value ?? default;
            _configurationUpdateEffort = levels.ValueKind == JsonValueKind.Object && levels.TryGetProperty(chosen, out var mapped) &&
                mapped.ValueKind == JsonValueKind.String ? mapped.GetString()! : chosen;
            _managedReasoningSuffix = ReasoningFields(projectionOptions.Reasoning, expectedModel.Provider, ConfigurationUpdateRequestEffort);
        }
        if (_options.ModelSamplingParamsByThinkingLevel is { } byLevel)
        {
            if (Encoding.UTF8.GetByteCount(byLevel.ToString()) > _options.MaximumPayloadBytes) throw Failure(ResponsesKeyAuthRequestFailure.ResourceLimit);
            // A reasoning summary without an effort requests "medium", as in the reasoning fields.
            var level = _options.ReasoningEffort ?? (_options.ReasoningSummary is not null ? "medium" : "off");
            if (!ThinkingLevelSampling.TrySelect(byLevel.Value, projectionOptions.Reasoning, _options.ThinkingLevelMap?.Value ?? default, level, out var selected))
                throw Failure(ResponsesKeyAuthRequestFailure.InvalidConfiguration);
            if (selected.ValueKind == JsonValueKind.Object) _levelSamplingParams = JsonData.FromElement(selected);
        }
        _cacheRetention = _options.CacheRetention ?? (_options.Environment?.GetValue("PI_CACHE_RETENTION") == "long" ? "long" : "short");
        var session = _cacheRetention == "none" ? null : ClampSessionId(_options.SessionId);
        try
        {
            _projector = new(projectionOptions);
            if (_configurationUpdateEffort is { } effort) _managedProjector = new(projectionOptions with { ConfigurationUpdateEffort = effort });
        }
        catch (ArgumentException) { throw Failure(ResponsesKeyAuthRequestFailure.InvalidConfiguration); }
        _endpoint = endpoint;
        _model = expectedModel;
        _modelJson = JsonSerializer.Serialize(expectedModel.Id);
        _suffix = ",\"stream\":true" +
            (session is not null && _options.PromptCacheKeyMode != "disabled" ? ",\"prompt_cache_key\":" + JsonSerializer.Serialize(session) : "") + CacheFields() + ",\"store\":false" +
            (_options.SupportsMaxOutputTokens && _options.MaxOutputTokens is { } count && count != 0
                ? ",\"max_output_tokens\":" + Math.Max(count, 16).ToString(CultureInfo.InvariantCulture) : "") +
            (_options.Temperature is { } value ? ",\"temperature\":" + (value == 0 ? "0" : JsonSerializer.Serialize(value)) : "") +
            (_options.ServiceTier is { } tier ? ",\"service_tier\":" + JsonSerializer.Serialize(tier) : "");
    }

    // Pi d86654abb8862e201933517d6f1fce9f88dd117f, openai-responses.ts:
    // getPromptCacheRetention/getPromptCacheOptions. These explicit profile controls
    // require no ambient environment lookup or endpoint/provider-name inference.
    private string CacheFields()
    {
        if (_options.SupportsExplicitPromptCacheMode)
        {
            if (_cacheRetention == "none") return ",\"prompt_cache_options\":{\"mode\":\"explicit\"}";
            if (_cacheRetention == "long" && _options.SupportsLongCacheRetention)
                return ",\"prompt_cache_options\":{\"ttl\":\"30m\"}";
            return "";
        }
        return _cacheRetention == "long" && _options.SupportsLongCacheRetention
            ? ",\"prompt_cache_retention\":\"24h\"" : "";
    }

    // StreamOptions.sessionId per request: a factory configured without a session id binds the request's (cached per id). PiSharp-only:
    // the request's service tier (ChatRequest.ServiceTier) also selects a factory configured with that tier. StreamOptions.identity
    // (ChatRequest.Identity) merges over the configured identity the same way.
    private readonly Func<string?, string?, ClientIdentity?, ResponsesKeyAuthRequestFactory> _withScope;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string?, string?, ClientIdentity?), ResponsesKeyAuthRequestFactory> _scoped = new();
    private ResponsesKeyAuthRequestFactory? ScopedTo(ChatRequest? request)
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
        if (request is null || request.Model != _model) throw Failure(ResponsesKeyAuthRequestFailure.InvalidRequest);
        if (explicitApiKey is null || explicitApiKey.Length == 0)
            throw Failure(ResponsesKeyAuthRequestFailure.InvalidKey);
        if (explicitApiKey.Length > _options.MaximumKeyCharacters)
            throw Failure(ResponsesKeyAuthRequestFailure.ResourceLimit);
        // Printable, non-whitespace ASCII only. No provider-specific prefix is inferred.
        foreach (var character in explicitApiKey)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (character is < '!' or > '~') throw Failure(ResponsesKeyAuthRequestFailure.InvalidKey);
        }
        // Sign in with ChatGPT rejects configuration_update items, so it keeps sending the level as reasoning.effort.
        var managed = ConfigurationUpdateEffort(explicitApiKey) is not null;
        var projector = managed ? _managedProjector! : _projector;
        var reasoningSuffix = managed ? _managedReasoningSuffix! : _reasoningSuffix;
        var projected = projector.ProjectInput(request, cancellationToken);
        var tools = projector.ProjectTools(request, cancellationToken);
        CheckDepth(projected.Value, 1, cancellationToken); // Include the new payload object.
        CheckDepth(tools.Value, 1, cancellationToken);
        var input = projected.ToString();
        var toolField = tools.Value.GetArrayLength() == 0 ? "" : ",\"tools\":" + tools.ToString();
        var bytes = (long)Encoding.UTF8.GetByteCount(Prefix) + Encoding.UTF8.GetByteCount(_modelJson) +
            Encoding.UTF8.GetByteCount(InputField) + Encoding.UTF8.GetByteCount(input) + Encoding.UTF8.GetByteCount(_suffix) +
            Encoding.UTF8.GetByteCount(toolField) + Encoding.UTF8.GetByteCount(_toolChoiceSuffix) + Encoding.UTF8.GetByteCount(reasoningSuffix) + 1;
        if (bytes > _options.MaximumPayloadBytes) throw Failure(ResponsesKeyAuthRequestFailure.ResourceLimit);
        cancellationToken.ThrowIfCancellationRequested();
        var payload = Encoding.UTF8.GetBytes(Prefix + _modelJson + InputField + input + _suffix + toolField + _toolChoiceSuffix + reasoningSuffix + "}");
        if (_options.ModelSamplingParams is not null || _levelSamplingParams is not null || _options.SamplingParams is not null)
        {
            var root = JsonNode.Parse(payload, documentOptions: PiSharp.Contracts.JsonData.DocumentOptions)!.AsObject();
            // Pi 06a466935536f8c9bcacb2d5efc0fc021be1bdff openai-responses.ts buildParams: model, effective level, then request keys.
            foreach (var sampling in new[] { _options.ModelSamplingParams, _levelSamplingParams, _options.SamplingParams })
            {
                if (sampling is null || sampling.Value.ValueKind == JsonValueKind.Null) continue;
                if (sampling.Value.ValueKind != JsonValueKind.Object) throw Failure(ResponsesKeyAuthRequestFailure.InvalidConfiguration);
                AdmitHookPayload(sampling, cancellationToken);
                foreach (var property in sampling.Value.EnumerateObject()) root[property.Name] = JsonNode.Parse(property.Value.GetRawText(), documentOptions: PiSharp.Contracts.JsonData.DocumentOptions);
            }
            var merged = JsonData.Parse(root.ToJsonString());
            AdmitHookPayload(merged, cancellationToken);
            payload = Encoding.UTF8.GetBytes(merged.ToString());
        }
        var headers = RequestHeaders(cancellationToken);
        HttpRequestMessage? result = null;
        HttpContent? content = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            content = new ByteArrayContent(payload);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            result = new HttpRequestMessage(HttpMethod.Post, _endpoint) { Content = content };
            content = null; // Request now owns content.
            var authHeaderName = _options.ApiKeyHeaderName ?? "authorization";
            foreach (var header in headers)
                if (header.Value is not null && !header.Key.Equals(authHeaderName, StringComparison.OrdinalIgnoreCase) &&
                    !result.Headers.TryAddWithoutValidation(header.Key, header.Value))
                    throw Failure(ResponsesKeyAuthRequestFailure.UnsupportedOptions);
            // Preserve this explicit-key profile's existing authorization authority.
            if (_options.ApiKeyHeaderName is { Length: > 0 } keyHeader)
            {
                if (!result.Headers.TryAddWithoutValidation(keyHeader, explicitApiKey))
                    throw Failure(ResponsesKeyAuthRequestFailure.UnsupportedOptions);
            }
            else
                result.Headers.Authorization = new AuthenticationHeaderValue("Bearer", explicitApiKey);
            result.Options.Set(RequestedServiceTierKey, new ServiceTierBinding(_options.ServiceTier));
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            result?.Dispose();
            content?.Dispose();
            throw;
        }
    }

    // Pi createClient: identity headers (Pi 1.5.0 getIdentityHeaders), model headers, session affinity, then request headers.
    private Dictionary<string, string?> RequestHeaders(CancellationToken token)
    {
        var headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in ClientIdentities.GetIdentityHeaders(_model.Provider, _endpoint.AbsoluteUri, _options.Identity)) headers[name] = value;
        long supplied = 0;
        void Merge(JsonData? source)
        {
            if (source is null || source.Value.ValueKind == JsonValueKind.Null) return;
            supplied += source.ToString().Length;
            if (supplied > _options.MaximumTotalHeaderCharacters) throw Failure(ResponsesKeyAuthRequestFailure.ResourceLimit);
            if (source.Value.ValueKind != JsonValueKind.Object) throw Failure(ResponsesKeyAuthRequestFailure.InvalidConfiguration);
            foreach (var property in source.Value.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                if (property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    throw Failure(ResponsesKeyAuthRequestFailure.InvalidConfiguration);
                headers[property.Name] = property.Value.GetString();
            }
        }
        Merge(_options.ModelHeaders);
        // openai-responses.ts createClient gets cacheSessionId: no session headers when cache retention is "none".
        if (_options.SessionId is { Length: > 0 } session && _cacheRetention != "none")
        {
            _ = ClampSessionId(session); // Headers use original session; body cache key is clamped separately.
            if (_options.SessionAffinityFormat == "openrouter") headers["x-session-id"] = session;
            else
            {
                if (_options.SessionAffinityFormat == "openai") headers["session-id"] = session;
                headers["x-client-request-id"] = session;
            }
        }
        foreach (var (name, value) in PiSharp.AI.Providers.ProviderHeaderPolicies.OpenCodeSessionHeaders(_model.Provider, _endpoint, _options.SessionId)) headers[name] = value;
        Merge(_options.Headers);
        long total = 0;
        if (headers.Count > _options.MaximumHeaders) throw Failure(ResponsesKeyAuthRequestFailure.ResourceLimit);
        foreach (var header in headers)
        {
            token.ThrowIfCancellationRequested();
            if (header.Key.Length == 0 || header.Key.Any(character => !(char.IsAsciiLetterOrDigit(character) || "!#$%&'*+-.^_`|~".Contains(character))) ||
                header.Value?.Any(character => character != '\t' && (character < ' ' || character > '~')) == true)
                throw Failure(ResponsesKeyAuthRequestFailure.InvalidConfiguration);
            if (header.Key.Equals("host", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("content-length", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("transfer-encoding", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("connection", StringComparison.OrdinalIgnoreCase))
                throw Failure(ResponsesKeyAuthRequestFailure.UnsupportedOptions);
            total += header.Key.Length + (long)(header.Value?.Length ?? 0);
            if (header.Key.Length > _options.MaximumHeaderCharacters || header.Value?.Length > _options.MaximumHeaderCharacters ||
                total > _options.MaximumTotalHeaderCharacters) throw Failure(ResponsesKeyAuthRequestFailure.ResourceLimit);
        }
        return headers;
    }

    private string ToolChoiceField()
    {
        try { return ToolChoiceFieldCore(); }
        catch (Exception error) when (error is InvalidOperationException or JsonException or DecoderFallbackException)
        { throw Failure(ResponsesKeyAuthRequestFailure.InvalidConfiguration); }
    }
    private string ToolChoiceFieldCore()
    {
        if (_options.ToolChoice is not { } choice) return "";
        var json = choice.ToString();
        if (Encoding.UTF8.GetByteCount(json) > _options.MaximumPayloadBytes)
            throw Failure(ResponsesKeyAuthRequestFailure.ResourceLimit);
        var value = choice.Value;
        if (value.ValueKind == JsonValueKind.String)
        {
            if (value.GetString() is not ("auto" or "none" or "required"))
                throw Failure(ResponsesKeyAuthRequestFailure.UnsupportedOptions);
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            if (value.EnumerateObject().Count() != 2 ||
                !value.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "function" ||
                !value.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(name.GetString()))
                throw Failure(ResponsesKeyAuthRequestFailure.UnsupportedOptions);
            if (!ValidText(name.GetString()!)) throw Failure(ResponsesKeyAuthRequestFailure.InvalidConfiguration);
        }
        else throw Failure(ResponsesKeyAuthRequestFailure.UnsupportedOptions);
        CheckDepth(value, 1, CancellationToken.None);
        // Pinned buildParams forwards an explicit choice even with no active declarations.
        // This is a request hint, not validation or authority to execute a tool.
        return ",\"tool_choice\":" + json;
    }
    // Pi d86654abb8862e201933517d6f1fce9f88dd117f, openai-responses.ts:buildParams.
    // Model capability comes from the same explicit profile as transcript projection.
    private string ReasoningFields(bool reasoning, string provider, string? fixedEffort = null)
    {
        if (_options.ReasoningEffort is not (null or "minimal" or "low" or "medium" or "high" or "xhigh" or "max") ||
            _options.ReasoningSummary is not (null or "auto" or "detailed" or "concise"))
            throw Failure(ResponsesKeyAuthRequestFailure.UnsupportedOptions);
        var map = _options.ThinkingLevelMap?.Value ?? default;
        if (_options.ThinkingLevelMap is { } raw)
        {
            if (Encoding.UTF8.GetByteCount(raw.ToString()) > _options.MaximumPayloadBytes)
                throw Failure(ResponsesKeyAuthRequestFailure.ResourceLimit);
            if (map.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
                throw Failure(ResponsesKeyAuthRequestFailure.UnsupportedOptions);
            if (map.ValueKind == JsonValueKind.Object)
                foreach (var field in map.EnumerateObject())
                {
                    if (field.Name is not ("off" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max") ||
                        field.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                        throw Failure(ResponsesKeyAuthRequestFailure.UnsupportedOptions);
                    if (field.Value.ValueKind == JsonValueKind.String && !ValidText(field.Value.GetString()!))
                        throw Failure(ResponsesKeyAuthRequestFailure.InvalidConfiguration);
                }
        }
        if (!reasoning) return "";
        bool Mapped(string level, out JsonElement value)
        {
            value = default;
            return map.ValueKind == JsonValueKind.Object && map.TryGetProperty(level, out value);
        }
        var fields = "";
        var include = provider == "xai";
        if (_options.ReasoningEffort is not null || _options.ReasoningSummary is not null)
        {
            var effort = fixedEffort ?? (_options.ReasoningEffort is { } requested ?
                Mapped(requested, out var mapped) && mapped.ValueKind == JsonValueKind.String ? mapped.GetString()! : requested : "medium");
            fields = ",\"reasoning\":{\"effort\":" + JsonSerializer.Serialize(effort) +
                ",\"summary\":" + JsonSerializer.Serialize(_options.ReasoningSummary ?? "auto") + "}";
            include = true;
        }
        else if (provider != "github-copilot" && !(Mapped("off", out var disabled) && disabled.ValueKind == JsonValueKind.Null))
        {
            var effort = Mapped("off", out var mapped) ? mapped.GetString()! : "none";
            fields = ",\"reasoning\":{\"effort\":" + JsonSerializer.Serialize(effort) + "}";
        }
        if (include) fields += ",\"include\":[\"reasoning.encrypted_content\"]";
        return fields;
    }

    internal void AdmitHookPayload(JsonData payload, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (payload.Value.ValueKind != JsonValueKind.Object) throw Failure(ResponsesKeyAuthRequestFailure.InvalidRequest);
        if (Encoding.UTF8.GetByteCount(payload.ToString()) > _options.MaximumPayloadBytes) throw Failure(ResponsesKeyAuthRequestFailure.ResourceLimit);
        CheckDepth(payload.Value, 0, cancellationToken);
        if (payload.Value.TryGetProperty("max_output_tokens", out var maximum) && maximum.ValueKind == JsonValueKind.Number &&
            (!maximum.TryGetDouble(out var tokens) || !double.IsFinite(tokens) || tokens > _options.MaximumOutputTokens))
            throw Failure(ResponsesKeyAuthRequestFailure.ResourceLimit);
    }
    private static bool ValidText(string value)
    {
        for (var i = 0; i < value.Length; i++)
            if (char.IsSurrogate(value[i]) &&
                (!char.IsHighSurrogate(value[i]) || ++i == value.Length || !char.IsLowSurrogate(value[i]))) return false;
        return true;
    }
    private void CheckDepth(JsonElement value, int parentDepth, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) return;
        var depth = parentDepth + 1;
        if (depth > _options.MaximumPayloadDepth) throw Failure(ResponsesKeyAuthRequestFailure.ResourceLimit);
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject()) CheckDepth(property.Value, depth, cancellationToken);
        else
            foreach (var child in value.EnumerateArray()) CheckDepth(child, depth, cancellationToken);
    }

    private static bool ValidIdentity(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsHighSurrogate(value[index]))
            {
                if (index + 1 >= value.Length || !char.IsLowSurrogate(value[++index])) return false;
            }
            else if (char.IsLowSurrogate(value[index]) || char.IsControl(value[index])) return false;
        }
        return true;
    }
    private string? ClampSessionId(string? value)
    {
        if (value is null) return null;
        if (value.Length > _options.MaximumSessionIdCharacters)
            throw Failure(ResponsesKeyAuthRequestFailure.ResourceLimit);
        var codePoints = 0;
        var end = 0;
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsHighSurrogate(value[index]))
            {
                if (index + 1 >= value.Length || !char.IsLowSurrogate(value[++index]))
                    throw Failure(ResponsesKeyAuthRequestFailure.InvalidConfiguration);
            }
            else if (char.IsLowSurrogate(value[index]))
                throw Failure(ResponsesKeyAuthRequestFailure.InvalidConfiguration);
            // Match Array.from(...).slice(0, 64), preserving complete surrogate pairs.
            if (++codePoints <= 64) end = index + 1;
        }
        return value[..end];
    }
    private static ResponsesKeyAuthRequestException Failure(ResponsesKeyAuthRequestFailure failure) => new(failure);
}
