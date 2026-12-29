using System.Collections.Immutable;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using PiSharp.Contracts;
using PiSharp.AI.Protocols.ProviderShared;
using PiSharp.AI.Authentication;

namespace PiSharp.AI.Protocols.AnthropicMessages;

/// <summary>Actual configured Anthropic key/header-bearer/OAuth/workload-identity request construction. Explicit injected auth only; no ambient acquisition, SDK, send or retry. Existing key-only factory remains separate.
/// A federation request carries no credential: its client's <see cref="AnthropicFederationHandler"/> applies the Bearer token and OAuth beta.</summary>
public sealed class AnthropicMessagesAuthenticatedRequestFactory
{
    private readonly Uri _endpoint;
    private readonly ModelDescriptor _model;
    private readonly AnthropicMessagesKeyAuthRequestOptions _options;
    private readonly AnthropicMessagesRequestProjector _projector;
    private readonly AnthropicMessagesRequestOptions _threadProjection;
    private readonly bool _automaticThreadBeta;
    private readonly ImmutableArray<KeyValuePair<string, string?>> _headers;
    private readonly AnthropicInjectedAuthenticationBinding _authentication;

    /// <summary>Non-null when requests rely on workload identity federation (Pi 06a46693 anthropic-messages.ts getAnthropicFederation):
    /// a federation resolution whose request headers own no authorization, x-api-key or cf-aig-authorization value.</summary>
    public AnthropicFederationConfiguration? Federation { get; }

