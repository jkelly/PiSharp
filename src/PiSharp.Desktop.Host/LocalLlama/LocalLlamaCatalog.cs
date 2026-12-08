// IModelCatalog decorator exposing configured local GGUF models under the "local-llama" provider.
using PiSharp.WebAgent.Contracts;

namespace PiSharp.Desktop.Host.LocalLlama;

/// <summary>Decorates an <see cref="IModelCatalog"/> with the host's configured local GGUF models under <c>local-llama</c>.</summary>
internal sealed class LocalLlamaCatalog(IModelCatalog inner, LocalLlamaManager manager) : IModelCatalog
{
    private static readonly CatalogProvider LocalProvider = new(
        LocalLlamaManager.ProviderId,
        LocalLlamaManager.ProviderDisplayName,
        LogoKey: "ollama",
        AuthKinds: [ProviderAuthKind.None],
        Billing: BillingKind.Free);

    public IReadOnlyList<CatalogProvider> Providers
    {
        get
        {
            var baseProviders = inner.Providers;
            if (manager.Document.Models.Count == 0) return baseProviders;
            var list = new List<CatalogProvider>(baseProviders.Count + 1);
            foreach (var provider in baseProviders)
                if (provider.Id != LocalLlamaManager.ProviderId) list.Add(provider);
            list.Add(LocalProvider);
            return list;
        }
    }

    public IReadOnlyList<CatalogModel> Models(string providerId)
    {
        if (providerId == LocalLlamaManager.ProviderId)
            return [.. manager.Document.Models.Select(ToCatalogModel)];
        return inner.Models(providerId);
    }

    public CatalogProvider? FindProvider(string providerId)
    {
        if (providerId == LocalLlamaManager.ProviderId)
            return manager.Document.Models.Count > 0 ? LocalProvider : null;
        return inner.FindProvider(providerId);
    }

    public CatalogModel? FindModel(string providerId, string modelId)
    {
        if (providerId == LocalLlamaManager.ProviderId)
            return manager.FindConfig(modelId) is { } cfg ? ToCatalogModel(cfg) : null;
        return inner.FindModel(providerId, modelId);
    }

    public static IReadOnlyList<string> ReasoningThinkingLevels { get; } = ["off", "minimal", "low", "medium", "high", "xhigh"];

    private static CatalogModel ToCatalogModel(LocalLlamaModelConfig config) => new(
        LocalLlamaManager.ProviderId,
        config.Id,
        string.IsNullOrWhiteSpace(config.Name) ? config.Id : config.Name)
    {
        Reasoning = config.Reasoning,
        ThinkingLevels = config.Reasoning ? ReasoningThinkingLevels : ["off"],
        ContextWindow = Math.Max(512, config.ContextSize),
        MaxTokens = Math.Max(512, config.ContextSize),
        Input = !string.IsNullOrWhiteSpace(config.MmprojPath) ? ["text", "image"] : ["text"],
        Cost = new CatalogCost(0, 0, 0, 0),
    };
}
