using System.Text.RegularExpressions;

namespace PiSharp.Tools.Files;

/// <summary>Explicit cwd/home path profile. Read-only host probes choose source-ordered read filename variants.</summary>
public sealed class PathResolver
{
    private readonly IFileOperations _operations;
    private readonly int _maximumCharacters;
    public string WorkingDirectory { get; }
    public string HomeDirectory { get; }

    public PathResolver(string workingDirectory, string homeDirectory, IFileOperations operations, int maximumCharacters = 4096)
    {
        ArgumentNullException.ThrowIfNull(operations);
        if (maximumCharacters <= 0) throw new ArgumentOutOfRangeException(nameof(maximumCharacters));
        _operations = operations; _maximumCharacters = maximumCharacters;
        WorkingDirectory = Absolute(workingDirectory);
        HomeDirectory = Absolute(homeDirectory);
    }

    public string Resolve(string path)
    {
        // Source resolveToCwd: path.resolve(cwd, "") is the working directory.
        // Pi 1.12.0 paths.ts: keeps `@` and Unicode spaces verbatim as written.
        if (path is { Length: 0 }) return WorkingDirectory;
        CheckText(path);
        var normalized = path;
        if (OperatingSystem.IsWindows() && normalized.StartsWith('/') && !normalized.StartsWith("//", StringComparison.Ordinal) && !normalized.Contains('\\'))
        {
            var drive = Regex.Match(normalized, "^/(?:mnt/|cygdrive/)?([a-z])(?:/(.*))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (drive.Success) normalized = char.ToUpperInvariant(drive.Groups[1].Value[0]) + ":\\" + drive.Groups[2].Value.Replace('/', '\\');
        }
        if (normalized == "~") normalized = HomeDirectory;
        else if (normalized.StartsWith("~/", StringComparison.Ordinal) || (OperatingSystem.IsWindows() && normalized.StartsWith("~\\", StringComparison.Ordinal)))
            normalized = Path.Join(HomeDirectory, normalized[2..]);
        else if (normalized.StartsWith("file://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri) || !uri.IsFile || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw new ArgumentException("Unsupported file URL.", nameof(path));
            normalized = uri.LocalPath;
        }
        if (OperatingSystem.IsWindows() && Regex.IsMatch(normalized, "^[a-z]:($|[^\\\\/])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new ArgumentException("Drive-relative paths require ambient drive state and are unsupported.", nameof(path));
        return Absolute(Path.GetFullPath(normalized, WorkingDirectory));
    }

    /// <summary>The absolute path the source would pass to Node for a path containing NUL bytes (path.resolve keeps them), for the
    /// error text Node then throws.</summary>
    public string ResolveWithNul(string path)
    {
        const char placeholder = '\uE000';
        if (path.Contains(placeholder)) throw new ArgumentException("Unsupported path.", nameof(path));
        return Resolve(path.Replace('\0', placeholder)).Replace(placeholder, '\0');
    }

    private static readonly Regex UnicodeSpacesRegex = new("[\u00A0\u2000-\u200A\u202F\u205F\u3000]", RegexOptions.Compiled);

    private static string[] Variants(string filePath)
    {
        var decomposed = filePath.Normalize(System.Text.NormalizationForm.FormD);
        return
        [
            filePath,
            Regex.Replace(filePath, " (AM|PM)\\.", "\u202f$1.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            decomposed,
            filePath.Replace('\'', '\u2019'),
            decomposed.Replace('\'', '\u2019')
        ];
    }

    private static IEnumerable<string> Forms(string path) =>
        [.. Variants(path), .. Variants(UnicodeSpacesRegex.Replace(path, " "))];

    private static IEnumerable<string> Spellings(string path)
    {
        if (!path.StartsWith("file://", StringComparison.Ordinal)) return Forms(path);
        if (!Uri.TryCreate(path, UriKind.Absolute, out var uri)) return [path];
        var builder = new UriBuilder(uri);
        var segments = uri.AbsolutePath.Split('/');
        var matrix = segments.Select(seg => Forms(Uri.UnescapeDataString(seg)).ToArray()).ToArray();
        var result = new List<string> { path };
        var seen = new HashSet<string>(StringComparer.Ordinal) { path };
        for (var f = 1; f < matrix[0].Length; f++)
        {
            if (matrix.All(col => col[f] == col[0])) continue;
            builder.Path = string.Join('/', matrix.Select(col => Uri.EscapeDataString(col[f]).Replace("%3A", ":", StringComparison.OrdinalIgnoreCase)));
            var next = builder.Uri.AbsoluteUri;
            if (seen.Add(next)) result.Add(next);
        }
        return result;
    }

    /// <summary>Source readCandidates: spellings in order (written, macOS screenshot/NFD/curly variants, then Unicode spaces -> plain space).</summary>
    public IReadOnlyList<(string Spelling, string AbsolutePath)> ReadCandidates(string path)
    {
        var list = new List<(string Spelling, string AbsolutePath)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var spelling in Spellings(path))
        {
            var absolute = Resolve(spelling);
            if (seen.Add(absolute)) list.Add((spelling, absolute));
        }
        return list;
    }

    public async ValueTask<(string Spelling, string AbsolutePath)> ResolveReadCandidateAsync(string path, CancellationToken cancellationToken)
    {
        var candidates = ReadCandidates(path);
        foreach (var (spelling, variant) in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckText(variant);
            if (await _operations.ExistsAsync(variant, cancellationToken).ConfigureAwait(false)) return (spelling, variant);
        }
        return candidates[0];
    }

    public async ValueTask<string> ResolveReadAsync(string path, CancellationToken cancellationToken) =>
        (await ResolveReadCandidateAsync(path, cancellationToken).ConfigureAwait(false)).AbsolutePath;

    public string Absolute(string path)
    {
        CheckText(path);
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("An absolute path is required.", nameof(path));
        var full = Path.GetFullPath(path); CheckText(full); return full;
    }

    private void CheckText(string path)
    {
        if (path is null || path.Length == 0 || path.Length > _maximumCharacters || path.Contains('\0'))
            throw new ArgumentException("Unsupported or oversized path.", nameof(path));
        for (var index = 0; index < path.Length; index++)
        {
            if (char.IsHighSurrogate(path[index]))
            {
                if (index + 1 >= path.Length || !char.IsLowSurrogate(path[++index])) throw new ArgumentException("Invalid path UTF-16.", nameof(path));
            }
            else if (char.IsLowSurrogate(path[index])) throw new ArgumentException("Invalid path UTF-16.", nameof(path));
        }
    }
}
