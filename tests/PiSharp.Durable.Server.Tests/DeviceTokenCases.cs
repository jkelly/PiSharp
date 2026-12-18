// Security review 2026-12-17 (L5): the durable device token is readable by the current user only on every platform. On Windows it used to
// take its folder's inherited ACL, so with --data-dir on a non-system drive Authenticated Users could read it. A new or rotated token is
// created with an ACL naming only the user, and a token stored before that is restricted when the device reads it.
using System.Security.AccessControl;
using System.Security.Principal;
using PiSharp.Durable.Server;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> DeviceTokenCases() =>
    [
        Case("device-token.is-readable-by-the-user-only", () =>
        {
            var directory = Path.Join(Path.GetTempPath(), "pisharp-token-" + Guid.NewGuid().ToString("N"));
            try
            {
                var path = DeviceConfig.TokenPath(directory);
                var token = DeviceConfig.EnsureToken(directory);
                Check(TokenOwnerOnly(path), "a new token");
                Equal(token, File.ReadAllText(path).Trim(), "the token is stored");
                var rotated = DeviceConfig.RotateToken(directory);
                Check(rotated != token && TokenOwnerOnly(path), "a rotated token");
                Equal(rotated, DeviceConfig.EnsureToken(directory), "the rotated token is read back");

                // A token stored before the fix, readable by others, is restricted when the device reads it.
                File.Delete(path);
                File.WriteAllText(path, token + "\n");
                if (OperatingSystem.IsWindows())
                {
                    var open = new FileSecurity();
                    open.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                    open.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
                    open.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), FileSystemRights.Read, AccessControlType.Allow));
                    new FileInfo(path).SetAccessControl(open);
                }
                else File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                Check(!TokenOwnerOnly(path), "precondition: others can read the old token");
                Equal(token, DeviceConfig.EnsureToken(directory), "the old token is kept");
                Check(TokenOwnerOnly(path), "and restricted to the user");
            }
            finally
            {
                try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }),
    ];

    /// <summary>Whether only the current user can read <paramref name="path"/>: on Windows a protected ACL with one rule, for the user;
    /// elsewhere mode 600.</summary>
    private static bool TokenOwnerOnly(string path)
    {
        if (!OperatingSystem.IsWindows()) return File.GetUnixFileMode(path) == (UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var security = new FileInfo(path).GetAccessControl();
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        return security.AreAccessRulesProtected && rules.Count == 1 && rules[0].IdentityReference.Equals(WindowsIdentity.GetCurrent().User) &&
            rules[0].AccessControlType == AccessControlType.Allow;
    }
}
