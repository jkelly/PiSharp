// Pi f9a26365568127461c47a07a37dcb42c140a3ac5 (MIT): packages/coding-agent/src/utils/shell.ts (getShellConfig, getShellEnv)
// and utils/paths.ts (normalizePath for the shellPath setting).
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace PiSharp.Tools.Processes;

/// <summary>Source ShellConfig.commandTransport: the command as the last argument, written to stdin, or passed in an env var.</summary>
public enum ShellCommandTransport { Argv, Stdin, Env }

/// <summary>Source ShellConfig: the shell, its leading arguments and how the command reaches it.</summary>
public sealed record ShellConfiguration(string Shell, ImmutableArray<string> Arguments,
    ShellCommandTransport CommandTransport = ShellCommandTransport.Argv)
{
    /// <summary>The full argv after the shell for one command (source spawn arguments).</summary>
    public ImmutableArray<string> CommandArguments(string command) =>
        CommandTransport == ShellCommandTransport.Argv ? Arguments.Add(PrepareCommand(command)) : Arguments;

    private const string WindowsPowerShellExitSuffix = "\n;\nif ($?) { exit 0 }\nif (($LASTEXITCODE -eq 0) -and (\"$($Error[0].FullyQualifiedErrorId)\" -like \"NativeCommandError*\")) { exit 0 }\nexit 1";

    /// <summary>PowerShell 5.1 redirects native stderr into error records even on a successful native exit.</summary>
    public string PrepareCommand(string command)
    {
        var basename = Shell.Replace('\\', '/').Split('/')[^1];
        return basename.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase) &&
            !command.TrimEnd().EndsWith('`') && !command.EndsWith(WindowsPowerShellExitSuffix, StringComparison.Ordinal)
            ? command + WindowsPowerShellExitSuffix : command;
    }
}

/// <summary>Source getShellConfig failures ("Custom shell path not found", "No bash shell found").</summary>
public sealed class ShellDiscoveryException(string message) : Exception(message);

/// <summary>Host facts shell discovery reads. <see cref="Current"/> is the running process; tests supply their own. Its
/// <see cref="FileExists"/> is <see cref="File.Exists"/>, which reads attributes without following reparse points, so a Microsoft Store
/// app execution alias counts as present, as source shellPathExists (access F_OK) has it.</summary>
public sealed record ShellHost(bool IsWindows, Func<string, string?> GetEnvironmentVariable, Func<string, bool> FileExists,
    string HomeDirectory)
{
    public static ShellHost Current { get; } = new(OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable, File.Exists,
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) { GetGitShellPath = QueryGitShell };

    public Func<string, string?>? GetGitShellPath { get; init; }

    private static string? QueryGitShell(string git)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(git)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "var", "GIT_SHELL_PATH" }
            });
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!Task.WhenAll(process.WaitForExitAsync(), output, error).Wait(TimeSpan.FromSeconds(5)))
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                return null;
            }
            return process.ExitCode == 0 ? output.Result.Trim() : null;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or AggregateException)
        { return null; }
    }

    /// <summary>Source existsSync also accepts a directory as the custom shell path (spawn then refuses it). Null (the default, also for
    /// <see cref="Current"/>): a directory is not found; the pi policy then retries with it set and spawns the directory, as upstream does.</summary>
    public Func<string, bool>? DirectoryExists { get; init; }
}

/// <summary>Source shell resolution, shell environment and the shellPath setting normalization.</summary>
public static class ShellDiscovery
{
    private static readonly Regex LegacyWsl = new(@"^[a-z]:\\windows\\(?:system32|sysnative)\\bash\.exe$", RegexOptions.CultureInvariant);

