// Pi 145f6b3a1f9239e82e587ad60a17290227ae1b55 (MIT): packages/durable/src/tools/path-utils.ts
// JavaScript's String.prototype.normalize leaves lone surrogates as they are, where .NET's Normalize rejects them; Unicode.Normalize
// normalizes the well-formed runs between them instead.
using System.Text;
using System.Text.RegularExpressions;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Env;

namespace PiSharp.Durable.Tools;

/// <summary>A file a tool works on: the spelling that names it (the path as written, or one varied from it) and its place (upstream
/// <c>ToolPath</c>).</summary>
internal sealed record ToolPath(string Spelling, string AbsolutePath);

/// <summary>Upstream <c>resolveWriteToolPath</c> and <c>resolveReadToolPath</c>.</summary>
internal static partial class PathUtils
{
    private const string NarrowNoBreakSpace = "\u202F";

    [GeneratedRegex("[\u00A0\u2000-\u200A\u202F\u205F\u3000]")]
    private static partial Regex UnicodeSpaces();

    [GeneratedRegex(" (AM|PM)\\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Meridiem();

    /// <summary><paramref name="path"/> placed in the environment exactly as written: what <c>write</c> creates or replaces.</summary>
    public static async Task<string> ResolveWriteToolPathAsync(IExecutionEnv env, string path, DurableContext context) =>
        (await env.AbsolutePathAsync(path, context).ConfigureAwait(false)).GetOrThrow();

    /// <summary>
    /// The existing file <paramref name="path"/> names, for tools that need one (<c>read</c>, <c>edit</c>): the path as written, then its
    /// variants, then the path with its Unicode spaces as plain ones and that path's variants; the first that exists wins. Without a match,
    /// or for a path with no other spelling, the path as written.
    /// </summary>
    public static async Task<ToolPath> ResolveReadToolPathAsync(IExecutionEnv env, string path, DurableContext context)
    {
        var spellings = Spellings(path);
        var written = spellings[0];
        var writtenPath = new ToolPath(written, await ResolveWriteToolPathAsync(env, written, context).ConfigureAwait(false));
        if (spellings.Count == 1) return writtenPath;
        if ((await env.ExistsAsync(writtenPath.AbsolutePath, context).ConfigureAwait(false)).GetOrThrow()) return writtenPath;
        var tried = new HashSet<string>(StringComparer.Ordinal) { writtenPath.AbsolutePath };
        for (var index = 1; index < spellings.Count; index++)
        {
            var spelling = spellings[index];
            var absolutePath = await ResolveWriteToolPathAsync(env, spelling, context).ConfigureAwait(false);
            if (!tried.Add(absolutePath)) continue;
            if ((await env.ExistsAsync(absolutePath, context).ConfigureAwait(false)).GetOrThrow()) return new ToolPath(spelling, absolutePath);
        }
        return writtenPath;
    }

    private static List<string> Spellings(string path)
    {
        var urls = path.StartsWith("file://", StringComparison.Ordinal) ? UrlForms(path) : null;
        var candidates = urls is null ? Forms(path) : [path, .. urls];
        var unique = new List<string>(candidates.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (seen.Add(candidate)) unique.Add(candidate);
        }
        return unique;
    }

    private static List<string>? UrlForms(string href)
    {
        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri) || !string.Equals(uri.Scheme, "file", StringComparison.OrdinalIgnoreCase))
            return null;
        string[][] names;
        try
        {
            var rawPath = uri.GetComponents(UriComponents.Path | UriComponents.KeepDelimiter, UriFormat.UriEscaped);
            names = [.. rawPath.Split('/').Select(segment => Forms(DecodeUriComponent(segment)))];
        }
        catch (Exception)
        {
            return null;
        }
        var changed = new List<string>();
        var authority = uri.IsUnc ? uri.Authority : "";
        var suffix = uri.GetComponents(UriComponents.Query | UriComponents.Fragment | UriComponents.KeepDelimiter, UriFormat.UriEscaped);
        for (var form = 1; form < names[0].Length; form++)
        {
            if (names.All(name => name[form] == name[0])) continue;
            var encodedPath = string.Join("/", names.Select(name =>
                Uri.EscapeDataString(name[form]).Replace("%3A", ":", StringComparison.OrdinalIgnoreCase)));
            changed.Add($"file://{authority}{encodedPath}{suffix}");
        }
        return changed;
    }

    private static string DecodeUriComponent(string segment)
    {
        for (var index = 0; index < segment.Length; index++)
        {
            if (segment[index] != '%') continue;
            if (index + 2 >= segment.Length || !Uri.IsHexDigit(segment[index + 1]) || !Uri.IsHexDigit(segment[index + 2]))
                throw new UriFormatException("Invalid URI escape sequence");
        }
        return Uri.UnescapeDataString(segment);
    }

    private static string[] Forms(string path) => [.. Variants(path), .. Variants(UnicodeSpaces().Replace(path, " "))];

    private static string[] Variants(string path)
    {
        var decomposed = Unicode.Normalize(path, NormalizationForm.FormD);
        return
        [
            path,
            Meridiem().Replace(path, NarrowNoBreakSpace + "$1."),
            decomposed,
            path.Replace('\'', '\u2019'),
            decomposed.Replace('\'', '\u2019'),
        ];
    }
}

/// <summary>Unicode normalization as JavaScript's <c>String.prototype.normalize</c> performs it.</summary>
internal static class Unicode
{
    /// <summary>The text normalized; lone surrogates stay where they are and the well-formed runs between them are normalized.</summary>
    public static string Normalize(string text, NormalizationForm form)
    {
        if (!HasLoneSurrogate(text)) return text.Normalize(form);
        var builder = new StringBuilder(text.Length);
        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            var value = text[index];
            if (char.IsHighSurrogate(value) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1])) { index++; continue; }
            if (!char.IsSurrogate(value)) continue;
            builder.Append(text[start..index].Normalize(form)).Append(value);
            start = index + 1;
        }
        return builder.Append(text[start..].Normalize(form)).ToString();
    }

    private static bool HasLoneSurrogate(string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            var value = text[index];
            if (char.IsHighSurrogate(value) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1])) { index++; continue; }
            if (char.IsSurrogate(value)) return true;
        }
        return false;
    }
}
