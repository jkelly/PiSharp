// Decision 0020: moved out of src/PiSharp.Cli/Mcp/McpSessionHost.cs (unchanged but public) so PiSharp Desktop's host starts MCP
// servers as the CLI does. cross-spawn 7 (MIT): Windows command resolution and cmd.exe escaping.
using System.Collections.Immutable;
using System.Text.RegularExpressions;
using PiSharp.Tools.Processes.Mcp;

namespace PiSharp.Cli.Mcp;

/// <summary>cross-spawn on Windows: resolve the command like node-which (PATH, with PATHEXT), run `.exe`/`.com` files directly and
/// everything else (batch files and npm `.cmd` shims) through `cmd.exe /d /s /c "…"` with cmd escaping.
/// Security review 2026-12-17 (H2): unlike node-which and cross-spawn, a bare name is never looked up in the working folder, and
/// cmd.exe gets the resolved absolute path (cmd.exe would search its working folder first too). A repository that ships `npx.cmd`
/// must not run when an MCP server or npm is started there, trusted or not. A name with a path separator still resolves against
/// the working folder.</summary>
public static partial class WindowsCommand
{
    [GeneratedRegex(@"([()\][%!^""`<>&|;, *?])")] private static partial Regex MetaCharacters();
    [GeneratedRegex(@"(\\*)""")] private static partial Regex QuotedBackslashes();
    [GeneratedRegex(@"(\\*)$")] private static partial Regex TrailingBackslashes();
    [GeneratedRegex(@"node_modules[\\/].bin[\\/][^\\/]+\.cmd$", RegexOptions.IgnoreCase)] private static partial Regex CmdShim();

    /// <summary>The admission that runs <paramref name="command"/>: the resolved file itself, or cmd.exe with that file's absolute path.</summary>
    /// <exception cref="FileNotFoundException">The command is not found (<c>spawn &lt;command&gt; ENOENT</c>).</exception>
    public static McpProcessAdmission Resolve(string command, ImmutableArray<string> arguments, string cwd, IReadOnlyDictionary<string, string> environment)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in environment) builder[key] = value;
        var env = builder.ToImmutable();
        // Security review 2026-12-17 (H2): cross-spawn hands an unresolved name to cmd.exe, which then finds it in the working folder.
        var file = Which(command, cwd, env) ?? throw new FileNotFoundException($"spawn {command} ENOENT", command);
        if (Path.GetExtension(file).ToLowerInvariant() is ".exe" or ".com")
            return new(file, arguments, cwd, env);
        var shim = CmdShim().IsMatch(file);
        var line = string.Join(' ', new[] { MetaCharacters().Replace(file, "^$1") }
            .Concat(arguments.Select(argument => EscapeArgument(argument, shim))));
        return new(CommandShell(env.GetValueOrDefault("ComSpec")), [], cwd, env.SetItem(NoCurrentDirectoryVariable, "1"))
        { VerbatimArguments = $"/d /s /c \"{line}\"" };
    }

    /// <summary>Set to <c>1</c> in cmd.exe's environment, cmd.exe looks a bare program name up on PATH only, not in its working folder
    /// first (NeedCurrentDirectoryForExePath). Security review 2026-12-17 (H2): npm's .cmd shims start <c>node</c> by its bare name,
    /// and a config command's first word is a bare name, so a node.exe or op.exe in the project folder would run without it.</summary>
    public const string NoCurrentDirectoryVariable = "NoDefaultCurrentDirectoryInExePath";

    /// <summary>The command interpreter to start: <paramref name="comSpec"/> when it is a fully qualified path, else
    /// <c>%SystemRoot%\System32\cmd.exe</c>. Security review 2026-12-17 (H2): never a bare <c>cmd.exe</c>, which Windows would look
    /// for in the application and current folders first.</summary>
    public static string CommandShell(string? comSpec) =>
        comSpec is { Length: > 0 } && Path.IsPathFullyQualified(comSpec) ? comSpec
            : Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.System), "cmd.exe");

    /// <summary>escape.argument: quote for the CRT, then caret-escape cmd metacharacters (twice for npm shims).</summary>
    public static string EscapeArgument(string argument, bool doubleEscape)
    {
        var escaped = QuotedBackslashes().Replace(argument, "$1$1\\\"");
        escaped = "\"" + TrailingBackslashes().Replace(escaped, "$1$1") + "\"";
        escaped = MetaCharacters().Replace(escaped, "^$1");
        return doubleEscape ? MetaCharacters().Replace(escaped, "^$1") : escaped;
    }

    /// <summary>node-which on Windows, without its working-folder step: a command with a path separator (or a drive) resolves against
    /// <paramref name="cwd"/> only; a bare name is tried in each fully qualified PATH entry with each PATHEXT extension (and as given
    /// first when it has an extension). Security review 2026-12-17 (H2): node-which tries the cwd before PATH, and a relative PATH
    /// entry would do the same, so neither is searched; a workspace file must not shadow a program.</summary>
    public static string? Which(string command, string cwd, IReadOnlyDictionary<string, string> environment)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Length == 0 || command.Contains('\0')) return null;
        string? Variable(string name) => environment.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
        var extensions = (Variable("PATHEXT") is { Length: > 0 } pathExt ? pathExt : ".EXE;.CMD;.BAT;.COM")
            .Split(';').ToList();
        if (command.Contains('.') && extensions[0].Length != 0) extensions.Insert(0, "");
        static string? Existing(Func<string> candidate)
        {
            try { return candidate() is var path && File.Exists(path) ? path : null; }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        }
        if (command.IndexOfAny(['/', '\\', ':']) >= 0)
            return extensions.Select(extension => Existing(() => Path.GetFullPath(command + extension, cwd))).FirstOrDefault(path => path is not null);
        foreach (var directory in (Variable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Select(entry => entry.Trim().Trim('"')))
        {
            if (!Path.IsPathFullyQualified(directory)) continue;
            foreach (var extension in extensions)
                if (Existing(() => Path.GetFullPath(Path.Join(directory, command + extension))) is { } found) return found;
        }
        return null;
    }
}