    /// <summary>Source isLegacyWslBashPath: the inbox WSL launcher, which receives the command over standard input. It is
    /// <c>System32\bash.exe</c> or <c>Sysnative\bash.exe</c> under <c>%SystemRoot%</c>; only when SystemRoot is unset, under
    /// <c>&lt;drive&gt;:\Windows</c>. A SystemRoot that is not a drive path matches nothing.</summary>
    public static bool IsLegacyWslBashPath(string path, ShellHost? host = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        host ??= ShellHost.Current;
        var normalized = Win32Normalize(path).ToLowerInvariant();
        if (host.GetEnvironmentVariable("SystemRoot") is { Length: > 0 } systemRoot)
        {
            if (!Regex.IsMatch(systemRoot, @"^[a-z]:[\\/]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
            return new[] { "System32", "Sysnative" }.Any(directory =>
                normalized == Win32Normalize(systemRoot + "\\" + directory + "\\bash.exe").ToLowerInvariant());
        }
        return LegacyWsl.IsMatch(normalized);
    }

    /// <summary>Node <c>path.win32.normalize</c>: <c>\</c> separators, repeated ones collapsed, <c>.</c> and <c>..</c> resolved.</summary>
    private static string Win32Normalize(string path)
    {
        var text = path.Replace('/', '\\');
        var root = text.Length >= 2 && text[1] == ':' ? text[..2] : "";
        var rest = text[root.Length..];
        var absolute = rest.StartsWith('\\');
        var parts = new List<string>();
        foreach (var part in rest.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == ".." && parts.Count > 0 && parts[^1] != "..") parts.RemoveAt(parts.Count - 1);
            else if (part != ".." || !absolute) parts.Add(part);
        }
        var joined = string.Join('\\', parts);
        if (joined.Length > 0 && rest.EndsWith('\\')) joined += "\\";
        return root + (absolute ? "\\" : "") + (joined.Length > 0 || absolute ? joined : ".");
    }

    /// <summary>Environment variable that carries the command when <c>commandTransport</c> is <see cref="ShellCommandTransport.Env"/>.</summary>
    public const string CommandEnvironmentVariable = "PI_BASH_COMMAND";

    private const string WindowsEnvCommandRunner =
        ": \"${PI_BASH_COMMAND?pi: the command was not passed in PI_BASH_COMMAND}\"; eval -- \"unset PI_BASH_COMMAND; $PI_BASH_COMMAND\"";

    /// <summary>Whether <paramref name="path"/> names a Windows bash binary (Git Bash, MSYS2, Cygwin), excluding WindowsApps WSL shims.</summary>
    public static bool IsWindowsBashPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var segments = Win32Normalize(path).ToLowerInvariant().Split('\\');
        if (segments.Length == 0) return false;
        var name = segments[^1];
        return name is "bash.exe" or "bash" && !segments[..^1].Contains("windowsapps", StringComparer.Ordinal);
    }

    /// <summary>Source getBashShellConfig: <c>-s</c> over standard input for legacy WSL bash, env transport for Windows bash, otherwise <c>-c</c>.</summary>
    public static ShellConfiguration ForBash(string shell, ShellHost? host = null)
    {
        if (IsLegacyWslBashPath(shell, host)) return new(shell, ["-s"], ShellCommandTransport.Stdin);
        host ??= ShellHost.Current;
        if (host.IsWindows && IsWindowsBashPath(shell)) return new(shell, ["-c", WindowsEnvCommandRunner], ShellCommandTransport.Env);
        return new(shell, ["-c"]);
    }

    /// <summary>
    /// Source getShellConfig: 1. the configured shellPath, 2. on Windows Git Bash under ProgramFiles and
    /// ProgramFiles(x86), then bash.exe on PATH, 3. on Unix /bin/bash, bash on PATH, then sh.
    /// </summary>
    public static ShellConfiguration Resolve(string? customShellPath = null, ShellHost? host = null)
    {
        host ??= ShellHost.Current;
        if (!string.IsNullOrEmpty(customShellPath))
        {
            if (host.FileExists(customShellPath) || host.DirectoryExists?.Invoke(customShellPath) == true) return ForBash(customShellPath, host);
            throw new ShellDiscoveryException($"Custom shell path not found: {customShellPath}");
        }
        if (host.IsWindows)
        {
            var paths = new List<string>();
            if (host.GetEnvironmentVariable("ProgramFiles") is { Length: > 0 } programFiles) paths.Add($"{programFiles}\\Git\\bin\\bash.exe");
            if (host.GetEnvironmentVariable("ProgramFiles(x86)") is { Length: > 0 } programFilesX86) paths.Add($"{programFilesX86}\\Git\\bin\\bash.exe");
            foreach (var path in paths) if (host.FileExists(path)) return ForBash(path, host);
            const string gitShellSuffix = @"\usr\bin\sh.exe";
            if (FindExecutableOnPath("git.exe", host) is { } git && host.GetGitShellPath?.Invoke(git) is { } shell &&
                Win32Normalize(shell) is { } normalized && normalized.EndsWith(gitShellSuffix, StringComparison.OrdinalIgnoreCase))
            {
                var launcher = normalized[..^gitShellSuffix.Length] + @"\bin\bash.exe";
                if (host.FileExists(launcher)) return ForBash(launcher, host);
            }
            if (FindExecutableOnPath("bash.exe", host) is { } onPath) return ForBash(onPath, host);
            throw new ShellDiscoveryException("No bash shell found. Options:\n" +
                "  1. Install Git for Windows: https://git-scm.com/download/win\n" +
                "  2. Add your bash to PATH (Cygwin, MSYS2, etc.)\n" +
                "  3. Set shellPath in settings.json\n\n" +
                "Searched Git Bash in:\n" + string.Join("\n", paths.Select(path => "  " + path)) + "\n  the Git for Windows installation of git.exe on PATH");
        }
        if (host.FileExists("/bin/bash")) return ForBash("/bin/bash", host);
        if (FindExecutableOnPath("bash", host) is { } bash) return ForBash(bash, host);
        // Source { shell: "sh" } relies on spawn's PATH lookup; native launches need the absolute file.
        return new(FindExecutableOnPath("sh", host) ?? "/bin/sh", ["-c"]);
    }

