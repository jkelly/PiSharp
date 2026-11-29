// Decision 0019 (P7): the panels' git runner. It is the Workbench's GitCommand (AgentCompare/Workspaces): an argument list, never a shell
// string; UTF-8 paths; no fsmonitor; prompts off; the inherited GIT_DIR family cleared. Looking at a folder therefore never runs a command
// the repository names (hooks, fsmonitor). What the user asks for in the panel (commit, push, pull) is the user's own git, so those
// commands get the repository's real hooks back (UserHooksAsync): the hooks path every other scope sets, or <common dir>\hooks.
using PiSharp.WebAgent.AgentCompare.Workspaces;

namespace PiSharp.Desktop.Panels.Git;

/// <summary>Runs git for the panels.</summary>
public sealed class PanelGit
{
    private readonly WorkspaceManagerOptions options;

    /// <summary>The runner the controls use; tests and the app may replace it before a panel loads.</summary>
    public static PanelGit Default { get; set; } = new();

    /// <summary>A runner.</summary>
    /// <param name="gitExecutable">The git executable; default <c>git</c> from PATH.</param>
    /// <param name="environment">Extra variables for every command (tests isolate the user's config); null removes one.</param>
    public PanelGit(string gitExecutable = "git", IReadOnlyDictionary<string, string?>? environment = null)
    {
        // GitCommand points core.hooksPath at <Root>\.no-hooks, a folder nothing creates.
        options = new WorkspaceManagerOptions
        {
            Root = Path.Join(Path.GetTempPath(), "pisharp-desktop-panels"),
            GitExecutable = gitExecutable,
            GitEnvironment = environment ?? new Dictionary<string, string?>(),
        };
        Command = new GitCommand(options);
    }

    /// <summary>The git executable.</summary>
    public string GitExecutable => options.GitExecutable;

    /// <summary>The time limit of a push, pull or fetch.</summary>
    public TimeSpan NetworkTimeout { get; init; } = TimeSpan.FromMinutes(10);

    internal GitCommand Command { get; }

    /// <summary>The variables that make every path argument literal (no globs, no magic).</summary>
    internal static IReadOnlyDictionary<string, string?> Literal { get; } = new Dictionary<string, string?> { ["GIT_LITERAL_PATHSPECS"] = "1" };

    internal Task<GitResult> RunAsync(string directory, IReadOnlyList<string> arguments, byte[]? input = null,
        IReadOnlyDictionary<string, string?>? environment = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        Command.RunAsync(directory, arguments, input, environment, timeout, cancellationToken);

    internal Task<GitResult> RequireAsync(string directory, IReadOnlyList<string> arguments, byte[]? input = null,
        IReadOnlyDictionary<string, string?>? environment = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        Command.RequireAsync(directory, arguments, input, environment, timeout, cancellationToken);

    /// <summary>The repository's top folder, or null when <paramref name="directory"/> is not in a git work tree (or does not exist).</summary>
    public async Task<string?> RepositoryRootAsync(string? directory, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return null;
        var result = await RunAsync(directory, ["rev-parse", "--show-toplevel"], cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.Ok && result.Line.Length > 0 ? Path.GetFullPath(result.Line) : null;
    }

    /// <summary>The options that give a user command the repository's own hooks back (they come after GitCommand's, so they win).</summary>
    internal async Task<string[]> UserHooksAsync(string root, CancellationToken cancellationToken)
    {
        var scoped = await RunAsync(root, ["config", "--show-scope", "--get-all", "core.hooksPath"], cancellationToken: cancellationToken).ConfigureAwait(false);
        var configured = scoped.Text.Split('\n').Select(line => line.TrimEnd('\r').Split('\t', 2)).Where(parts => parts.Length == 2 && parts[0] != "command")
            .Select(parts => parts[1]).LastOrDefault(value => value.Length > 0);
        if (configured is null)
        {
            var common = await RunAsync(root, ["rev-parse", "--path-format=absolute", "--git-common-dir"], cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!common.Ok) return [];
            configured = Path.Join(Path.GetFullPath(common.Line), "hooks");
        }
        return ["-c", "core.hooksPath=" + configured];
    }

    /// <summary>Finds <paramref name="name"/> (with Windows' executable extensions) on PATH; null when it is not there.</summary>
    public static string? FindOnPath(string name)
    {
        var extensions = Path.HasExtension(name) ? [""] : (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                try
                {
                    var candidate = Path.Join(folder.Trim('"'), name + extension);
                    if (File.Exists(candidate)) return Path.GetFullPath(candidate);
                }
                catch (ArgumentException) { }
            }
        }
        return null;
    }
}
