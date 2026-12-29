// Pi f9a26365568127461c47a07a37dcb42c140a3ac5 (MIT): packages/coding-agent/src/core/provider-composer.ts (applyModelsJson,
// modelFromJson, findModelDefaults, applyModelOverride, mergeCompat, mergeInputLimits, mergeSamplingParamsByThinkingLevel,
// rawModelHeaders, resolveCompatibilityRequestConfig, configuredRequestAuthStatus, withConfiguredAuth).
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.AI.Catalogs;

namespace PiSharp.Cli.Models;

/// <summary>Source AuthStatus.</summary>
internal sealed record ProviderAuthStatus(bool Configured, string? Source = null, string? Label = null);

/// <summary>The models.json layer over a provider's catalog. Errors use the upstream texts; the registry prefixes the provider.</summary>
internal static class ModelProviderComposer
{
    private static readonly string[] NestedCompat = ["openRouterRouting", "vercelGatewayRouting", "chatTemplateKwargs", "chatTemplateArgs"];
    private static readonly string[] Levels = ["off", "minimal", "low", "medium", "high", "xhigh", "max"];

    private static bool Has(JsonObject? value, string name) => value is not null && value.TryGetPropertyValue(name, out var node) && node is not null;
    private static JsonNode? Get(JsonObject? value, string name) => value is not null && value.TryGetPropertyValue(name, out var node) ? node : null;
    private static void SetOrRemove(JsonObject target, string name, JsonNode? value)
    { if (value is null) target.Remove(name); else target[name] = value; }

    /// <summary>Source mergeCompat: a shallow spread with the routing and chat-template objects merged one level deeper.</summary>
    internal static JsonObject? MergeCompat(JsonObject? baseCompat, JsonObject? overrideCompat)
    {
        if (overrideCompat is null) return baseCompat is null ? null : JsonTree.CloneObject(baseCompat);
        var merged = JsonTree.Spread(baseCompat, overrideCompat);
        foreach (var key in NestedCompat)
        {
            var first = Get(baseCompat, key) as JsonObject; var second = Get(overrideCompat, key) as JsonObject;
            if (first is not null || second is not null) merged[key] = JsonTree.Spread(first, second);
        }
        return merged;
    }

    private static JsonObject? MergeInputLimits(JsonObject? baseLimits, JsonObject? overrideLimits)
    {
        if (overrideLimits is null) return baseLimits is null ? null : JsonTree.CloneObject(baseLimits);
        var merged = JsonTree.Spread(baseLimits, overrideLimits);
        var baseImages = Get(baseLimits, "images") as JsonObject;
        if (Get(overrideLimits, "images") is JsonObject images)
        {
            var mergedImages = JsonTree.Spread(baseImages, images);
            var baseResize = Get(baseImages, "resize") as JsonObject;
            SetOrRemove(mergedImages, "resize", Get(images, "resize") is JsonObject resize ? JsonTree.Spread(baseResize, resize) : baseResize?.DeepClone());
            merged["images"] = mergedImages;
        }
        else SetOrRemove(merged, "images", baseImages?.DeepClone());
        return merged;
    }

    private static JsonObject? MergeSamplingByLevel(JsonObject? baseMap, JsonObject? overrideMap)
    {
        if (overrideMap is null) return baseMap is null ? null : JsonTree.CloneObject(baseMap);
        var merged = JsonTree.Spread(baseMap, null);
        foreach (var level in Levels)
            if (Get(overrideMap, level) is JsonObject parameters) merged[level] = JsonTree.Spread(Get(baseMap, level) as JsonObject, parameters);
        return merged;
    }

    /// <summary>Source applyModelOverride (chat models) plus shared override logic for image/classifier overrides.</summary>
    internal static RegistryModel ApplyModelOverride(RegistryModel model, JsonObject @override) =>
        model.Type switch
        {
            CatalogModelType.Image => ApplyImageModelOverride(model, @override),
            CatalogModelType.Classifier => ApplyClassifierModelOverride(model, @override),
            _ => ApplyChatModelOverride(model, @override)
        };

    private static RegistryModel ApplyImageModelOverride(RegistryModel model, JsonObject @override) => model.With(json =>
    {
        ApplySharedOverride(json, @override);
        if (Has(@override, "output")) json["output"] = @override["output"]!.DeepClone();
    });

