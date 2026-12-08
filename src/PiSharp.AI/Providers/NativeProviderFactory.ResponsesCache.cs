using System.Text.Json;
using PiSharp.AI.Protocols.OpenAIResponses;
using PiSharp.Contracts;

namespace PiSharp.AI.Providers;

public static partial class NativeProviderFactory
{
    // Full model metadata is authoritative; standalone explicit profiles remain caller owned.
    private static ResponsesTranscriptProjectionOptions ResponsesProjectionOptionsForModel(
        ResponsesTranscriptProjectionOptions options, JsonData? metadata)
    {
        if (metadata is null) return options;
        try
        {
            var compat = metadata.Value.TryGetProperty("compat", out var value) ? value : default;
            if (compat.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object))
                throw new InvalidOperationException();
            bool Flag(string name, bool fallback = false)
            {
                if (compat.ValueKind != JsonValueKind.Object || !compat.TryGetProperty(name, out var flag) || flag.ValueKind == JsonValueKind.Null) return fallback;
                return flag.ValueKind is JsonValueKind.True or JsonValueKind.False ? flag.GetBoolean() : throw new InvalidOperationException();
            }
            // Pi abe508 openai-responses.ts getCompat: supportsOpenAIGrammarTools defaults to false.
            return options with { SupportsAdditionalTools = Flag("supportsAdditionalTools", options.SupportsAdditionalTools), SupportsToolSearch = Flag("supportsToolSearch", options.SupportsToolSearch),
                SupportsMidConversationSystemMessages = Flag("supportsMidConvoSystemMessages", options.SupportsMidConversationSystemMessages),
                ToolDeclarations = (options.ToolDeclarations ?? new()) with
                { SupportsStrictMode = Flag("supportsStrictMode"), SupportsOpenAIGrammarTools = Flag("supportsOpenAIGrammarTools") } };
        }
        catch (InvalidOperationException) { throw new ArgumentException("Unsupported native Responses strict compatibility metadata."); }
    }

    // Pi d86654abb8862e201933517d6f1fce9f88dd117f openai-responses.ts getCompat.
    // Caller-supplied full model metadata is authoritative when available. Without
    // metadata, retain the existing explicit native compatibility option profile. PromptCacheKeyMode is the
    // additive exception: an explicit caller mode overrides metadata, and null inherits metadata then auto.
    private static ResponsesKeyAuthRequestOptions ResponsesCacheOptionsForModel(
        ResponsesKeyAuthRequestOptions? options, JsonData? metadata)
    {
        var result = options ?? new();
        if (metadata is null) return result;
        try
        {
            var compat = metadata.Value.TryGetProperty("compat", out var value) ? value : default;
            if (compat.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object))
                throw new InvalidOperationException();
            bool Flag(string name, bool fallback)
            {
                if (compat.ValueKind != JsonValueKind.Object || !compat.TryGetProperty(name, out var flag) || flag.ValueKind == JsonValueKind.Null)
                    return fallback;
                if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new InvalidOperationException();
                return flag.GetBoolean();
            }
            string? cacheKeyMode = null;
            if (compat.ValueKind == JsonValueKind.Object && compat.TryGetProperty("promptCacheKeyMode", out var cacheMode) && cacheMode.ValueKind != JsonValueKind.Null)
            {
                cacheKeyMode = cacheMode.ValueKind == JsonValueKind.String ? cacheMode.GetString() : throw new InvalidOperationException();
                if (cacheKeyMode is not ("auto" or "enabled" or "disabled")) throw new InvalidOperationException();
            }
            string? apiKeyHeader = null;
            if (compat.ValueKind == JsonValueKind.Object && compat.TryGetProperty("apiKeyHeader", out var keyHeaderNode) && keyHeaderNode.ValueKind != JsonValueKind.Null)
                apiKeyHeader = keyHeaderNode.ValueKind == JsonValueKind.String ? keyHeaderNode.GetString() : throw new InvalidOperationException();
            return result with
            {
                PromptCacheKeyMode = result.PromptCacheKeyMode ?? cacheKeyMode,
                ModelHeaders = metadata.Value.TryGetProperty("headers", out var headers) ? JsonData.Parse(headers.GetRawText()) : null,
                ModelSamplingParams = metadata.Value.TryGetProperty("samplingParams", out var sampling) ? JsonData.Parse(sampling.GetRawText()) : null,
                ModelSamplingParamsByThinkingLevel = metadata.Value.TryGetProperty("samplingParamsByThinkingLevel", out var byLevel) ? JsonData.Parse(byLevel.GetRawText()) : null,
                SupportsMaxOutputTokens = Flag("supportsMaxOutputTokens", true),
                SessionAffinityFormat = compat.ValueKind == JsonValueKind.Object && compat.TryGetProperty("sessionAffinityFormat", out var affinity) && affinity.ValueKind != JsonValueKind.Null
                    ? affinity.GetString() ?? "openai" : "openai",
                SupportsLongCacheRetention = Flag("supportsLongCacheRetention", true),
                SupportsExplicitPromptCacheMode = Flag("supportsExplicitPromptCacheMode", false),
                // Pi 1.5.0 getCompat: supportsMidConvoEffort defaults to false.
                SupportsMidConversationEffort = Flag("supportsMidConvoEffort", false),
                ModelBaseUrl = metadata.Value.TryGetProperty("baseUrl", out var baseUrl) && baseUrl.ValueKind == JsonValueKind.String ? baseUrl.GetString() : null,
                ApiKeyHeaderName = result.ApiKeyHeaderName ?? apiKeyHeader
            };
        }
        catch (InvalidOperationException)
        {
            throw new ArgumentException("Unsupported native Responses cache compatibility metadata.");
        }
    }
}