    /// <summary>
    /// Source findExecutableOnPath (<c>where</c> on Windows, <c>which</c> on Unix): the first PATH entry holding the file.
    /// Unlike <c>where</c>, the current directory is not searched first, so a workspace file cannot shadow the shell.
    /// </summary>
    public static string? FindExecutableOnPath(string executable, ShellHost? host = null)
    {
        host ??= ShellHost.Current;
        var path = host.GetEnvironmentVariable("PATH") ?? host.GetEnvironmentVariable("Path");
        if (string.IsNullOrEmpty(path)) return null;
        foreach (var entry in path.Split(host.IsWindows ? ';' : ':'))
        {
            var directory = entry.Trim().Trim('"');
            // Joined with the host's own separator rules, so discovery is the same whichever OS evaluates it.
            if (host.IsWindows ? !Regex.IsMatch(directory, @"^(?:[A-Za-z]:[\\/]|\\\\[^\\/])", RegexOptions.CultureInvariant) : !directory.StartsWith('/')) continue;
            var candidate = directory.TrimEnd(host.IsWindows ? ['\\', '/'] : ['/']) + (host.IsWindows ? "\\" : "/") + executable;
            if (host.FileExists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>Source SettingsManager.getShellPath: normalizePath expands a leading ~ and, on Windows, MSYS/Cygwin/WSL drive paths.</summary>
    public static string NormalizeShellPath(string path, ShellHost? host = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        host ??= ShellHost.Current;
        var normalized = path;
        if (host.IsWindows && normalized.StartsWith('/') && !normalized.StartsWith("//", StringComparison.Ordinal) && !normalized.Contains('\\'))
        {
            var drive = Regex.Match(normalized, "^/(?:mnt/|cygdrive/)?([a-z])(?:/(.*))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (drive.Success) normalized = char.ToUpperInvariant(drive.Groups[1].Value[0]) + ":\\" + drive.Groups[2].Value.Replace('/', '\\');
        }
        if (normalized == "~") return host.HomeDirectory;
        if (normalized.StartsWith("~/", StringComparison.Ordinal) || host.IsWindows && normalized.StartsWith("~\\", StringComparison.Ordinal))
            return Path.Join(host.HomeDirectory, normalized[2..]);
        if (normalized.StartsWith("file://", StringComparison.Ordinal) && Uri.TryCreate(normalized, UriKind.Absolute, out var uri) && uri.IsFile)
            return uri.LocalPath;
        return normalized;
    }

    /// <summary>
    /// Source getShellEnv: the given environment with Pi's bin directory (<c>$PI_CODING_AGENT_DIR/bin</c>, default
    /// <c>~/.pi/agent/bin</c>) prepended to PATH unless already present. The PATH key keeps its existing spelling.
    /// </summary>
    public static ImmutableDictionary<string, string> ShellEnvironment(IReadOnlyDictionary<string, string> environment, string binDirectory,
        bool windows)
    {
        ArgumentNullException.ThrowIfNull(environment); ArgumentException.ThrowIfNullOrEmpty(binDirectory);
        var key = environment.Keys.FirstOrDefault(name => name.Equals("path", StringComparison.OrdinalIgnoreCase)) ?? "PATH";
        var current = environment.TryGetValue(key, out var value) ? value : "";
        var delimiter = windows ? ';' : ':';
        var entries = current.Split(delimiter).Where(entry => entry.Length != 0);
        var updated = entries.Contains(binDirectory, StringComparer.Ordinal) ? current
            : string.Join(delimiter, new[] { binDirectory, current }.Where(part => part.Length != 0));
        return environment.ToImmutableDictionary(StringComparer.Ordinal).SetItem(key, updated);
    }

    /// <summary>Source getBinDir: <c>$PI_CODING_AGENT_DIR/bin</c> (with ~ expansion), else <c>~/.pi/agent/bin</c>.</summary>
    public static string BinDirectory(ShellHost? host = null)
    {
        host ??= ShellHost.Current;
        var configured = host.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
        var agent = string.IsNullOrEmpty(configured) ? Path.Join(host.HomeDirectory, ".pi", "agent") : NormalizeShellPath(configured, host);
        return Path.Join(agent, "bin");
    }
}