    private static RegistryModel ApplyClassifierModelOverride(RegistryModel model, JsonObject @override) => model.With(json =>
    {
        ApplySharedOverride(json, @override);
        if (Has(@override, "contextWindow")) json["contextWindow"] = @override["contextWindow"]!.DeepClone();
        if (Get(@override, "compat") is JsonObject compat)
            json["compat"] = JsonTree.Spread(Get(json, "compat") as JsonObject, compat);
    });

    private static void ApplySharedOverride(JsonObject json, JsonObject @override)
    {
        if (Has(@override, "name")) json["name"] = @override["name"]!.DeepClone();
        if (Has(@override, "input")) json["input"] = @override["input"]!.DeepClone();
        SetOrRemove(json, "inputLimits", MergeInputLimits(Get(json, "inputLimits") as JsonObject, Get(@override, "inputLimits") as JsonObject));
        if (Get(@override, "cost") is JsonObject cost)
        {
            var current = Get(json, "cost") as JsonObject;
            var next = new JsonObject();
            foreach (var field in new[] { "input", "output", "cacheRead", "cacheWrite", "imageOutput", "tiers" })
                if ((Get(cost, field) ?? Get(current, field)) is { } value) next[field] = value.DeepClone();
            json["cost"] = next;
        }
    }

    private static RegistryModel ApplyChatModelOverride(RegistryModel model, JsonObject @override)
    {
        var overrideCompat = Get(@override, "compat") as JsonObject;
        var overrideSetsSupportsMax = Has(overrideCompat, "supportsMaxOutputTokens");
        var clearDefaultedMaxTokens = model.DefaultedMaxTokens && Has(@override, "maxTokens") && !overrideSetsSupportsMax;
        var nextDefaultedMaxTokens = clearDefaultedMaxTokens || overrideSetsSupportsMax ? false : model.DefaultedMaxTokens;
        return model.With(json =>
        {
            void Replace(string name) { if (Has(@override, name)) json[name] = @override[name]!.DeepClone(); }
            JsonObject? Merge(string name) => Get(@override, name) is JsonObject value ? JsonTree.Spread(Get(json, name) as JsonObject, value) : null;
            ApplySharedOverride(json, @override);
            Replace("reasoning");
            if (Merge("thinkingLevelMap") is { } map) json["thinkingLevelMap"] = map;
            if (Merge("promptCache") is { } cache) json["promptCache"] = cache;
            Replace("contextWindow"); Replace("maxTokens");
            if (Merge("samplingParams") is { } sampling) json["samplingParams"] = sampling;
            SetOrRemove(json, "samplingParamsByThinkingLevel",
                MergeSamplingByLevel(Get(json, "samplingParamsByThinkingLevel") as JsonObject, Get(@override, "samplingParamsByThinkingLevel") as JsonObject));
            var mergedCompat = MergeCompat(Get(json, "compat") as JsonObject, overrideCompat);
            if (clearDefaultedMaxTokens && mergedCompat is not null)
            {
                mergedCompat.Remove("supportsMaxOutputTokens");
                if (mergedCompat.Count == 0) mergedCompat = null;
            }
            SetOrRemove(json, "compat", mergedCompat);
        }, nextDefaultedMaxTokens);
    }

    /// <summary>Source findModelDefaults: the same type and id, else same type and api, else (for chat) openai-completions, else first of type.</summary>
    internal static RegistryModel? FindDefaults(IReadOnlyList<RegistryModel> models, string id, string? api, CatalogModelType type = CatalogModelType.Chat)
    {
        var candidates = models.Where(model => model.Type == type).ToList();
        return candidates.FirstOrDefault(model => model.Id == id) ?? (api is null ? null : candidates.FirstOrDefault(model => model.Api == api)) ??
            (type == CatalogModelType.Chat ? candidates.FirstOrDefault(model => model.Api == "openai-completions") : null) ?? candidates.FirstOrDefault();
    }

