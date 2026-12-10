// Pi 06a466935536f8c9bcacb2d5efc0fc021be1bdff (MIT): packages/coding-agent/src/core/model-runtime.ts (prepareRequest: auth resolved
// before every request, a stored credential owns the provider), packages/ai/src/auth/resolve.ts, providers/amazon-bedrock.ts,
// providers/openai-codex.ts, providers/github-copilot.ts (filterModels), providers/cloudflare-workers-ai.ts and
// providers/cloudflare-ai-gateway.ts (resolveCloudflareModel).
using System.Collections.Immutable;
using System.Text.Json;
using PiSharp.AI;
using PiSharp.AI.Authentication.OAuth;
using PiSharp.AI.Catalogs;
using PiSharp.AI.Protocols.Bedrock;
using PiSharp.AI.Protocols.OpenAICodexResponses;
using PiSharp.AI.Providers;
using PiSharp.Cli.Authentication;

namespace PiSharp.Cli.Commands;

/// <summary>
/// The live route for providers whose auth resolves for every request (amazon-bedrock, openai-codex, github-copilot,
/// cloudflare-workers-ai, cloudflare-ai-gateway), and the stored auth.json credential of the other static-key live providers.
/// </summary>
internal sealed class LiveProviderRoute
{
    internal static bool Handles(string provider) =>
        provider is "amazon-bedrock" or "openai-codex" or "github-copilot" or "cloudflare-workers-ai" or "cloudflare-ai-gateway" or "google-vertex" or "google-ai-ultra";

    /// <summary>The APIs each routed provider serves (providers/*.ts api maps).</summary>
    internal static bool SupportsApi(string provider, string api) => provider switch
    {
        "amazon-bedrock" => api == "bedrock-converse-stream",
        "google-vertex" => api == "google-vertex",
        "google-ai-ultra" => api == "google-interactions",
        "openai-codex" => api == "openai-codex-responses",
        "github-copilot" or "cloudflare-ai-gateway" => api is "anthropic-messages" or "openai-completions" or "openai-responses",
        "cloudflare-workers-ai" => api == "openai-completions",
        _ => false
    };

    private readonly LiveSessionSelection selection;
    private readonly ProviderLiveAuthentication authentication;
    private readonly LiveRouteRuntime runtime;
    private readonly PiSharp.Cli.Authentication.LiveProcessEnvironment environment;

    /// <summary>The AWS credential chain's client (STS, SSO, container and instance metadata), shared for the session.</summary>
    private readonly Lazy<HttpMessageInvoker> credentialHttp;

    private LiveProviderRoute(LiveSessionSelection selection, ProviderLiveAuthentication authentication, LiveRouteRuntime runtime,
        PiSharp.Cli.Authentication.LiveProcessEnvironment environment)
    {
        this.selection = selection; this.authentication = authentication; this.runtime = runtime; this.environment = environment;
        credentialHttp = new(() => (runtime.CreateAuthHttp ?? (() => new HttpClient()))());
    }

