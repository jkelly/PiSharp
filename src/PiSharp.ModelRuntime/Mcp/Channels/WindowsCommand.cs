// Decision 0020: moved out of src/PiSharp.Cli/Mcp/McpSessionHost.cs (unchanged but public) so PiSharp Desktop's host starts MCP
// servers as the CLI does. cross-spawn 7 (MIT): Windows command resolution and cmd.exe escaping.
using System.Collections.Immutable;
using System.Text.RegularExpressions;
using PiSharp.Tools.Processes.Mcp;

namespace PiSharp.Cli.Mcp;

/// <summary>cross-spawn on Windows: resolve the command like node-which (the cwd, then PATH, with PATHEXT), run `.exe`/`.com`
/// files directly and everything else (batch files and npm `.cmd` shims) through `cmd.exe /d /s /c "…"` with cmd escaping.</summary>
public static partial class WindowsCommand
{
    [GeneratedRegex(@"([()\][%!^""`<>&|;, *?])")] private static partial Regex MetaCharacters();
    [GeneratedRegex(@"(\\*)""")] private static partial Regex QuotedBackslashes();
    [GeneratedRegex(@"(\\*)$")] private static partial Regex TrailingBackslashes();
    [GeneratedRegex(@"node_modules[\\/].bin[\\/][^\\/]+\.cmd$", RegexOptions.IgnoreCase)] private static partial Regex CmdShim();

    public static McpProcessAdmission Resolve(string command, ImmutableArray<string> arguments, string cwd, IReadOnlyDictionary<string, string> environment)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in environment) builder[key] = value;
        var env = builder.ToImmutable();
        var file = Which(command, cwd, env);
        if (file is not null && Path.GetExtension(file).ToLowerInvariant() is ".exe" or ".com")
            return new(file, arguments, cwd, env);
        var shim = file is not null && CmdShim().IsMatch(file);
        var line = string.Join(' ', new[] { MetaCharacters().Replace(Path.TrimEndingDirectorySeparator(command.Replace('/', '\\')), "^$1") }
            .Concat(arguments.Select(argument => EscapeArgument(argument, shim))));
        var shell = env.GetValueOrDefault("ComSpec") is { Length: > 0 } comspec && Path.IsPathFullyQualified(comspec) ? comspec
            : Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.System), "cmd.exe");
        return new(shell, [], cwd, env) { VerbatimArguments = $"/d /s /c \"{line}\"" };
    }

    /// <summary>escape.argument: quote for the CRT, then caret-escape cmd metacharacters (twice for npm shims).</summary>
    public static string EscapeArgument(string argument, bool doubleEscape)
    {
        var escaped = QuotedBackslashes().Replace(argument, "$1$1\\\"");
        escaped = "\"" + TrailingBackslashes().Replace(escaped, "$1$1") + "\"";
        escaped = MetaCharacters().Replace(escaped, "^$1");
        return doubleEscape ? MetaCharacters().Replace(escaped, "^$1") : escaped;
    }

    /// <summary>node-which on Windows: a command with a path separator resolves against the cwd only; otherwise the cwd and
    /// then each PATH entry are tried with each PATHEXT extension (and the bare name first when it has an extension).</summary>
    public static string? Which(string command, string cwd, IReadOnlyDictionary<string, string> environment)
    {
        string? Variable(string name) => environment.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
        var extensions = (Variable("PATHEXT") is { Length: > 0 } pathExt ? pathExt : ".EXE;.CMD;.BAT;.COM")
            .Split(';').ToList();
        if (command.Contains('.') && extensions[0].Length != 0) extensions.Insert(0, "");
        IEnumerable<string> directories = command.Contains('/') || command.Contains('\\') ? [""]
            : new[] { cwd }.Concat((Variable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(entry => entry.Trim('"')));
        foreach (var directory in directories)
            foreach (var extension in extensions)
            {
                var candidate = Path.GetFullPath(Path.Combine(directory.Length == 0 ? cwd : Path.GetFullPath(directory, cwd), command + extension));
                if (File.Exists(candidate)) return candidate;
            }
        return null;
    }
}