    private static readonly HashSet<string> BuiltinChatApis = new(StringComparer.Ordinal)
    {
        "openai-completions", "openai-responses", "azure-openai-responses", "openai-codex-responses",
        "anthropic-messages", "bedrock-converse-stream", "google-generative-ai", "google-vertex",
        "google-interactions", "mistral-conversations", "pi-messages"
    };
    private static readonly HashSet<string> BuiltinImageApis = new(StringComparer.Ordinal)
    { "openrouter-chat-images", "openrouter-images", "pi-image" };
    private static readonly HashSet<string> BuiltinClassifierApis = new(StringComparer.Ordinal)
    { "openai-decisions", "typesafe-system-one", "cloudflare-workers-ai-system-one", "pi-decision", "llama-cpp-classify" };

    private static void CheckApiType(string providerId, string modelId, string typeName, string api, JsonObject? extension = null)
    {
        bool ImplementsFor(string candidate) => candidate switch
        {
            "chat" => BuiltinChatApis.Contains(api) || (extension is not null && extension["hasStreamSimple"]?.GetValue<bool>() == true && JsonTree.String(extension, "api") == api),
            "image" => BuiltinImageApis.Contains(api) || (extension?["images"] is JsonObject img && img.ContainsKey(api)),
            _ => BuiltinClassifierApis.Contains(api) || (extension?["classifiers"] is JsonObject cls && cls.ContainsKey(api))
        };
        if (ImplementsFor(typeName)) return;
        foreach (var other in new[] { "chat", "image", "classifier" })
        {
            if (other == typeName || !ImplementsFor(other)) continue;
            var article = other == "image" ? "an image" : $"a {other}";
            var fix = other == "chat" ? "Remove \"type\" or set it to \"chat\"" : $"Set \"type\": \"{other}\"";
            throw new InvalidOperationException($"Provider {providerId}, model {modelId}: \"{api}\" is {article} API. {fix}.");
        }
    }

    private static JsonObject? SystemOneCompat(JsonObject? compat)
    {
        if (compat is null) return null;
        var imageInput = Get(compat, "imageInput");
        var sendOptIn = Get(compat, "sendImageOptInHeader");
        if (imageInput is null && sendOptIn is null) return null;
        var result = new JsonObject();
        if (imageInput is not null) result["imageInput"] = imageInput.DeepClone();
        if (sendOptIn is not null) result["sendImageOptInHeader"] = sendOptIn.DeepClone();
        return result;
    }

    /// <summary>Source modelFromJson (chat, image or classifier).</summary>
    internal static RegistryModel ModelFromJson(string providerId, JsonObject definition, JsonObject config, RegistryModel? defaults) =>
        ModelFromJson(providerId, definition, config, defaults is null ? [] : [defaults], null);

