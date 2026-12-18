// Security review 2026-12-17 (L5): the durable device token must be readable by the current user only. On Unix that is mode 600; on Windows
// a file takes its folder's inherited ACL, and a --data-dir on a non-system drive (D:\pisharp) usually lets Authenticated Users read it.
// So the token is created with an ACL that names the current user only (no inherited entries), and an existing or restored one is restricted
// the same way. This is the approach of PiSharp Desktop's DataFolder.RestrictToUser, kept here so the durable server and restore need no
// Desktop code.
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace PiSharp.Durable.Hosting;

/// <summary>Files only the current user can read and write (Windows: an ACL naming only the user; elsewhere: mode 600).</summary>
public static class OwnerOnlyFile
{
    /// <summary>Makes <paramref name="path"/> readable and writable by the current user only.</summary>
    public static void Restrict(string path)
    {
        if (OperatingSystem.IsWindows()) new FileInfo(path).SetAccessControl(UserOnly());
        else File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>Like <see cref="Restrict"/>, but a file the user cannot change (another user's, say) is left as it is.</summary>
    /// <returns>Whether the file is now restricted.</returns>
    public static bool TryRestrict(string path)
    {
        try
        {
            Restrict(path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Writes <paramref name="text"/> (UTF-8) to a new <paramref name="path"/>, replacing a file there, that only the current user
    /// can read from its first byte.</summary>
    public static void WriteAllText(string path, string text) => WriteAllBytes(path, Encoding.UTF8.GetBytes(text));

    /// <summary>Writes <paramref name="bytes"/> to a new <paramref name="path"/>, replacing a file there, that only the current user can read
    /// from its first byte.</summary>
    public static void WriteAllBytes(string path, ReadOnlySpan<byte> bytes)
    {
        // A file that exists keeps its ACL when it is opened, so it goes first and the new one is created with the user-only ACL.
        File.Delete(path);
        using var stream = Create(path);
        stream.Write(bytes);
    }

    private static FileStream Create(string path)
    {
        if (OperatingSystem.IsWindows())
            return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.Synchronize, FileShare.None, 4096, FileOptions.None, UserOnly());
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
    }

    [SupportedOSPlatform("windows")]
    private static FileSecurity UserOnly()
    {
        var user = WindowsIdentity.GetCurrent().User ?? throw new UnauthorizedAccessException("The current Windows account has no security identifier.");
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }
}