    public AnthropicMessagesAuthenticatedRequestFactory(Uri baseUri, ModelDescriptor expectedModel,
        AnthropicMessagesRequestOptions projectionOptions, AnthropicInjectedAuthenticationBinding authentication,
        AnthropicMessagesKeyAuthRequestOptions? options = null)
    {
        _options = (options ?? new()) with { SessionAffinityHeader = options?.SessionAffinityHeader ?? "x-session-affinity" };
        _withScope = (session, tier, identity) => new(baseUri, expectedModel, projectionOptions, authentication,
            AnthropicMessagesKeyAuthRequestFactory.TierOptions(_options with { SessionId = session ?? _options.SessionId, Identity = identity ?? _options.Identity }, tier, expectedModel));
        _createWithoutPreferredStrict = () => new(baseUri, expectedModel, projectionOptions with { DisablePreferredStrictTools = true }, authentication, _options);
        ArgumentNullException.ThrowIfNull(authentication); _authentication = authentication;
        if (authentication.Kind == AuthenticationKind.WorkloadIdentityFederation
                ? authentication.Authentication.Secret.Length != 0 || authentication.Federation is null
                : authentication.Authentication.Secret.Length is < 1 or > 4096 || authentication.Kind is not (AuthenticationKind.ApiKey or AuthenticationKind.BearerToken))
            throw Fail(AnthropicMessagesKeyAuthRequestFailure.InvalidKey);
        if (baseUri is null || expectedModel is null || projectionOptions is null ||
            !double.IsFinite(_options.MaximumTokenMagnitude) || _options.MaximumTokenMagnitude <= 0 ||
            _options.MaxTokens is { } tokens && !double.IsFinite(tokens) || _options.MaximumKeyCharacters <= 0 || _options.MaximumBaseUriCharacters <= 0 ||
            _options.MaximumPayloadBytes <= 0 || _options.MaximumPayloadDepth is < 1 or > PiSharp.Contracts.JsonData.MaximumDepth || _options.MaximumHeaders <= 0 ||
            _options.MaximumHeaderCharacters <= 0 || _options.MaximumTotalHeaderCharacters <= 0 ||
            !baseUri.IsAbsoluteUri || baseUri.Scheme is not ("http" or "https") || baseUri.UserInfo.Length != 0 ||
            baseUri.Fragment.Length != 0 || baseUri.Query.Length != 0 || expectedModel.Api != "anthropic-messages" ||
            string.IsNullOrWhiteSpace(expectedModel.Id) || string.IsNullOrWhiteSpace(expectedModel.Provider)) throw Fail(AnthropicMessagesKeyAuthRequestFailure.InvalidConfiguration);
        if (baseUri.AbsoluteUri.Length > _options.MaximumBaseUriCharacters ||
            authentication.Authentication.Secret.Length > _options.MaximumKeyCharacters ||
            Math.Abs(_options.MaxTokens ?? projectionOptions.MaximumTokens) > _options.MaximumTokenMagnitude)
            throw Fail(AnthropicMessagesKeyAuthRequestFailure.ResourceLimit);
        HeaderValue(authentication.Authentication.Secret);
        if (expectedModel.Provider != "anthropic" || projectionOptions.OAuthProjection && !authentication.UseOAuthProjection)
            throw Fail(AnthropicMessagesKeyAuthRequestFailure.UnsupportedOptions);
        // SDK buildURL appends the resource path to a configured base path rather than replacing it.
        try { _endpoint = new Uri(baseUri.AbsoluteUri.TrimEnd('/') + "/v1/messages?beta=true"); }
        catch (UriFormatException) { throw Fail(AnthropicMessagesKeyAuthRequestFailure.InvalidConfiguration); }
        _model = expectedModel;
        var merged = new Dictionary<string, string?>(StringComparer.Ordinal);
        long supplied = 0;
        ReadHeaders(_options.RuntimeHeaders, merged, ref supplied);
        var configured = new Dictionary<string, string?>(StringComparer.Ordinal);
        // Pi 1.5.0 anthropic-messages.ts createClient: the API key path sends getIdentityHeaders(model, identity) below every other
        // header; the OAuth path sends Claude Code's identity headers instead of the client identity.
        if (!authentication.UseOAuthProjection)
            foreach (var (name, value) in ClientIdentities.GetIdentityHeaders(expectedModel.Provider, baseUri.AbsoluteUri, _options.Identity)) configured[name] = value;
        configured["accept"] = "application/json"; configured["anthropic-dangerous-direct-browser-access"] = "true";
        if (_options.SessionAffinityHeader is not ("x-session-affinity" or "x-session-id"))
            throw Fail(AnthropicMessagesKeyAuthRequestFailure.InvalidConfiguration);
        if (_options.SessionId is not null)
        {
            HeaderValue(_options.SessionId);
            if (_options.SessionId.Length > _options.MaximumHeaderCharacters) throw Fail(AnthropicMessagesKeyAuthRequestFailure.ResourceLimit);
            if (!authentication.UseOAuthProjection && _options.SendSessionAffinityHeaders == true && projectionOptions.CacheRetention != AnthropicCacheRetention.None && _options.SessionId.Length != 0)
                configured[_options.SessionAffinityHeader!] = _options.SessionId;
        }
        if (authentication.UseOAuthProjection) { configured["user-agent"] = "claude-cli/2.1.322"; configured["x-app"] = "cli"; }
        ReadHeaders(_options.ModelHeaders, configured, ref supplied);
        foreach (var header in authentication.Headers) configured[header.Key] = header.Value;
        ReadHeaders(_options.Headers, configured, ref supplied);
        if (authentication.Federation is { } federation)
        {
            // hasRequestAuth(apiKey, options.headers): option-owned auth wins over federation, as upstream.
            var requestHeaders = new Dictionary<string, string?>(StringComparer.Ordinal); long ignored = 0;
            ReadHeaders(_options.Headers, requestHeaders, ref ignored);
            if (!AnthropicWorkloadIdentityFederation.HasRequestAuth(null, requestHeaders)) Federation = federation;
        }
        var betaFeatures = projectionOptions.BetaFeatures;
        foreach (var header in configured)
            if (header.Key.Equals("anthropic-beta", StringComparison.OrdinalIgnoreCase))
                betaFeatures = header.Value is null ? [] : header.Value.Split(',').Select(value => value.Trim()).Where(value => value.Length != 0)
                    .Distinct(StringComparer.Ordinal).ToImmutableArray();
        foreach (var header in configured) merged[header.Key] = header.Value;
        _headers = merged.ToImmutableArray();
        _automaticThreadBeta = betaFeatures.IsDefault;
        try
        {
            // Replay the response with the same effective options as the outgoing request, including
            // OAuth tool-name conversion selected by authentication rather than the caller's defaults.
            _threadProjection = projectionOptions with
            {
                BetaFeatures = betaFeatures, OAuthProjection = authentication.UseOAuthProjection,
                MaximumOutputBytes = Math.Min(projectionOptions.MaximumOutputBytes, _options.MaximumPayloadBytes),
                MaximumOutputCharacters = Math.Min(projectionOptions.MaximumOutputCharacters, _options.MaximumPayloadBytes),
                MaximumJsonDepth = Math.Min(projectionOptions.MaximumJsonDepth, _options.MaximumPayloadDepth)
            };
            _projector = new(_threadProjection);
        }
        catch (ArgumentException) { throw Fail(AnthropicMessagesKeyAuthRequestFailure.InvalidConfiguration); }
    }