    internal static RegistryModel ModelFromJson(string providerId, JsonObject definition, JsonObject config,
        IReadOnlyList<RegistryModel> models, JsonObject? extension = null, bool isExtension = false)
    {
        var typeName = JsonTree.String(definition, "type") ?? "chat";
        var id = JsonTree.String(definition, "id")!;
        if (typeName is "image" or "classifier")
        {
            var typeEnum = typeName == "image" ? CatalogModelType.Image : CatalogModelType.Classifier;
            var replaced = models.FirstOrDefault(m => m.Type == typeEnum && m.Id == id);
            var nonChatApi = JsonTree.String(definition, "api") ?? replaced?.Api;
            if (nonChatApi is null)
                throw new InvalidOperationException($"Provider {providerId}, model {id}: no \"api\" specified. Set it on the {typeName} model.");
            CheckApiType(providerId, id, typeName, nonChatApi, extension);
            var nonChatBaseUrl = JsonTree.String(definition, "baseUrl") ?? JsonTree.String(config, "baseUrl") ?? replaced?.BaseUrl;
            if (string.IsNullOrEmpty(nonChatBaseUrl))
                throw new InvalidOperationException($"Provider {providerId}, model {id}: no \"baseUrl\" specified. Set it on the model or the provider.");
            var nonChatModel = new JsonObject
            {
                ["type"] = typeName,
                ["id"] = id,
                ["name"] = JsonTree.String(definition, "name") ?? id,
                ["api"] = nonChatApi,
                ["provider"] = providerId,
                ["baseUrl"] = nonChatBaseUrl,
                ["input"] = Get(definition, "input")?.DeepClone() ?? new JsonArray("text"),
                ["cost"] = Get(definition, "cost")?.DeepClone() ?? new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0 }
            };
            if (Get(definition, "inputLimits") is { } limits) nonChatModel["inputLimits"] = limits.DeepClone();
            if (typeName == "image")
                nonChatModel["output"] = Get(definition, "output")?.DeepClone() ?? new JsonArray("image");
            else
            {
                if (JsonTree.Number(definition, "contextWindow") is not { } cw || cw <= 0)
                    throw new InvalidOperationException($"Provider {providerId}, model {id}: invalid contextWindow");
                nonChatModel["contextWindow"] = definition["contextWindow"]!.DeepClone();
                var sysCompat = JsonTree.Spread(SystemOneCompat(Get(config, "compat") as JsonObject), Get(definition, "compat") as JsonObject);
                if (sysCompat.Count > 0) nonChatModel["compat"] = sysCompat;
            }
            return RegistryModel.FromJson(nonChatModel);
        }
        var chatDefaults = FindDefaults(models, id, JsonTree.String(definition, "api") ?? JsonTree.String(config, "api"), CatalogModelType.Chat);
        var api = JsonTree.String(definition, "api") ?? (isExtension ? JsonTree.String(config, "api") : JsonTree.String(config, "api")) ??
            (chatDefaults?.Api is { Length: > 0 } inherited ? inherited : null);
        if (api is null) throw new InvalidOperationException($"Provider {providerId}, model {id}: no \"api\" specified. Set at provider or model level.");
        CheckApiType(providerId, id, "chat", api, extension);
        var baseUrl = JsonTree.String(definition, "baseUrl") ?? JsonTree.String(config, "baseUrl") ?? chatDefaults?.BaseUrl;
        if (string.IsNullOrEmpty(baseUrl)) throw new InvalidOperationException($"Provider {providerId}: \"baseUrl\" is required when defining custom models.");
        if (JsonTree.Number(definition, "contextWindow") is <= 0) throw new InvalidOperationException($"Provider {providerId}, model {id}: invalid contextWindow");
        if (JsonTree.Number(definition, "maxTokens") is <= 0) throw new InvalidOperationException($"Provider {providerId}, model {id}: invalid maxTokens");
        var model = new JsonObject { ["id"] = id, ["name"] = JsonTree.String(definition, "name") ?? id, ["api"] = api, ["provider"] = providerId, ["baseUrl"] = baseUrl,
            ["reasoning"] = JsonTree.Boolean(definition, "reasoning") ?? false };
        void Copy(string name) { if (Get(definition, name) is { } value) model[name] = value.DeepClone(); }
        Copy("thinkingLevelMap");
        Copy("rank"); Copy("label");
        model["input"] = Get(definition, "input")?.DeepClone() ?? new JsonArray("text");
        Copy("inputLimits");
        model["cost"] = Get(definition, "cost")?.DeepClone() ?? new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0 };
        Copy("promptCache");
        var hasExplicitMaxTokens = Has(definition, "maxTokens");
        model["contextWindow"] = Get(definition, "contextWindow")?.DeepClone() ?? 128000;
        model["maxTokens"] = Get(definition, "maxTokens")?.DeepClone() ?? 16384;
        Copy("samplingParams"); Copy("samplingParamsByThinkingLevel");
        var compat = MergeCompat(Get(config, "compat") as JsonObject, Get(definition, "compat") as JsonObject);
        var defaultedMaxTokens = !hasExplicitMaxTokens && api is "openai-completions" or "openai-responses" or "azure-openai-responses" && !Has(compat, "supportsMaxOutputTokens");
        if (defaultedMaxTokens)
        {
            compat ??= new JsonObject();
            compat["supportsMaxOutputTokens"] = false;
        }
        if (compat is not null) model["compat"] = compat;
        return RegistryModel.FromJson(model, defaultedMaxTokens);
    }

    /// <summary>Source applyModelsJson: the provider's base models with baseUrl/compat overrides, then custom models upserted by type+id.</summary>
    internal static List<RegistryModel> ApplyModelsJson(string providerId, IReadOnlyList<RegistryModel> baseModels, JsonObject? config, JsonObject? extension = null)
    {
        if (config is null) return [.. baseModels];
        var oauth = JsonTree.String(config, "oauth");
        var baseUrl = JsonTree.String(config, "baseUrl");
        if (oauth is not null && baseUrl is null) throw new InvalidOperationException($"Provider {providerId}: \"baseUrl\" is required when \"oauth\" is set.");
        var definitions = Get(config, "models") as JsonArray;
        var hasOverrides = new[] { "modelOverrides", "imageModelOverrides", "classifierModelOverrides" }
            .Any(key => Get(config, key) is JsonObject map && map.Count > 0);
        if ((definitions is null || definitions.Count == 0) && baseUrl is null && !Has(config, "headers") && !Has(config, "compat") &&
            !hasOverrides && !Has(config, "apiKey") && oauth is null && !config.ContainsKey("authHeader"))
            throw new InvalidOperationException($"Provider {providerId}: must specify \"baseUrl\", \"headers\", \"compat\", \"modelOverrides\", \"imageModelOverrides\", \"classifierModelOverrides\", or \"models\".");
        var compat = Get(config, "compat") as JsonObject;
        var classifierCompat = SystemOneCompat(compat);
        var models = baseModels.Select(model =>
        {
            var url = oauth == "radius" ? model.BaseUrl : baseUrl ?? model.BaseUrl;
            var chatCompat = model.Type == CatalogModelType.Chat && compat is not null;
            var useClassifierCompat = model.Type == CatalogModelType.Classifier && classifierCompat is not null;
            if (url == model.BaseUrl && !chatCompat && !useClassifierCompat) return model;
            return model.With(json =>
            {
                json["baseUrl"] = url;
                if (chatCompat) SetOrRemove(json, "compat", MergeCompat(Get(json, "compat") as JsonObject, compat));
                else if (useClassifierCompat) json["compat"] = JsonTree.Spread(Get(json, "compat") as JsonObject, classifierCompat!);
            });
        }).ToList();
        foreach (var node in definitions ?? [])
        {
            var definition = (JsonObject)node!;
            var id = JsonTree.String(definition, "id")!;
            var typeEnum = JsonTree.String(definition, "type") switch { "image" => CatalogModelType.Image, "classifier" => CatalogModelType.Classifier, _ => CatalogModelType.Chat };
            var existing = models.FindIndex(model => model.Type == typeEnum && model.Id == id);
            var model = ModelFromJson(providerId, definition, config, models, extension);
            if (existing >= 0) models[existing] = model; else models.Add(model);
        }
        return models;
    }

    /// <summary>Source applyExtension (provider-composer.ts): an extension's registerProvider config replaces the provider's models with its
    /// own definitions (defaults from a same-type+id model), or, without models, sets their baseUrl.</summary>
    internal static List<RegistryModel> ApplyExtension(string providerId, IReadOnlyList<RegistryModel> models, JsonObject? config)
    {
        if (config is null) return [.. models];
        if (Get(config, "models") is not JsonArray definitions)
            return JsonTree.String(config, "baseUrl") is { } baseUrl ? [.. models.Select(model => model.With(json => json["baseUrl"] = baseUrl))] : [.. models];
        return [.. definitions.OfType<JsonObject>().Select(definition => ModelFromJson(providerId, definition, config, models, config, isExtension: true))];
    }

    /// <summary>Source composeModelProvider getAllModels for the models.json layer: applyModelsJson, then per-type overrides.</summary>
    internal static List<RegistryModel> Compose(string providerId, IReadOnlyList<RegistryModel> baseModels, JsonObject? config, JsonObject? extension = null)
    {
        var models = ApplyModelsJson(providerId, baseModels, config, extension);
        return [.. models.Select(model =>
        {
            var mapKey = model.Type switch { CatalogModelType.Image => "imageModelOverrides", CatalogModelType.Classifier => "classifierModelOverrides", _ => "modelOverrides" };
            return Get(config, mapKey) is JsonObject overrides && Get(overrides, model.Id) is JsonObject @override
                ? ApplyModelOverride(model, @override) : model;
        })];
    }

    internal static IReadOnlyDictionary<string, string>? StringMap(JsonObject? value)
    {
        if (value is null) return null;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, node) in value) if (node is JsonValue text && text.TryGetValue<string>(out var s)) result[key] = s;
        return result;
    }

    /// <summary>Source configuredHeaders (models.json only).</summary>
    internal static IReadOnlyDictionary<string, string>? ConfiguredHeaders(JsonObject? config) => StringMap(Get(config, "headers") as JsonObject);

    /// <summary>Source rawModelHeaders: custom model headers (matching type and id), then override headers last.</summary>
    internal static IReadOnlyDictionary<string, string>? RawModelHeaders(RegistryModel model, JsonObject? config)
    {
        if (config is null) return null;
        var typeName = model.Type switch { CatalogModelType.Image => "image", CatalogModelType.Classifier => "classifier", _ => "chat" };
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Get(config, "models") is JsonArray definitions &&
            definitions.OfType<JsonObject>().LastOrDefault(entry => (JsonTree.String(entry, "type") ?? "chat") == typeName && JsonTree.String(entry, "id") == model.Id) is { } definition &&
            StringMap(Get(definition, "headers") as JsonObject) is { } definitionHeaders)
            foreach (var (key, value) in definitionHeaders) headers[key] = value;
        var mapKey = model.Type switch { CatalogModelType.Image => "imageModelOverrides", CatalogModelType.Classifier => "classifierModelOverrides", _ => "modelOverrides" };
        if (Get(config, mapKey) is JsonObject overrides && Get(overrides, model.Id) is JsonObject @override &&
            StringMap(Get(@override, "headers") as JsonObject) is { } overrideHeaders)
            foreach (var (key, value) in overrideHeaders) headers[key] = value;
        return headers.Count > 0 ? headers : null;
    }

    /// <summary>Source configuredRequestAuthStatus: how models.json <c>apiKey</c> configures auth, without resolving it.</summary>
    internal static ProviderAuthStatus? ConfiguredRequestAuthStatus(JsonObject? config, ConfigValueResolver resolver)
    {
        if (ApiKey(config) is not { } value) return null;
        if (ConfigValueResolver.IsCommand(value)) return new(true, "models_json_command");
        var names = ConfigValueResolver.GetEnvVarNames(value);
        if (names.Count > 0) return resolver.IsConfigured(value) ? new(true, "environment", string.Join(", ", names)) : new(false);
        return new(true, "models_json_key");
    }

    /// <summary>Source withConfiguredAuth: configured headers over the auth headers, and <c>Authorization: Bearer</c> for authHeader.</summary>
    internal static Dictionary<string, string>? WithConfiguredAuth(string? apiKey, IReadOnlyDictionary<string, string>? authHeaders,
        IReadOnlyDictionary<string, string>? configured, bool authHeader)
    {
        Dictionary<string, string>? merged = authHeaders is null && configured is null ? null : new(StringComparer.Ordinal);
        foreach (var source in new[] { authHeaders, configured })
            if (source is not null) foreach (var (key, value) in source) merged![key] = value;
        if (authHeader)
        {
            if (string.IsNullOrEmpty(apiKey)) throw new InvalidOperationException("authHeader requires a resolved API key");
            merged ??= new(StringComparer.Ordinal);
            merged["Authorization"] = "Bearer " + apiKey;
        }
        return merged;
    }

    /// <summary>model-runtime mergeHeaders: an override replaces every case-insensitively equal name.</summary>
    internal static Dictionary<string, string>? MergeHeaders(IReadOnlyDictionary<string, string>? first, IReadOnlyDictionary<string, string>? second)
    {
        if (first is null && second is null) return null;
        var merged = new Dictionary<string, string>(first ?? ImmutableDictionary<string, string>.Empty, StringComparer.Ordinal);
        foreach (var (name, value) in second ?? ImmutableDictionary<string, string>.Empty)
        {
            foreach (var existing in merged.Keys.Where(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList()) merged.Remove(existing);
            merged[name] = value;
        }
        return merged;
    }

    internal static bool AuthHeader(JsonObject? config) => config is not null && (JsonTree.Boolean(config, "authHeader") ?? false);
    internal static string? ApiKey(JsonObject? config) => config is null ? null : JsonTree.String(config, "apiKey");
}