    /// <summary>
    /// Connects a routed provider (its auth must resolve now, as upstream refuses an unconfigured provider), or returns a static-key
    /// connection for another catalog provider with a stored auth.json credential. Null leaves the environment-key route unchanged.
    /// </summary>
    internal static LiveSessionConnection? TryConnect(LiveSessionSelection selection, LiveRouteRuntime runtime)
    {
        var provider = selection.Model.Provider;
        if (provider == "anthropic" || ProviderAuthCatalog.Find(provider) is not { } entry) return null;
        var store = runtime.OpenCredentials();
        // Other providers: only a stored OAuth credential (/login) is resolved here; stored api_key entries, models.json and the
        // environment are the catalog registry's (getApiKeyAndHeaders). A source that holds nothing yet reads no entry.
        if (!Handles(provider) && (provider == "azure" || entry.OAuth is null || store is null ||
            store.ReadEntryAsync(provider, CancellationToken.None).GetAwaiter().GetResult() is not { Type: "oauth" })) return null;
        var environment = runtime.CreateEnvironment();
        var authentication = new ProviderLiveAuthentication(entry, store, environment, runtime.CreateAuthHttp ?? (() => new HttpClient()), runtime.Time,
            runtime.OAuthFlows is { } flows ? context => flows(provider, context) : null);
        ProviderResolvedAuth? resolved;
        try { resolved = authentication.ResolveAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult(); }
        catch (OAuthLifecycleException error) when (error.Failure == OAuthLifecycleFailure.Refresh)
        { throw new LiveSessionException("LiveAuthenticationFailed", "OAuth refresh failed for " + provider); }
        catch (Exception error) when (error is OAuthLifecycleException or InvalidDataException or InvalidOperationException or IOException)
        { throw new LiveSessionException("LiveAuthenticationFailed", error is OAuthLifecycleException ? "Credential store read failed for " + provider : error.Message); }
        if (!Handles(provider))
        {
            // A stored OAuth credential owns the provider. Anthropic Messages, Completions and Responses resolve it before every request
            // (refresh included); other APIs bind the access token for the session.
            if (resolved is null || resolved.ApiKey is null && resolved.Headers is null)
                throw new LiveSessionException("MissingLiveApiKey", "Provider is not configured: " + provider);
            if (selection.Model.Api is "anthropic-messages" or "openai-completions" or "openai-responses")
                return new(selection, runtime.CreateHttpHandler(), string.Empty) { ProviderRoute = new LiveProviderRoute(selection, authentication, runtime, environment),
                    CacheRetention = LiveSessionConnection.ResolveCacheRetention(resolved?.Environment?.GetValueOrDefault("PI_CACHE_RETENTION"), environment.Get("PI_CACHE_RETENTION")) };
            if (resolved.ApiKey is not { Length: > 0 } key || key.Length > 4096 || key.Any(char.IsControl))
                throw new LiveSessionException("MissingLiveApiKey", "Provider is not configured: " + provider);
            return new(selection, runtime.CreateHttpHandler(), key) { CacheRetention = LiveSessionConnection.ResolveCacheRetention(
                resolved.Environment?.GetValueOrDefault("PI_CACHE_RETENTION"), environment.Get("PI_CACHE_RETENTION")) };
        }
        if (resolved is null)
            throw new LiveSessionException("MissingLiveApiKey", provider switch
            {
                "openai-codex" => "Run /login to sign in to OpenAI Codex before launching the live session.",
                "google-ai-ultra" => "Run /login to sign in to Google AI Ultra plan before launching the live session.",
                _ => $"Run /login, or set {string.Join(" or ", entry.EnvironmentVariables)}, before launching the live session."
            });
        // providers/github-copilot.ts filterModels: an OAuth credential's availableModelIds hide every other model.
        if (provider == "github-copilot" && GitHubCopilotOAuth.AvailableModels(authentication.LastCredential) is { } available && !available.Contains(selection.Model.Id))
            throw new LiveSessionException("UnknownLiveModel", "The selected GitHub Copilot model is not available to this account.");
        return new(selection, runtime.CreateHttpHandler(), string.Empty) { ProviderRoute = new LiveProviderRoute(selection, authentication, runtime, environment),
                    CacheRetention = LiveSessionConnection.ResolveCacheRetention(resolved?.Environment?.GetValueOrDefault("PI_CACHE_RETENTION"), environment.Get("PI_CACHE_RETENTION")) };
    }