    // Pi 1.2.0 buildParams(disablePreferredStrictTools): the same request with strict "prefer" tools sent non-strict (cached).
    private readonly Func<AnthropicMessagesAuthenticatedRequestFactory> _createWithoutPreferredStrict;
    private AnthropicMessagesAuthenticatedRequestFactory? _withoutPreferredStrict;
    private AnthropicMessagesAuthenticatedRequestFactory WithoutPreferredStrict() =>
        Volatile.Read(ref _withoutPreferredStrict) ?? Interlocked.CompareExchange(ref _withoutPreferredStrict, _createWithoutPreferredStrict(), null) ?? _withoutPreferredStrict!;
    // StreamOptions.sessionId per request: a factory configured without a session id binds the request's (cached per id). PiSharp-only:
    // the request's service tier (ChatRequest.ServiceTier) also selects a factory configured with that tier. StreamOptions.identity
    // (ChatRequest.Identity) merges over the configured identity the same way.
    private readonly Func<string?, string?, ClientIdentity?, AnthropicMessagesAuthenticatedRequestFactory> _withScope;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string?, string?, ClientIdentity?), AnthropicMessagesAuthenticatedRequestFactory> _scoped = new();
    private AnthropicMessagesAuthenticatedRequestFactory? ScopedTo(ChatRequest? request)
    {
        var session = _options.SessionId is null ? request?.SessionId : null;
        var tier = request?.ServiceTier is { } requested && ServiceTiers.Normalize(requested) is { } wire && wire != _options.PiSharpTier ? wire : null;
        var identity = request?.Identity is { } asked && ClientIdentities.Merge(_options.Identity, asked) is { } merged && merged != _options.Identity ? merged : null;
        if (session is null && tier is null && identity is null) return null;
        if (_scoped.Count > 32) _scoped.Clear();
        return _scoped.GetOrAdd((session, tier, identity), key => _withScope(key.Item1, key.Item2, key.Item3));
    }

    public HttpRequestMessage Create(ChatRequest request, CancellationToken cancellationToken = default)
        => ScopedTo(request) is { } scoped ? scoped.Create(request, cancellationToken) : CreateCore(request, cancellationToken, null);

    public AnthropicMessagesPreparedRequest Prepare(ChatRequest request, CancellationToken cancellationToken = default)
    {
        if (ScopedTo(request) is { } scoped) return scoped.Prepare(request, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (request is null || request.Model != _model) throw Fail(AnthropicMessagesKeyAuthRequestFailure.InvalidRequest);
        if (!_threadProjection.DisablePreferredStrictTools && StrictToolLimits.HasExceeded(_options.SessionId ?? request.SessionId))
            return WithoutPreferredStrict().Prepare(request, cancellationToken);
        var details = _projector.ProjectWithDetails(request, cancellationToken);
        var projected = AnthropicMessagesPreparedRequest.Project(details.Payload, Raw, cancellationToken);
        _ = PreparedHeaders(projected);
        return new(projected, _options, (payload, token) => CreateCore(request, token, payload), cancellationToken)
        { Fallback = details.HasPreferredStrictTools ? token =>
            {
                StrictToolLimits.MarkExceeded(_options.SessionId ?? request.SessionId);
                return WithoutPreferredStrict().Prepare(request, token);
            } : null };
    }

    private HttpRequestMessage CreateCore(ChatRequest request, CancellationToken cancellationToken, JsonData? prepared)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request is null || request.Model != _model) throw Fail(AnthropicMessagesKeyAuthRequestFailure.InvalidRequest);
        if (prepared is null && !_threadProjection.DisablePreferredStrictTools && StrictToolLimits.HasExceeded(_options.SessionId ?? request.SessionId))
            return WithoutPreferredStrict().CreateCore(request, cancellationToken, null);
        var details = prepared is null ? _projector.ProjectWithDetails(request, cancellationToken) : null;
        var projected = prepared ?? details!.Payload;
        var threadSession = _options.SessionId ?? request.SessionId;
        var threadEligible = AnthropicThreadContext.Eligible(_threadProjection, _model, _endpoint, threadSession);
        if (threadEligible && _automaticThreadBeta) projected = AnthropicThreadContext.WithBeta(projected);
        CheckDepth(projected.Value, 0, cancellationToken);
        var headers = PreparedHeaders(projected);
        // Count the exact compact raw representation before allocating UTF-8 or acquiring an HTTP request/content.
        long bytes = 2; var fields = 0;
        var utf16Root = projected.Value.EnumerateObject().Any(property => !JsonUtf16.IsWellFormed(JsonUtf16.GetName(property)));
        foreach (var property in projected.Value.EnumerateObject())
        {
            var name = JsonUtf16.GetName(property); if (name == "betas") continue;
            var raw = prepared is null ? Raw(property) : property.Value.GetRawText();
            bytes += Encoding.UTF8.GetByteCount(utf16Root ? JsonUtf16.Quote(name) : JsonSerializer.Serialize(name)) + 1L + Encoding.UTF8.GetByteCount(raw) + (fields++ == 0 ? 0 : 1);
            if (bytes > _options.MaximumPayloadBytes) throw Fail(AnthropicMessagesKeyAuthRequestFailure.ResourceLimit);
        }
        var tierFields = AnthropicServiceTier.Fields(_options, projected.Value).ToList();
        bytes += AnthropicServiceTier.Bytes(tierFields, ref fields);
        if (bytes > _options.MaximumPayloadBytes) throw Fail(AnthropicMessagesKeyAuthRequestFailure.ResourceLimit);
        cancellationToken.ThrowIfCancellationRequested();
        using var buffer = new MemoryStream((int)bytes);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            if (!AnthropicMessagesPreparedRequest.WriteUtf16Root(writer, projected,
                property => prepared is null ? Raw(property) : property.Value.GetRawText(), tierFields, true, cancellationToken))
            {
            writer.WriteStartObject();
            foreach (var property in projected.Value.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = JsonUtf16.GetName(property); if (name == "betas") continue;
                writer.WritePropertyName(name); writer.WriteRawValue(prepared is null ? Raw(property) : property.Value.GetRawText(), skipInputValidation: true);
            }
            foreach (var (name, value) in tierFields) writer.WriteString(name, value);
            writer.WriteEndObject();
            }
        }
        if (buffer.Length > _options.MaximumPayloadBytes) throw Fail(AnthropicMessagesKeyAuthRequestFailure.ResourceLimit);
        cancellationToken.ThrowIfCancellationRequested();
        HttpRequestMessage? result = null; HttpContent? content = null;
        try
        {
            content = new ByteArrayContent(buffer.ToArray());
            result = new(HttpMethod.Post, _endpoint) { Content = content }; content = null;
            foreach (var pair in headers)
                if (pair.Key.Equals("content-type", StringComparison.OrdinalIgnoreCase)) result.Content!.Headers.ContentType = new MediaTypeHeaderValue(pair.Value);
                else if (!result.Headers.TryAddWithoutValidation(pair.Key, pair.Value)) throw Fail(AnthropicMessagesKeyAuthRequestFailure.UnsupportedOptions);
            if (details?.HasPreferredStrictTools == true)
            {
                var session = _options.SessionId ?? request.SessionId;
                result.Options.Set(AnthropicStrictToolsFallback.SessionKey, session);
                result.Options.Set(AnthropicStrictToolsFallback.RequestKey, token =>
                {
                    StrictToolLimits.MarkExceeded(session);
                    return WithoutPreferredStrict().CreateCore(request, token, null);
                });
            }
            if (threadEligible && !request.DisableContinuation)
            {
                var full = AnthropicThreadJson.Parse(Encoding.UTF8.GetString(buffer.ToArray())).AsObject();
                if (projected.Value.TryGetUtf16Property("betas", out var betas)) full["betas"] = AnthropicThreadJson.Parse(betas.GetRawText());
                result.Options.Set(AnthropicThreadContext.RequestKey, new(_options.ThreadStore ?? AnthropicMessageThreadStore.Shared,
                    threadSession!, _model, _endpoint.AbsoluteUri, JsonData.Parse(AnthropicThreadJson.Serialize(full)), _threadProjection,
                    (payload, token) => CreateCore(request, token, payload)));
            }
            cancellationToken.ThrowIfCancellationRequested(); return result;
        }
        catch (AnthropicMessagesKeyAuthRequestException) { result?.Dispose(); content?.Dispose(); throw; }
        catch (OperationCanceledException) { result?.Dispose(); content?.Dispose(); throw; }
        catch (Exception) { result?.Dispose(); content?.Dispose(); throw Fail(AnthropicMessagesKeyAuthRequestFailure.InvalidConfiguration); }
    }
    private Dictionary<string,string> PreparedHeaders(JsonData projected)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["anthropic-version"] = "2023-06-01" };
        var removedAuth = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_authentication.UseOAuthProjection) headers["Authorization"] = "Bearer " + _authentication.ApiKey;
        else if (_authentication.ApiKey is { } key) headers["x-api-key"] = key;
        foreach (var pair in _headers)
            if (pair.Value is null) { headers.Remove(pair.Key); if (pair.Key.Equals("x-api-key", StringComparison.OrdinalIgnoreCase) || pair.Key.Equals("authorization", StringComparison.OrdinalIgnoreCase)) removedAuth.Add(pair.Key); }
            else
            {
                var value = pair.Value.Trim(' ', '\t'); removedAuth.Remove(pair.Key);
                if (pair.Key.Equals("x-stainless-helper", StringComparison.OrdinalIgnoreCase) && headers.TryGetValue(pair.Key, out var prior))
                    value = string.Join(", ", (prior + "," + value).Split(',').Select(token => token.Trim()).Where(token => token.Length != 0).Distinct(StringComparer.Ordinal));
                headers[pair.Key] = value;
            }
        headers["content-type"] = "application/json"; // SDK's JSON encoder body headers override client defaults.
        if (projected.Value.TryGetUtf16Property("betas", out var betas))
            headers["anthropic-beta"] = string.Join(',', betas.EnumerateArray().Select(value => value.GetString()));
        AnthropicServiceTier.AddBeta(headers, _options);
        if (Federation is null && !(headers.TryGetValue("x-api-key", out var admittedKey) && admittedKey.Length != 0) &&
            !(headers.TryGetValue("authorization", out var admittedBearer) && admittedBearer.Length != 0) && removedAuth.Count == 0)
            throw Fail(AnthropicMessagesKeyAuthRequestFailure.UnsupportedOptions);
        CheckHeaders(headers);
        return headers;
    }
    private string Raw(JsonProperty property) => JsonUtf16.GetName(property) == "max_tokens" && _options.MaxTokens is { } count
        ? Number(count) : property.Value.GetRawText();
    // Same bounded finite-double representation as the accepted transcript projector. Full shortest-digit ECMAScript qualification remains open.
    private static string Number(double value)
    {
        if (value == 0) return "0";
        var negative = value < 0; var text = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        var exponentAt = text.IndexOf('E'); var exponent = exponentAt >= 0 ? int.Parse(text.AsSpan(exponentAt + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : 0;
        var significand = exponentAt >= 0 ? text[..exponentAt] : text; var dot = significand.IndexOf('.');
        var position = (dot >= 0 ? dot : significand.Length) + exponent; var digits = significand.Replace(".", "", StringComparison.Ordinal);
        while (digits.Length > 1 && digits[0] == '0') { digits = digits[1..]; position--; }
        while (digits.Length > 1 && digits[^1] == '0') digits = digits[..^1];
        var prefix = negative ? "-" : "";
        if (position > 0 && position <= 21) return prefix + (position >= digits.Length ? digits + new string('0', position - digits.Length) : digits.Insert(position, "."));
        if (position <= 0 && position > -6) return prefix + "0." + new string('0', -position) + digits;
        var power = position - 1;
        return prefix + digits[0] + (digits.Length > 1 ? "." + digits[1..] : "") + "e" + (power >= 0 ? "+" : "") + power.ToString(CultureInfo.InvariantCulture);
    }
    private void ReadHeaders(JsonData? source, Dictionary<string, string?> destination, ref long supplied)
    {
        if (source is null) return;
        var raw = source.ToString(); supplied += raw.Length;
        if (supplied > _options.MaximumTotalHeaderCharacters) throw Fail(AnthropicMessagesKeyAuthRequestFailure.ResourceLimit);
        JsonData strict;
        try { strict = JsonData.Parse(raw); }
        catch (Exception) { throw Fail(AnthropicMessagesKeyAuthRequestFailure.InvalidConfiguration); }
        if (strict.Value.ValueKind != JsonValueKind.Object) throw Fail(AnthropicMessagesKeyAuthRequestFailure.InvalidConfiguration);
        foreach (var property in strict.Value.EnumerateObject())
        {
            HeaderName(property.Name);
            if (property.Name.Equals("host", StringComparison.OrdinalIgnoreCase) || property.Name.Equals("content-length", StringComparison.OrdinalIgnoreCase) ||
                property.Name.Equals("transfer-encoding", StringComparison.OrdinalIgnoreCase) || property.Name.Equals("connection", StringComparison.OrdinalIgnoreCase))
                throw Fail(AnthropicMessagesKeyAuthRequestFailure.UnsupportedOptions);
            if (property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) throw Fail(AnthropicMessagesKeyAuthRequestFailure.InvalidConfiguration);
            string? value;
            try { value = property.Value.GetString(); }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            { throw Fail(AnthropicMessagesKeyAuthRequestFailure.InvalidConfiguration); }
            if (value is not null) HeaderValue(value);
            if (property.Name.Length > _options.MaximumHeaderCharacters || value?.Length > _options.MaximumHeaderCharacters)
                throw Fail(AnthropicMessagesKeyAuthRequestFailure.ResourceLimit);
            destination[property.Name] = value;
            if (destination.Count > _options.MaximumHeaders) throw Fail(AnthropicMessagesKeyAuthRequestFailure.ResourceLimit);
        }
    }
    private void CheckHeaders(Dictionary<string, string> headers)
    {
        long total = 0;
        foreach (var header in headers)
        {
            HeaderName(header.Key); HeaderValue(header.Value); total += header.Key.Length + (long)header.Value.Length;
            if (header.Key.Length > _options.MaximumHeaderCharacters || header.Value.Length > _options.MaximumHeaderCharacters ||
                total > _options.MaximumTotalHeaderCharacters) throw Fail(AnthropicMessagesKeyAuthRequestFailure.ResourceLimit);
        }
        if (headers.Count > _options.MaximumHeaders) throw Fail(AnthropicMessagesKeyAuthRequestFailure.ResourceLimit);
    }
    private void CheckDepth(JsonElement value, int depth, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) return;
        if (++depth > _options.MaximumPayloadDepth) throw Fail(AnthropicMessagesKeyAuthRequestFailure.ResourceLimit);
        if (value.ValueKind == JsonValueKind.Object) foreach (var property in value.EnumerateObject()) CheckDepth(property.Value, depth, token);
        else foreach (var item in value.EnumerateArray()) CheckDepth(item, depth, token);
    }
    private static void HeaderName(string value)
    {
        if (value.Length == 0 || value.Any(character => !(char.IsAsciiLetterOrDigit(character) || "!#$%&'*+-.^_`|~".Contains(character))))
            throw Fail(AnthropicMessagesKeyAuthRequestFailure.InvalidConfiguration);
    }
    private static void HeaderValue(string value)
    {
        if (value.Any(character => character is not '\t' && (character is < ' ' or > '~')))
            throw Fail(AnthropicMessagesKeyAuthRequestFailure.InvalidConfiguration);
    }
    private static AnthropicMessagesKeyAuthRequestException Fail(AnthropicMessagesKeyAuthRequestFailure failure) => new(failure);
}
