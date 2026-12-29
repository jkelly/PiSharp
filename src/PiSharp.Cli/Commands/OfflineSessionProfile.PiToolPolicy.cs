// Pi 06a466935536f8c9bcacb2d5efc0fc021be1bdff (MIT): packages/coding-agent/src/utils/shell.ts (getShellConfig, getShellEnv) and
// packages/coding-agent/src/core/tools/bash.ts (the bash tool runs any command in the session cwd, spilling to os.tmpdir()).
using System.Collections;
using System.Collections.Immutable;
using PiSharp.Tools;
using PiSharp.Tools.Processes;

namespace PiSharp.Cli.Commands;

internal sealed partial class OfflineSessionProfile
{
    /// <summary>The bash tool and user bash of the <c>pi</c> tool policy (owner decision 0004): the discovered shell (settings
    /// <c>shellPath</c>, then platform discovery), the full environment with Pi's bin directory first on PATH, output spilled to the
    /// temporary directory as upstream does. createLocalBashOperations resolves the shell inside exec, so the bash tool stays registered
    /// when no shell is found and every command (the model's and the user's) fails with getShellConfig's error; a shellPath that is a
    /// directory (existsSync accepts it) fails each command with spawn's error for it.</summary>
    private static (BashTool? Bash, UserBashHost? UserBash, OwnedProcessCleanup? Cleanup, string? Shell) PiBash(
        PiSharp.Cli.Pi.PiToolPolicy policy, BuiltinToolSettings settings, string workspace, Func<BashSessionEnvironment?> session)
    {
        // Windows runs the native job-object runner; Linux and macOS the POSIX process-group admission (posix_spawn into a fresh group).
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return (null, null, null, null);
        ShellConfiguration shell; string? shellError = null;
        var spill = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var environment = ShellDiscovery.ShellEnvironment(policy.Environment ?? ProcessEnvironment(), ShellDiscovery.BinDirectory(), OperatingSystem.IsWindows());
        if (!environment.ContainsKey("POWERSHELL_TELEMETRY_OPTOUT")) environment = environment.SetItem("POWERSHELL_TELEMETRY_OPTOUT", "1");
        var unboundedOutput = new ProcessRunnerOptions(MaximumRawBytes: int.MaxValue);
        try { shell = ShellDiscovery.Resolve(settings.ShellPath); }
        catch (ShellDiscoveryException error)
        {
            try { shell = ShellDiscovery.Resolve(settings.ShellPath, ShellHost.Current with { DirectoryExists = Directory.Exists }); }
            catch (ShellDiscoveryException) { shell = ShellDiscovery.ForBash(settings.ShellPath is { Length: > 0 } configured ? configured : "bash"); shellError = error.Message; }
        }
        var cleanup = new OwnedProcessCleanup(OperatingSystem.IsWindows() ? new NativeProcessRunner(unboundedOutput)
            : new PiSharp.Tools.Processes.Unix.UnixProcessRunner(new PiSharp.Tools.Processes.Unix.PosixSpawnProcessAdmission(), unboundedOutput));
        try
        {
            var options = shellError is null ? BashToolOptions.FromShell(shell, workspace, environment, spill)
                : BashToolOptions.Unavailable(shellError, shell.Shell, workspace, environment, spill);
            var bash = new BashTool(cleanup, options with { CommandPrefix = settings.ShellCommandPrefix, SessionEnvironment = session });
            IShellOperations operations = shellError is not null ? new UnavailableShellOperations(shellError)
                : OperatingSystem.IsWindows() ? new NativeShellOperations(shell, environment, spill, unboundedOutput)
                : new PiSharp.Tools.Processes.Unix.PosixShellOperations(shell, environment, spill);
            var user = new UserBashHost(new(operations, spill), settings.ShellCommandPrefix);
            return (bash, user, cleanup, shell.Shell);
        }
        catch (ArgumentException) { return (null, null, null, null); }
    }

    /// <summary>The PowerShell tool of the <c>pi</c> tool policy: discovers <c>pwsh</c> (PowerShell 7) then Windows PowerShell 5.1,
    /// sharing the process-cleanup runner and environment with <see cref="PiBash"/>. Off by default; selectable via <c>--tools +powershell</c>.</summary>
    private static (PowerShellTool? PowerShell, OwnedProcessCleanup? Cleanup, string? Shell) PiPowerShell(
        PiSharp.Cli.Pi.PiToolPolicy policy, BuiltinToolSettings settings, string workspace,
        OwnedProcessCleanup? existingCleanup, Func<BashSessionEnvironment?> session)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return (null, existingCleanup, null);
        ShellConfiguration shell; string? shellError = null;
        try { shell = PowerShellDiscovery.Resolve(); }
        catch (ShellDiscoveryException error)
        {
            if (!OperatingSystem.IsWindows()) return (null, existingCleanup, null);
            shell = PowerShellDiscovery.ForPowerShell("powershell.exe");
            shellError = error.Message;
        }
        var spill = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var environment = ShellDiscovery.ShellEnvironment(policy.Environment ?? ProcessEnvironment(), ShellDiscovery.BinDirectory(), OperatingSystem.IsWindows());
        if (!environment.ContainsKey("POWERSHELL_TELEMETRY_OPTOUT")) environment = environment.SetItem("POWERSHELL_TELEMETRY_OPTOUT", "1");
        var unboundedOutput = new ProcessRunnerOptions(MaximumRawBytes: int.MaxValue);
        var cleanup = existingCleanup ?? new OwnedProcessCleanup(OperatingSystem.IsWindows() ? new NativeProcessRunner(unboundedOutput)
            : new PiSharp.Tools.Processes.Unix.UnixProcessRunner(new PiSharp.Tools.Processes.Unix.PosixSpawnProcessAdmission(), unboundedOutput));
        try
        {
            var options = shellError is null ? BashToolOptions.FromShell(shell, workspace, environment, spill)
                : BashToolOptions.Unavailable(shellError, shell.Shell, workspace, environment, spill);
            var tool = new PowerShellTool(cleanup, options with { CommandPrefix = settings.ShellCommandPrefix, SessionEnvironment = session });
            return (tool, cleanup, shell.Shell);
        }
        catch (ArgumentException) { return (null, existingCleanup, null); }
    }

    /// <summary>Source createLocalShellOperations exec when getShellConfig throws ("Custom shell path not found", "No bash shell found"):
    /// the command fails with that message before anything runs.</summary>
    private sealed class UnavailableShellOperations(string message) : IShellOperations
    {
        public ValueTask<int?> ExecuteAsync(string command, string workingDirectory, ProcessRawOutputCallback onData, CancellationToken cancellationToken) =>
            throw new PiSharp.Agent.ToolSourceErrorException(message);
    }

    /// <summary>The separated process runner of the search tools: the native runner on Windows, the POSIX process-group runner on Linux
    /// and macOS.</summary>
    internal static ISeparatedProcessRunner PiProcessRunner() => OperatingSystem.IsWindows() ? new NativeProcessRunner()
        : new PiSharp.Tools.Processes.Unix.UnixProcessRunner(new PiSharp.Tools.Processes.Unix.PosixSpawnProcessAdmission());

    /// <summary>The process environment (source process.env), one entry per name.</summary>
    internal static IReadOnlyDictionary<string, string> ProcessEnvironment()
    {
        var result = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            if (entry.Key is string key && key.Length > 0 && !key.Contains('=') && entry.Value is string value) result.TryAdd(key, value);
        return result;
    }
}