    private async ValueTask<ProviderResolvedAuth> CurrentAsync(CancellationToken token) =>
        await authentication.ResolveAsync(token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Provider is not configured: " + selection.Model.Provider);

    /// <summary>Binds the provider's protocol for the main route or a summary (no caching; thinking off unless <paramref name="thinking"/>,
    /// a summary carrying a reasoning level, keeps the route's thinking binding).</summary>
    internal NativeHttpModelProvider Create(HttpMessageHandler? handler, int maximum, bool summary, bool thinking = false, string? cacheRetention = null)
    {
        var model = selection.Model; var definition = selection.Definition; var plain = summary && !thinking;
        switch (model.Provider)
        {
            case "amazon-bedrock":
                return NativeProviderFactory.CreateBedrock(model, definition.Raw, new BedrockConverseOptions
                {
                    MaxTokens = maximum, CacheRetention = summary ? "none" : cacheRetention,
                    ThinkingBudgets = runtime.ThinkingBudgets is { } budgets ? budgets.Value.EnumerateObject().ToImmutableDictionary(p => p.Name, p => p.Value.GetInt32()) : null,
                    Auth = async token => { var auth = await CurrentAsync(token).ConfigureAwait(false); return (auth.ApiKey, auth.Environment); }
                }, new AwsEnvironment(environment.Get, runtime.HomeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    credentialHttp.Value, runtime.Time) { RunCredentialProcess = AwsCredentialProcess.RunAsync }, handler, plain && Levels(definition).Contains("off") ? "off" : null);
            case "openai-codex":
                return NativeProviderFactory.CreateCodexResponses(model, definition.Raw, new OpenAICodexResponsesOptions
                {
                    // Pi 1.6.0: the Codex provider no longer ignores maxTokens (max_output_tokens unless compat.supportsMaxOutputTokens is false).
                    MaxTokens = maximum,
                    CacheRetention = summary ? "none" : cacheRetention,
                    ModelHeaders = Headers(definition),
                    Transport = runtime.Transport,
                    WebSocketConnectTimeout = runtime.WebSocketConnectTimeout,
                }, async token => (await CurrentAsync(token).ConfigureAwait(false)).ApiKey ?? throw new InvalidOperationException("No API key for provider: openai-codex"),
                    handler, plain && Levels(definition).Contains("off") ? "off" : null);
            case "google-vertex":
            {
                var adc = new PiSharp.AI.Protocols.GoogleVertex.GoogleApplicationDefaultCredentials(credentialHttp.Value, environment.Get,
                    runtime.HomeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), runtime.Time);
                return NativeProviderFactory.CreateGoogleVertexRoute(model, definition.Raw, async token =>
                {
                    var auth = await CurrentAsync(token).ConfigureAwait(false);
                    string? Value(string name) => auth.Environment is { } scoped && scoped.TryGetValue(name, out var value) && value.Length != 0 ? value : environment.Get(name);
                    var project = Value("GOOGLE_CLOUD_PROJECT") ?? environment.Get("GCLOUD_PROJECT");
                    var location = Value("GOOGLE_CLOUD_LOCATION");
                    if (auth.ApiKey is { Length: > 0 } key)
                        return new(PiSharp.AI.Protocols.GoogleVertex.GoogleVertexEndpoints.ApiKey(model.Id, definition.BaseUrl), key, true, project ?? "-", location ?? "-");
                    if (project is null) throw new InvalidOperationException("Vertex AI requires a project ID. Set GOOGLE_CLOUD_PROJECT/GCLOUD_PROJECT or pass project in options.");
                    if (location is null) throw new InvalidOperationException("Vertex AI requires a location. Set GOOGLE_CLOUD_LOCATION or pass location in options.");
                    var access = await adc.AccessTokenAsync(auth.Environment?.GetValueOrDefault("GOOGLE_APPLICATION_CREDENTIALS"), token).ConfigureAwait(false);
                    return new(PiSharp.AI.Protocols.GoogleVertex.GoogleVertexEndpoints.Adc(model.Id, project, location, definition.BaseUrl), access, false, project, location);
                }, maximum, plain, handler, runtime.ThinkingBudgets);
            }
            case "google-ai-ultra":
                return NativeProviderFactory.CreateGoogleInteractionsRoute(model, definition.Raw, async token =>
                {
                    var auth = await CurrentAsync(token).ConfigureAwait(false);
                    return new ProviderRequestAuth(auth.ApiKey, auth.BaseUrl ?? definition.BaseUrl, auth.Headers);
                }, maximum, plain, handler, runtime.ThinkingBudgets);
            default:
                return LiveSessionConnection.BindWithThinkingFallback(definition.Raw, metadata => NativeProviderFactory.CreateProviderRoute(model, metadata, new ProviderRouteOptions(async token =>
                {
                    var auth = await CurrentAsync(token).ConfigureAwait(false);
                    var baseUrl = ProviderHeaderPolicies.ResolveCloudflareBaseUrl(auth.BaseUrl ?? definition.BaseUrl, auth.Environment);
                    return new ProviderRequestAuth(auth.ApiKey, baseUrl, auth.Headers);
                })
                { MaxTokens = maximum, CacheRetention = cacheRetention, ThinkingBudgets = runtime.ThinkingBudgets, Summary = summary, SummaryThinking = thinking, MaximumMessages = PiRequestBudget.RequestMessages }, handler));
        }
    }

    private static ImmutableArray<string> Levels(FrozenCatalogModel definition) => AI.Protocols.ProviderShared.ProviderTranscriptAccess.SupportedThinkingLevels(definition.Raw);

    private static ImmutableDictionary<string, string>? Headers(FrozenCatalogModel definition) =>
        definition.Raw.Value.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Object
            ? headers.EnumerateObject().Where(header => header.Value.ValueKind == JsonValueKind.String)
                .ToImmutableDictionary(header => header.Name, header => header.Value.GetString()!, StringComparer.Ordinal)
            : null;
}
