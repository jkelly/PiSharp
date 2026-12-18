using System.Text;

namespace PiSharp.Cli.Pi;

/// <summary>
/// Security review 2026-12-17 (L12): the agent folder, session folders, session files and <c>pi-debug.log</c> hold conversations,
/// tool output and sometimes secrets, so on Unix the folders this process creates are 0700 and the files it writes are 0600 (an
/// existing file is tightened on each write). The default umask often gives 0755/0644, which lets other local users read them.
/// Windows keeps the ACLs the folder hands down.
/// </summary>
internal static class PiOwnerOnly
{
    internal const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    internal const UnixFileMode OwnerFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary><see cref="Directory.CreateDirectory(string)"/>, with every folder it creates 0700 on Unix. Existing folders keep
    /// their mode.</summary>
    internal static DirectoryInfo CreateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) return Directory.CreateDirectory(path);
        // Directory.CreateDirectory(path, mode) gives the mode only to the last folder, like mkdir -p -m: the parents it creates get the
        // umask default (often 0755). So each missing folder is created here, outermost first.
        var full = Path.GetFullPath(path);
        var missing = new Stack<string>();
        for (var current = Path.TrimEndingDirectorySeparator(full); !string.IsNullOrEmpty(current) && !Directory.Exists(current); current = Path.GetDirectoryName(current))
            missing.Push(current);
        while (missing.TryPop(out var folder)) Directory.CreateDirectory(folder, DirectoryMode);
        return new DirectoryInfo(full);
    }

    /// <summary>Removes the group and other bits of an existing file on Unix. A file this user cannot change is left as it is.</summary>
    internal static void Restrict(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)) != 0)
                File.SetUnixFileMode(path, mode & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary><see cref="File.WriteAllText(string, string, Encoding)"/> that creates the file 0600 on Unix and tightens an existing one
    /// before writing.</summary>
    internal static void WriteAllText(string path, string text, Encoding? encoding = null)
    {
        Restrict(path);
        using var stream = new FileStream(path, CreateOptions(FileMode.Create));
        var bytes = (encoding ?? new UTF8Encoding(false)).GetBytes(text);
        stream.Write(bytes);
    }

    /// <inheritdoc cref="WriteAllText"/>
    internal static async Task WriteAllTextAsync(string path, string text, Encoding? encoding = null, CancellationToken cancellationToken = default)
    {
        Restrict(path);
        await using var stream = new FileStream(path, CreateOptions(FileMode.Create, FileOptions.Asynchronous));
        var bytes = (encoding ?? new UTF8Encoding(false)).GetBytes(text);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>File stream options with the owner-only create mode on Unix.</summary>
    internal static FileStreamOptions CreateOptions(FileMode mode, FileOptions options = FileOptions.None)
    {
        var result = new FileStreamOptions { Mode = mode, Access = FileAccess.Write, Share = FileShare.Read, Options = options };
        if (!OperatingSystem.IsWindows() && mode is not (FileMode.Open or FileMode.Truncate)) result.UnixCreateMode = OwnerFileMode;
        return result;
    }
}
