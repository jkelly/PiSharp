// Security review 2026-12-17 (H2): Process.Start with a bare program name looks in the application folder and then the current folder
// before PATH (CreateProcess on Windows; .NET's own lookup does the same on Linux and macOS, where Node's spawn uses execvp and PATH only).
// The current folder is usually the user's project, so a tmux, fd, gh, git or dotnet checked into a repository would run in place of the
// real program, before the user has decided whether to trust the project. Compiled into PiSharp.Tui and linked into PiSharp.CodingAgent,
// PiSharp.Durable.Hosting and PiSharp.Chord.Hosting (none of them can reference PiSharp.Cli's ProgramPath); each copy is internal.
namespace PiSharp.Internal;

internal static class ExecutablePath
{
    /// <summary>
    /// The program to start for <paramref name="name"/>. A name with a directory part (or rooted) is returned as given. A bare name is
    /// looked up in the fully qualified PATH entries only, in order: on Windows the name as given when it has an extension, then with
    /// <c>.exe</c> (as CreateProcess would), elsewhere an executable file of that name. Null when no entry holds it. The current folder
    /// and relative PATH entries are never searched.
    /// </summary>
    internal static string? Find(string name, Func<string, string?>? environment = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length == 0 || name.Contains('\0')) return null;
        if (Path.IsPathRooted(name) || name.Contains('/') || OperatingSystem.IsWindows() && name.IndexOfAny(['\\', ':']) >= 0) return name;
        string[] files = !OperatingSystem.IsWindows() ? [name] : Path.HasExtension(name) ? [name, name + ".exe"] : [name + ".exe"];
        var path = (environment ?? Environment.GetEnvironmentVariable)("PATH") ?? "";
        foreach (var entry in path.Split(Path.PathSeparator))
        {
            var directory = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            foreach (var file in files)
            {
                string candidate;
                try { candidate = Path.GetFullPath(Path.Join(directory, file)); }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
                if (File.Exists(candidate) && (OperatingSystem.IsWindows() ||
                    (File.GetUnixFileMode(candidate) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0))
                    return candidate;
            }
        }
        return null;
    }

    /// <summary><see cref="Find"/>, or the "file not found" <see cref="System.ComponentModel.Win32Exception"/> that
    /// <see cref="System.Diagnostics.Process.Start(System.Diagnostics.ProcessStartInfo)"/> throws for a missing program.</summary>
    internal static string Require(string name, Func<string, string?>? environment = null) =>
        Find(name, environment) ?? throw new System.ComponentModel.Win32Exception(2, $"spawn {name} ENOENT");
}
