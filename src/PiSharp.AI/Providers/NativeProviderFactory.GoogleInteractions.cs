// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): packages/ai/src/api/google-interactions.ts (streamSimple) and
// packages/ai/src/providers/google-ai-ultra.ts.
using System.Text.Json;
using PiSharp.AI.Protocols.GoogleInteractions;
using PiSharp.AI.Protocols.ProviderShared;
using PiSharp.Contracts;

namespace PiSharp.AI.Providers;

public static partial class NativeProviderFactory
{
    /// <summary>google-interactions direct/per-request route for Google AI Ultra.</summary>
    public static NativeHttpModelProvider CreateGoogleInteractionsRoute(ModelDescriptor model, JsonData modelMetadata,
        Func<CancellationToken, ValueTask<ProviderRequestAuth>> resolveAuth, int maxTokens, bool plain,
        HttpMessageHandler? handler = null, JsonData? thinkingBudgets = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(modelMetadata);
        ArgumentNullException.ThrowIfNull(resolveAuth);
        if (model.Api != "google-interactions") throw new ArgumentException("Expected google-interactions model API.", nameof(model));
        var levels = plain ? ["off"] : CatalogThinkingLevels(modelMetadata);
        return Bind(model, handler, client => new NativeThinkingTransport(model, levels, level =>
        {
            var clamped = level is null ? "off" : ProviderTranscriptAccess.ClampThinkingLevel(modelMetadata, level);
            string? resolved = null;
            if (clamped != "off")
            {
                JsonElement mapped = default;
                var hasMap = modelMetadata.Value.TryGetProperty("thinkingLevelMap", out var map) &&
                    map.ValueKind == System.Text.Json.JsonValueKind.Object && map.TryGetProperty(clamped, out mapped) &&
                    mapped.ValueKind == System.Text.Json.JsonValueKind.String;
                resolved = (hasMap ? mapped.GetString()! : clamped).ToUpperInvariant();
            }
            return new AuthInjectedInteractionsTransport(model, modelMetadata, resolveAuth, client, maxTokens, resolved, thinkingBudgets);
        }));
    }

    private sealed class AuthInjectedInteractionsTransport(ModelDescriptor model, JsonData metadata,
        Func<CancellationToken, ValueTask<ProviderRequestAuth>> resolveAuth, HttpClient client, int maxTokens,
        string? resolvedThinkingLevel, JsonData? thinkingBudgets) : IChatTransport
    {
        public async IAsyncEnumerable<StreamEvent> StreamAsync(ChatRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var auth = await resolveAuth(cancellationToken).ConfigureAwait(false);
            var headers = auth.Headers;
            if (headers is null && !string.IsNullOrEmpty(auth.ApiKey))
                headers = System.Collections.Immutable.ImmutableDictionary.CreateRange(StringComparer.Ordinal,
                    [KeyValuePair.Create<string, string?>("Authorization", "Bearer " + auth.ApiKey)]);
            var transport = new GoogleInteractionsHttpTransport(client, model, new(metadata)
            {
                MaxTokens = maxTokens,
                ThinkingLevel = resolvedThinkingLevel,
                ThinkingBudgets = thinkingBudgets,
                AuthHeaders = headers
            });
            await foreach (var frame in transport.StreamAsync(request, cancellationToken).ConfigureAwait(false))
                yield return frame;
        }
    }
}
