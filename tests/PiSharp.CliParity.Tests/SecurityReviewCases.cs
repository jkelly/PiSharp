// Security review 2026-12-17: L7 (protected paths compared by resolved form) and L12 (owner-only agent files). Authored
// expectations against the native port; Unix mode checks run on Linux and macOS only.
using System.Diagnostics;
using System.Runtime.InteropServices;
using PiSharp.Cli.Authentication;
using PiSharp.Cli.Commands;
using PiSharp.Cli.Pi;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> SecurityReviewCases() =>
    [
        ("security-review.l7.protected-session-files-by-other-spellings", Sync(SecurityL7Spellings)),
        ("security-review.l7.protected-session-files-through-links", Sync(SecurityL7Links)),
        ("security-review.l12.auth-json-is-replaced-owner-only", SecurityL12AuthJson),
        ("security-review.l12.session-folders-and-debug-files-owner-only", Sync(SecurityL12OwnerOnly)),
    ];

    private const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode OwnerAll = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private sealed class SecurityLayout : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "pisharp-cli-parity", "security-" + Guid.NewGuid().ToString("N")[..8]);
        public string Sessions => Path.Combine(Root, "agent", "sessions");
        public string Folder => Path.Combine(Sessions, "--proj--");
        public string Session => Path.Combine(Folder, "s.jsonl");
        public string Workspace => Path.Combine(Root, "ws");
        public SecurityLayout()
        {
            Directory.CreateDirectory(Folder); Directory.CreateDirectory(Workspace);
            File.WriteAllText(Session, "{}\n");
        }
        public bool Protected(string target, IEnumerable<string>? trees = null) =>
            OfflineSessionProfile.IsPiProtectedPath(target, [Session], [], [Folder], trees ?? [Sessions]);
        public void Dispose() { try { Directory.Delete(Root, true); } catch { } }
    }

    private static void SecurityL7Spellings()
    {
        using var layout = new SecurityLayout();
        Check(layout.Protected(layout.Session), "the session file itself");
        Check(!layout.Protected(Path.Combine(layout.Workspace, "notes.txt")), "an ordinary workspace file is not protected");
        Check(!layout.Protected(Path.Combine(layout.Workspace, "new.jsonl")), "a .jsonl outside the session folders is not protected");
        Check(OfflineSessionProfile.ProtectionForm(Path.Combine(layout.Workspace, "a", "b.txt")) is { } missing &&
            missing.EndsWith(Path.Combine("ws", "a", "b.txt"), StringComparison.OrdinalIgnoreCase), "missing names are appended to the resolved folder");
        if (!OperatingSystem.IsWindows()) return;
        // Alternate data streams, trailing dots and spaces, and device prefixes name the same file on Windows.
        foreach (var spelling in new[] { layout.Session + "::$DATA", layout.Session + ":x", layout.Session + ".", layout.Session + " ",
            @"\\?\" + layout.Session, @"\\.\" + layout.Session, Path.Combine(layout.Folder, "other.jsonl::$DATA") })
            Check(layout.Protected(spelling), "protected spelling: " + spelling);
        // An 8.3 short name of the session folder (when the volume has them).
        var shortFolder = ShortPath(layout.Folder);
        if (shortFolder is not null && !string.Equals(shortFolder, layout.Folder, StringComparison.OrdinalIgnoreCase))
        {
            Check(layout.Protected(Path.Combine(shortFolder, "s.jsonl")), "short-name spelling of the session file");
            Check(layout.Protected(Path.Combine(shortFolder, "new.jsonl")), "short-name spelling of a new session file");
        }
    }

    private static void SecurityL7Links()
    {
        using var layout = new SecurityLayout();
        var link = Path.Combine(layout.Workspace, "link");
        if (!TryLinkDirectory(link, layout.Folder)) throw new SkipException("Creating a directory link needs a privilege this account lacks.");
        Check(layout.Protected(Path.Combine(link, "s.jsonl")), "the session file through a link");
        Check(layout.Protected(Path.Combine(link, "fresh.jsonl")), "a new session file through a link (missing leaf)");
        Check(!layout.Protected(Path.Combine(link, "readme.txt")), "a non-session file through the link stays allowed");
        // A protected root spelled through a link protects the real files too.
        var agentLink = Path.Combine(layout.Workspace, "agent-link");
        if (TryLinkDirectory(agentLink, Path.Combine(layout.Root, "agent")))
            Check(OfflineSessionProfile.IsPiProtectedPath(layout.Session, [], [], [], [Path.Combine(agentLink, "sessions")]), "a protected tree given through a link");
        // A dangling link is refused: a later create would follow it.
        var dangling = Path.Combine(layout.Workspace, "dangling");
        if (TryLinkDirectory(dangling, Path.Combine(layout.Root, "gone")))
        {
            Check(OfflineSessionProfile.ProtectionForm(Path.Combine(dangling, "x.txt")) is null, "a path through a dangling link has no resolved form");
            Check(layout.Protected(Path.Combine(dangling, "x.txt")), "a path through a dangling link is protected");
        }
    }

    private static async Task SecurityL12AuthJson()
    {
        var root = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "pisharp-cli-parity", "security-auth-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var agent = Path.Combine(root, "agent"); var auth = Path.Combine(agent, "auth.json");
            var store = new AuthJsonCredentialStore(auth);
            await store.WriteApiKeyAsync("openai", "first", null, CancellationToken.None);
            Check(File.ReadAllText(auth).Contains("\"first\"", StringComparison.Ordinal), "first write");
            if (!OperatingSystem.IsWindows())
            {
                Equal(OwnerAll, File.GetUnixFileMode(agent) & (OwnerAll | UnixFileMode.GroupRead | UnixFileMode.OtherRead | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute), "agent folder 0700");
                Equal(OwnerReadWrite, File.GetUnixFileMode(auth), "new auth.json 0600");
                // A file loosened by hand (or written by an older version) is owner-only again after the next write.
                File.SetUnixFileMode(auth, OwnerReadWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }
            await store.WriteApiKeyAsync("anthropic", "second", null, CancellationToken.None);
            var text = File.ReadAllText(auth);
            Check(text.Contains("\"first\"", StringComparison.Ordinal) && text.Contains("\"second\"", StringComparison.Ordinal), "merged second write");
            if (!OperatingSystem.IsWindows()) Equal(OwnerReadWrite, File.GetUnixFileMode(auth), "rewritten auth.json 0600");
            Names(["auth.json"], Directory.GetFileSystemEntries(agent).Select(entry => Path.GetFileName(entry)).Order(StringComparer.Ordinal), "no temporary file left behind");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static void SecurityL12OwnerOnly()
    {
        var root = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "pisharp-cli-parity", "security-owner-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var agent = Path.Combine(root, "agent");
            var sessions = PiSessions.DefaultSessionDirectory(Path.Combine(root, "project"), agent);
            Check(Directory.Exists(sessions), "session folder created");
            var log = Path.Combine(agent, "pi-debug.log");
            PiOwnerOnly.WriteAllText(log, "one");
            if (!OperatingSystem.IsWindows())
            {
                foreach (var folder in new[] { agent, Path.Combine(agent, "sessions"), sessions })
                    Equal(OwnerAll, File.GetUnixFileMode(folder) & ~(UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit), "folder 0700: " + folder);
                Equal(OwnerReadWrite, File.GetUnixFileMode(log), "pi-debug.log 0600");
                File.SetUnixFileMode(log, OwnerReadWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }
            PiOwnerOnly.WriteAllText(log, "two");
            Equal("two", File.ReadAllText(log), "rewritten");
            if (!OperatingSystem.IsWindows()) Equal(OwnerReadWrite, File.GetUnixFileMode(log), "pi-debug.log tightened on write");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static bool TryLinkDirectory(string link, string target)
    {
        try { Directory.CreateSymbolicLink(link, target); return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        if (!OperatingSystem.IsWindows()) return false;
        // A junction needs no privilege on Windows.
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/J", link, target }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd(); process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(link) || new DirectoryInfo(link).LinkTarget is not null;
    }

    private static string? ShortPath(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var buffer = new char[1024];
        var length = GetShortPathNameW(path, buffer, (uint)buffer.Length);
        return length == 0 || length >= buffer.Length ? null : new string(buffer, 0, (int)length);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string longPath, [Out] char[] shortPath, uint length);
}
