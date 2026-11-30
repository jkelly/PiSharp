// Decision 0020 (docs/desktop-host-api.md, section 5.2): the app's docs for search_app_docs. docs/desktop.md, docs/desktop-host-api.md,
// docs/desktop-tools.md and (decision 0021) docs/desktop-computer-use.md are embedded in the host (linked from the docs folder in the csproj, logical names PiSharp.Desktop.Host.Docs.<file>).
// Each is split at its ## and ### headings (headings inside fenced code don't count; the text before the first one is a section under the
// title); a query ranks the sections by its words (runs of letters, digits and _; one-letter words don't count), case-insensitively: each
// time a word occurs as a whole word in a section's text counts 1, and in its heading 2. Sections that match no word are left out; ties keep
// the docs' order.
using System.Text.RegularExpressions;

namespace PiSharp.Desktop.Host;

/// <summary>One section of an app doc.</summary>
internal sealed record AppDocSection(string Doc, string Heading, string Text);

/// <summary>The embedded app docs.</summary>
internal static partial class AppDocs
{
    /// <summary>The embedded docs, in search order.</summary>
    public static IReadOnlyList<string> Names { get; } = ["desktop.md", "desktop-host-api.md", "desktop-tools.md", "desktop-computer-use.md"];

    private const string ResourcePrefix = "PiSharp.Desktop.Host.Docs.";

    private static readonly Lazy<IReadOnlyList<AppDocSection>> All = new(Load);

    /// <summary>Every section of every doc.</summary>
    public static IReadOnlyList<AppDocSection> Sections => All.Value;

    /// <summary>The best <paramref name="limit"/> sections for <paramref name="query"/>.</summary>
    public static IReadOnlyList<AppDocSection> Search(string query, int limit)
    {
        // One-letter words ("a", "I") match nearly everything, so they don't count.
        var words = Words().Matches(query ?? "").Select(match => match.Value.ToLowerInvariant()).Where(word => word.Length > 1)
            .Distinct(StringComparer.Ordinal).ToList();
        if (words.Count == 0) return [];
        return [.. Sections.Select((section, index) => (Section: section, Index: index, Score: Score(section, words)))
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score).ThenBy(item => item.Index)
            .Take(Math.Max(1, limit))
            .Select(item => item.Section)];
    }

    internal static int Score(AppDocSection section, IReadOnlyList<string> words)
    {
        var text = Counts(section.Text);
        var heading = Counts(section.Heading);
        return words.Sum(word => text.GetValueOrDefault(word) + 2 * heading.GetValueOrDefault(word));
    }

    /// <summary>How often each word (lower case) occurs in <paramref name="text"/>.</summary>
    private static Dictionary<string, int> Counts(string text)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Match match in Words().Matches(text))
        {
            var word = match.Value.ToLowerInvariant();
            counts[word] = counts.GetValueOrDefault(word) + 1;
        }
        return counts;
    }

    /// <summary>A doc's text (null when it isn't embedded).</summary>
    public static string? Read(string name)
    {
        using var stream = typeof(AppDocs).Assembly.GetManifestResourceStream(ResourcePrefix + name);
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static List<AppDocSection> Load()
    {
        var sections = new List<AppDocSection>();
        foreach (var name in Names)
            if (Read(name) is { } text) sections.AddRange(Split(name, text));
        return sections;
    }

    /// <summary>The sections of one doc.</summary>
    internal static IEnumerable<AppDocSection> Split(string doc, string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        string? heading = null;
        var body = new List<string>();
        var fenced = false;
        foreach (var line in lines)
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal)) fenced = !fenced;
            var level = fenced ? 0 : Level(line);
            if (level == 1 && heading is null && body.All(string.IsNullOrWhiteSpace))
            {
                heading = line.TrimStart('#').Trim();
                body.Clear();
                continue;
            }
            if (level is 2 or 3)
            {
                if (Flush(doc, heading, body) is { } done) yield return done;
                heading = line.TrimStart('#').Trim();
                body.Clear();
                continue;
            }
            body.Add(line);
        }
        if (Flush(doc, heading, body) is { } last) yield return last;
    }

    private static AppDocSection? Flush(string doc, string? heading, List<string> body)
    {
        var text = string.Join('\n', body).Trim();
        if (text.Length == 0 && heading is null) return null;
        return new AppDocSection(doc, heading ?? doc, text);
    }

    private static int Level(string line)
    {
        var hashes = 0;
        while (hashes < line.Length && line[hashes] == '#') hashes++;
        return hashes is > 0 and <= 6 && hashes < line.Length && line[hashes] == ' ' ? hashes : 0;
    }

    [GeneratedRegex(@"[\p{L}\p{N}_]+")]
    private static partial Regex Words();
}
