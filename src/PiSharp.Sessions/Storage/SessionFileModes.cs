namespace PiSharp.Sessions.Storage;

/// <summary>
/// Security review 2026-12-17 (L12): session files hold whole conversations and tool output, so on Unix the files written here are
/// created 0600, an existing file loses its group and other bits when it is opened for writing, and the folders created for them are
/// 0700. The default umask often gives 0644/0755, which lets other local users read sessions. Windows keeps inherited ACLs.
/// </summary>
internal static class SessionFileModes
{
    private const UnixFileMode Owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Options for a new session file: <paramref name="mode"/> with the 0600 create mode on Unix.</summary>
    internal static FileStreamOptions Options(FileMode mode, FileAccess access, FileShare share, int bufferSize, FileOptions options)
    {
        var result = new FileStreamOptions { Mode = mode, Access = access, Share = share, BufferSize = bufferSize, Options = options };
        if (!OperatingSystem.IsWindows() && mode is not (FileMode.Open or FileMode.Truncate))
            result.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return result;
    }

    /// <summary>Removes the group and other bits of an open file on Unix; a file this user cannot change keeps its mode.</summary>
    internal static void Restrict(FileStream stream)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            var mode = File.GetUnixFileMode(stream.SafeFileHandle);
            if ((mode & ~Owner) != 0) File.SetUnixFileMode(stream.SafeFileHandle, mode & Owner);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary><see cref="Directory.CreateDirectory(string)"/> with every folder it creates 0700 on Unix.</summary>
    internal static void CreateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) { Directory.CreateDirectory(path); return; }
        // Directory.CreateDirectory(path, mode) gives the mode only to the last folder, like mkdir -p -m: the parents it creates get the
        // umask default (often 0755). So each missing folder is created here, outermost first.
        var missing = new Stack<string>();
        for (var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); !string.IsNullOrEmpty(current) && !Directory.Exists(current); current = Path.GetDirectoryName(current))
            missing.Push(current);
        while (missing.TryPop(out var folder)) Directory.CreateDirectory(folder, Owner);
    }
}
