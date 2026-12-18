// Security review 2026-12-17 (H2): Process.Start with a bare program name looks in the application folder and then the current folder
// before PATH (CreateProcess on Windows; .NET's own lookup does the same on Linux and macOS, where Node's spawn uses execvp and PATH
// only). The CLI usually runs in the user's repository, so a checked-in git.exe, rundll32.exe or an executable `trash` would run instead
// of the real program. Launch sites that start a program by name resolve it here and start the absolute path.
using PiSharp.Tools.Processes;

namespace PiSharp.Cli.Pi;

internal static class ProgramPath
{
    /// <summary>The absolute path of <paramref name="name"/>: the first fully qualified PATH entry holding it (on Windows the name as
    /// given when it has an extension, then with <c>.exe</c> appended), or null. The current folder and relative PATH entries are never
    /// searched. A name with a directory part is returned as given.</summary>
    internal static string? Find(string name, Func<string, string?>? environment = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length == 0 || name.Contains('\0')) return null;
        if (Path.IsPathRooted(name) || name.Contains('/') || OperatingSystem.IsWindows() && name.IndexOfAny(['\\', ':']) >= 0) return name;
        var host = ShellHost.Current with { GetEnvironmentVariable = environment ?? Environment.GetEnvironmentVariable };
        if (!OperatingSystem.IsWindows()) return ShellDiscovery.FindExecutableOnPath(name, host);
        return (Path.HasExtension(name) ? ShellDiscovery.FindExecutableOnPath(name, host) : null) ?? ShellDiscovery.FindExecutableOnPath(name + ".exe", host);
    }

    /// <summary><see cref="Find"/>, or the "file not found" <see cref="System.ComponentModel.Win32Exception"/> that
    /// <see cref="System.Diagnostics.Process.Start(System.Diagnostics.ProcessStartInfo)"/> throws for a missing program.</summary>
    internal static string Require(string name, Func<string, string?>? environment = null) =>
        Find(name, environment) ?? throw new System.ComponentModel.Win32Exception(2, $"{name}: not found on PATH");
}
