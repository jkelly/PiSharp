// Pi v1.12.0 (MIT): packages/ai/src/providers/preferred.ts.
using System.Globalization;

namespace PiSharp.AI.Providers;

/// <summary>Preferred partner providers and the order provider lists show them in.</summary>
public static class PreferredProviders
{
    /// <summary>Ids of the preferred partner providers, most preferred first.</summary>
    public static IReadOnlyList<string> Ids { get; } = ["radius", "openrouter"];

    public static int Rank(string providerId)
    {
        for (var i = 0; i < Ids.Count; i++)
            if (Ids[i] == providerId) return i;
        return Ids.Count;
    }

    public static bool IsPreferred(string providerId) => Rank(providerId) < Ids.Count;

    public static int Compare(string aId, string aName, string bId, string bName)
    {
        var rankA = Rank(aId);
        var rankB = Rank(bId);
        if (rankA != rankB) return rankA.CompareTo(rankB);
        return string.Compare(aName, bName, CultureInfo.InvariantCulture, CompareOptions.None);
    }

    public static IOrderedEnumerable<T> Sort<T>(IEnumerable<T> providers, Func<T, string> id, Func<T, string> name) =>
        providers.OrderBy(provider => Rank(id(provider))).ThenBy(name, StringComparer.Create(CultureInfo.InvariantCulture, false));
}
