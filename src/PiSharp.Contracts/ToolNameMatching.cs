// Pi 23b38e60d3506a7fefc2b31db65e680f4d7a8350 (MIT): packages/codemode/src/names.ts
namespace PiSharp.Contracts;

/// <summary>Matches a code mode member to one callable tool within its namespace.</summary>
public static class ToolNameMatching
{
    // Only an unambiguous spelling may be normalized. An exact match always wins.
    public static string? ResolveName(string name, IEnumerable<string> candidates)
    {
        static string Comparable(string value) => new([.. value.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit)]);
        var wanted = Comparable(name);
        string? match = null;
        var count = 0;
        foreach (var candidate in candidates)
        {
            if (candidate == name) return candidate;
            if (Comparable(candidate) == wanted) { count++; match = candidate; }
        }
        return count == 1 ? match : null;
    }
}
