// IModelCatalog decorator exposing remote GPU local-GGUF models from paired Desktop Host peers under provider "peer-<slug>".
using PiSharp.WebAgent.Contracts;

namespace PiSharp.Desktop.Host.Network;

/// <summary>Exposes remote peers' local GGUF models under <c>peer-&lt;slug&gt;</c> when <see cref="PeerRecord.UseRemoteGpuModels"/> is enabled.</summary>
internal sealed class PeerModelCatalog(IModelCatalog inner, NetworkManager network) : IModelCatalog
{
    public const string ProviderPrefix = "peer-";

    public static string ProviderIdFor(PeerRecord peer) => ProviderPrefix + peer.Slug;

    public IReadOnlyList<CatalogProvider> Providers
    {
        get
        {
            var baseProviders = inner.Providers;
            var extras = ActiveGpuPeers().Select(ToProvider).ToList();
            if (extras.Count == 0) return baseProviders;
            var list = new List<CatalogProvider>(baseProviders.Count + extras.Count);
            list.AddRange(baseProviders);
            list.AddRange(extras);
            return list;
        }
    }

    public IReadOnlyList<CatalogModel> Models(string providerId)
    {
        if (TryFindPeerByProvider(providerId) is { } match)
            return [.. match.Status.LocalModels.Select(m => ToCatalogModel(providerId, m))];
        return inner.Models(providerId);
    }

    public CatalogProvider? FindProvider(string providerId)
    {
        if (TryFindPeerByProvider(providerId) is { } match)
            return ToProvider(match);
        return inner.FindProvider(providerId);
    }

    public CatalogModel? FindModel(string providerId, string modelId)
    {
        if (TryFindPeerByProvider(providerId) is { } match)
            return match.Status.LocalModels.FirstOrDefault(m => m.Id == modelId) is { } found ? ToCatalogModel(providerId, found) : null;
        return inner.FindModel(providerId, modelId);
    }

    private IEnumerable<(PeerRecord Peer, PeerRuntimeStatus Status)> ActiveGpuPeers()
    {
        foreach (var peer in network.Document.Peers)
        {
            if (peer.Kind != PeerRecord.KindDesktopHost || !peer.UseRemoteGpuModels) continue;
            var status = network.StatusOf(peer.Id);
            if (!status.Online || status.LocalModels.Count == 0) continue;
            yield return (peer, status);
        }
    }

    private (PeerRecord Peer, PeerRuntimeStatus Status)? TryFindPeerByProvider(string providerId)
    {
        if (string.IsNullOrEmpty(providerId) || !providerId.StartsWith(ProviderPrefix, StringComparison.Ordinal)) return null;
        var slug = providerId[ProviderPrefix.Length..];
        var peer = network.Document.Peers.FirstOrDefault(p => string.Equals(p.Slug, slug, StringComparison.OrdinalIgnoreCase));
        if (peer is null || peer.Kind != PeerRecord.KindDesktopHost || !peer.UseRemoteGpuModels) return null;
        var status = network.StatusOf(peer.Id);
        return status.Online && status.LocalModels.Count > 0 ? (peer, status) : null;
    }

    private static CatalogProvider ToProvider((PeerRecord Peer, PeerRuntimeStatus Status) entry)
    {
        var display = $"Remote GPU · {entry.Peer.Name}";
        return new CatalogProvider(ProviderIdFor(entry.Peer), display, LogoKey: "ollama", AuthKinds: [ProviderAuthKind.None], Billing: BillingKind.Free);
    }

    private static CatalogModel ToCatalogModel(string providerId, PeerRemoteModelInfo m) => new(providerId, m.Id, string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name)
    {
        Reasoning = m.Reasoning,
        ThinkingLevels = m.Reasoning ? LocalLlama.LocalLlamaCatalog.ReasoningThinkingLevels : ["off"],
        ContextWindow = Math.Max(512, m.ContextSize),
        MaxTokens = Math.Max(512, m.ContextSize),
        Input = m.Vision ? ["text", "image"] : ["text"],
        Cost = new CatalogCost(0, 0, 0, 0),
    };
}
