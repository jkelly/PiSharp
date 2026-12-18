// Security review 2026-12-17 (H3, M2): the host's data folder (<data>, %LOCALAPPDATA%\PiSharpDesktop by default) holds the root token, the
// user's script tools (tools\) and MCP servers (mcp.json), their trust state, and settings the host reads at start. A write there became
// command execution (a tools\x.tool.json, an mcp.json server), and a read there gave the agent the token that answers its own approvals. So
// every tool call that reaches the folder asks every time (WebApproval's AskEveryTime, through DeskTools.Policy): in every access mode, Auto
// included, and no allow-list rule, task rule or "Always" covers it; a deny task refuses it at once. Three parts are exempt: the threads' git
// worktrees (strictly below worktrees\, where nothing is the host's), reads of user skills (skills\, with read), and the calling session's
// own plans folder (device\sessions\<id>\plans\, where plan mode writes the plan; another session's, or anything else under device\, asks).
//
// A call reaches the folder when one of its string arguments, at any depth:
// - names it: holds the folder's path (either separator, any case) or "PiSharpDesktop", the default folder's name, as a whole name;
// - resolves into it: a path argument (one whose name says path, file, dir, cwd, url and the like; for read, write and edit only "path"), or
//   a word of a bash or powershell command, resolved as the durable tools resolve paths (@, ~, file:// URLs, relative to the session's
//   working directory, %VAR%, $env:VAR and $VAR expanded), both as written and with links and 8.3 short names followed (on local drives
//   only: a network path is never touched, so checking a call can't reach out to a server). A device path (\\?\X:\, \\.\X:\, \??\X:\) counts
//   as the drive path it names, \\?\UNC\ and \\.\UNC\ as UNC, and an admin share \\<any host>\X$\ (this computer answers on its LAN
//   addresses too; another computer's share then asks as well) as X:\, in path arguments, command words (bash's \\ and \$ escapes undone,
//   and /c/, /mnt/c/, /cygdrive/c/ read as C:\) and any text; any other device path (a volume GUID, GLOBALROOT, a device) counts as
//   reaching the folder. A name that is an 8.3 short name or a wildcard matching a component of the folder's path counts too;
// - for another tool's path argument (not read, write or edit), names a folder that holds the data folder and is below the user's profile
//   folder (AppData, AppData\Local): a recursive search there reaches the data folder; for a command, any folder that holds it (the
//   profile folder, so cd ~ asks, and the drive's root).
// A command is also read as its shell reads it (security review 2026-12-17, round 4): bash's quotes and backslashes, PowerShell's quotes
// and backticks are undone (Pi""SharpDesktop, Pi\SharpDesktop), bash braces are expanded (Pi{Sharp,}Desktop; a few levels, capped),
// ~, $HOME, ${HOME}, %USERPROFILE% and $env:USERPROFILE are the profile folder whatever the environment says, /c/, /mnt/c/,
// /cygdrive/c/ and /proc/cygdrive/c/ are C:\, and a relative word is resolved against the profile folder as well as the session's
// (cd ~ && cat AppData\…).
// write and edit contents, and the other arguments of read, write and edit, are not scanned (a file may mention the folder). Commands can
// build a path in ways no check can follow (variables set earlier, scripts, string concatenation), so for bash and powershell this is a
// best effort: confirming new script tools and MCP servers (SkillsArea, McpHub) is the second fence.
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PiSharp.Desktop.Host;

/// <summary>Whether a tool call reaches the host's data folder.</summary>
internal static partial class DataFolderGuard
{
    /// <summary>The default data folder's name (<c>%LOCALAPPDATA%\PiSharpDesktop</c>).</summary>
    public const string DefaultFolderName = "PiSharpDesktop";

    /// <summary>What the approval card says about such a call.</summary>
    public const string Notice = "This call reaches PiSharp Desktop's data folder, which holds the app's token, script tools and MCP servers, " +
        "so it asks every time, whatever the access mode. \"Always\" is not offered.";

    private const int MaxScannedChars = 1_000_000;
    private const int MaxCandidates = 20_000;
    private const int MaxDepth = 32;

    private static readonly string[] FileTools = ["read", "write", "edit"];
    private static readonly string[] Unscanned = ["ask_user_question", "exit_plan_mode", SkillsArea.ReadSkillTool];

    /// <summary>Whether a call of <paramref name="tool"/> with <paramref name="arguments"/> in <paramref name="sessionId"/> reaches the data
    /// folder. Errors while checking count as reaching it.</summary>
    public static bool Reaches(Desk desk, string sessionId, string tool, JsonObject arguments)
    {
        ArgumentNullException.ThrowIfNull(desk);
        ArgumentNullException.ThrowIfNull(arguments);
        if (Unscanned.Contains(tool, StringComparer.Ordinal)) return false;
        string? cwd, plans;
        try
        {
            var session = desk.Host.Sessions.FirstOrDefault(session => session.Id == sessionId);
            (cwd, plans) = (session?.Cwd, session is null ? null : Path.Join(session.DirectoryPath, "plans"));
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException) { (cwd, plans) = (null, null); }
        return Reaches(desk.Folder.Root, desk.Worktrees.Root, cwd, tool, arguments, plans);
    }

    /// <summary><see cref="Reaches(Desk, string, string, JsonObject)"/> for a data folder <paramref name="dataRoot"/> whose worktrees are in
    /// <paramref name="worktrees"/>, in a session whose working directory is <paramref name="cwd"/> (null when unknown: then a relative path
    /// of read, write or edit counts as reaching the folder) and whose plans folder is <paramref name="plans"/> (exempt; null for none).</summary>
    public static bool Reaches(string dataRoot, string worktrees, string? cwd, string tool, JsonObject arguments, string? plans = null)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        try
        {
            var scan = new Scan(dataRoot, worktrees, cwd, tool, plans);
            if (FileTools.Contains(tool, StringComparer.Ordinal))
                return arguments["path"] is JsonValue value && value.TryGetValue<string>(out var path) && scan.ReachesPath(path, failClosed: true);
            return scan.Node(arguments, key: null, depth: 0);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return true;
        }
    }

    private sealed class Scan
    {
        private readonly string root;
        private readonly string worktrees;
        private readonly string skills;
        private readonly string? plans;
        private readonly string[]? plansParts;
        private readonly string? cwd;
        private readonly string tool;
        private readonly bool shell;
        private readonly bool ancestors;
        private readonly string ancestorFloor;
        private readonly string[] rootParts;
        private readonly Dictionary<string, string?> resolved = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private int scanned;
        private int candidates;

        public Scan(string dataRoot, string worktreesRoot, string? cwd, string tool, string? plansFolder)
        {
            // Long names throughout (a folder given as C:\Users\JOHNDO~1\… is compared with the long paths links and 8.3 names resolve to).
            root = Long(Clean(Path.GetFullPath(dataRoot)));
            worktrees = Long(Clean(Path.GetFullPath(worktreesRoot)));
            skills = Clean(Path.GetFullPath(SkillFiles.UserSkills(root)));
            // The calling session's plans folder (security review 2026-12-17, H3 follow-up: plan mode writes the plan there).
            if (plansFolder is { Length: > 0 } && Path.IsPathFullyQualified(plansFolder))
            {
                plans = Long(Clean(Path.GetFullPath(plansFolder)));
                if (Below(plans, root)) plansParts = Parts(Path.GetRelativePath(root, plans));
            }
            this.cwd = cwd is { Length: > 0 } && Path.IsPathFullyQualified(cwd) ? cwd : null;
            this.tool = tool;
            shell = tool is "bash" or "powershell";
            ancestors = !FileTools.Contains(tool, StringComparer.Ordinal);
            // The folders above the data folder that count: those below the profile folder, else only the data folder's parent.
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            ancestorFloor = home.Length > 0 && Below(root, Clean(Path.GetFullPath(home)))
                ? Clean(Path.GetFullPath(home))
                : Path.GetDirectoryName(Path.GetDirectoryName(root) ?? root) ?? root;
            rootParts = Parts(root);
        }

        /// <summary>A JSON value: its strings are scanned; a path-like key's strings are resolved too.</summary>
        public bool Node(JsonNode? node, string? key, int depth)
        {
            if (depth > MaxDepth) return true;
            switch (node)
            {
                case JsonObject json:
                    foreach (var (name, child) in json)
                        if (Node(child, name, depth + 1)) return true;
                    return false;
                case JsonArray array:
                    foreach (var child in array)
                        if (Node(child, key, depth + 1)) return true;
                    return false;
                case JsonValue value when value.TryGetValue<string>(out var text):
                    if ((scanned += text.Length) > MaxScannedChars) return true;
                    if (Names(text)) return true;
                    if (shell && key == "command") return Command(text);
                    return key is not null && PathKey().IsMatch(key) && ReachesPath(text, failClosed: false);
                default:
                    return false;
            }
        }

        /// <summary>Whether <paramref name="text"/> names the folder: its path, or the default folder's name, as a whole name (not a part of a
        /// longer one), followed by anything but an exempt part (a worktree, or a user skill for read).</summary>
        private bool Names(string text)
        {
            var normal = Normal(text);
            if (Mentions(normal, root, Comparison) || Mentions(normal, DefaultFolderName, StringComparison.OrdinalIgnoreCase)) return true;
            // \\host\C$\… (any host: this computer answers on its LAN addresses) is C:\….
            if (!OperatingSystem.IsWindows() || !text.Contains('$', StringComparison.Ordinal)) return false;
            var shared = AdminShareText().Replace(text, "${drive}:");
            return !ReferenceEquals(shared, text) && !string.Equals(shared, text, StringComparison.Ordinal) && Mentions(Normal(shared), root, Comparison);
        }

        private bool Mentions(string text, string needle, StringComparison comparison)
        {
            for (var at = text.IndexOf(needle, comparison); at >= 0; at = text.IndexOf(needle, at + 1, comparison))
            {
                var end = at + needle.Length;
                // A longer name (PiSharpDesktopOld, MyPiSharpDesktop, PiSharpDesktop.bak) is another folder. A trailing dot or space alone
                // is not: Windows drops it (PiSharpDesktop.\token).
                if (at > 0 && NameChar(text[at - 1])) continue;
                if (end < text.Length && (NameChar(text[end]) && text[end] != '.' ||
                    text[end] == '.' && end + 1 < text.Length && char.IsLetterOrDigit(text[end + 1]))) continue;
                if (!Exempt(text[end..])) return true;
            }
            return false;
        }

        /// <summary>Whether text that follows the folder's path names an exempt part: <c>\worktrees\&lt;name&gt;</c>, for read
        /// <c>\skills\&lt;name&gt;</c>, or something in the session's plans folder, with no <c>..</c> after it.</summary>
        private bool Exempt(string rest)
        {
            if (rest.Length == 0 || !Separators.Contains(rest[0])) return false;
            var parts = rest[1..].Split(Separators);
            if (parts.Length < 2 || parts[1].Trim().Length == 0 || parts.Any(part => part.Trim().Trim('.').Length == 0 && part.Contains('.', StringComparison.Ordinal) ||
                    part.Contains("..", StringComparison.Ordinal)))
                return false;
            if (plansParts is { } own && parts.Length > own.Length && parts[own.Length].Trim().Length > 0 &&
                own.Select((part, index) => string.Equals(parts[index], part, Comparison)).All(same => same))
                return true;
            return string.Equals(parts[0], "worktrees", Comparison) || (tool == "read" && string.Equals(parts[0], "skills", Comparison));
        }

        /// <summary>A shell command: its words, as paths, as written and as the shell reads them.</summary>
        private bool Command(string command)
        {
            foreach (Match word in Word().Matches(command))
                if (PathWord(word.Value)) return true;
            // As the shell reads them: quotes and escapes undone, braces expanded (bash).
            var bash = tool == "bash";
            foreach (var word in ShellWords(command, bash))
                foreach (var variant in bash ? Braces(word) : [word])
                {
                    if (PathWord(variant)) return true;
                    // Git Bash's /c/x, WSL's /mnt/c/x and Cygwin's /cygdrive/c/x (and /proc/cygdrive/c/x) are C:\x.
                    var drive = MountedDrive().Replace(variant, "${drive}:");
                    if (!string.Equals(drive, variant, StringComparison.Ordinal) && PathWord(drive)) return true;
                    // cd ~ (or cd) && cat AppData\Local\…: a relative word may be the profile folder's.
                    if (FromHome(variant)) return true;
                }
            return false;
        }

        /// <summary>One word of a command, and its value after <c>=</c> (<c>--file=../x</c>), as a path.</summary>
        private bool PathWord(string text)
        {
            var equals = text.IndexOf('=', StringComparison.Ordinal);
            if (equals >= 0 && ReachesPath(text[(equals + 1)..], failClosed: false)) return true;
            return ReachesPath(text, failClosed: false);
        }

        /// <summary>Whether the relative command word <paramref name="text"/>, resolved against the profile folder, is in the data folder.</summary>
        private bool FromHome(string text)
        {
            if (text.Length == 0 || text[0] is '~' or '$' or '%' or '@' or '-' || Path.IsPathRooted(text) || Home() is not { Length: > 0 } home) return false;
            if (++candidates > MaxCandidates) return true;
            string full;
            try { full = Clean(TrimComponents(Path.GetFullPath(text, home))); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
            if (Inside(full)) return true;
            return RealPath(full) is { } real && Inside(real);
        }

        /// <summary>Whether <paramref name="text"/>, as a path, reaches the folder. <paramref name="failClosed"/>: a path that can't be
        /// resolved reaches it.</summary>
        public bool ReachesPath(string text, bool failClosed)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (++candidates > MaxCandidates) return true;
            if (Names(text)) return true;
            var expanded = Expand(text);
            if (!ReferenceEquals(expanded, text) && Names(expanded)) return true;
            var full = Resolve(expanded, out var device);
            if (device) return true;
            if (full is null) return failClosed;
            if (Inside(full) || Lookalike(full) || Ancestor(full)) return true;
            var real = RealPath(full);
            return real is null ? failClosed : Inside(real) || Ancestor(real);
        }

        /// <summary>The absolute path of a tool's path text, as the durable tools resolve it; null when it can't be resolved.
        /// <paramref name="device"/>: the text is a device path that names no drive or share (counts as reaching the folder).</summary>
        private string? Resolve(string text, out bool device)
        {
            device = false;
            var path = UnicodeSpaces().Replace(text, " ");
            if (path.StartsWith('@')) path = path[1..];
            if (path == "~") path = Home();
            else if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal)) path = Path.Join(Home(), path[2..]);
            else if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(path, UriKind.Absolute, out var uri) || !uri.IsFile) return null;
                path = uri.LocalPath;
            }
            if (path.Contains('\0', StringComparison.Ordinal)) return null;
            if (Undevice(path) is not { } plain)
            {
                device = true;
                return null;
            }
            path = plain;
            try
            {
                string full;
                if (Path.IsPathFullyQualified(path)) full = Path.GetFullPath(path);
                // Rooted but not fully qualified (\x, C:x) resolves on the working directory's drive, as the tools do.
                else if (cwd is null) return null;
                else full = Path.GetFullPath(path, cwd);
                return Clean(TrimComponents(full));
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }

        /// <summary>Whether <paramref name="full"/> is the folder or below it, outside the exempt parts.</summary>
        private bool Inside(string full)
        {
            if (!SameOrBelow(full, root)) return false;
            if (Below(full, worktrees)) return false;
            if (tool == "read" && Below(full, skills)) return false;
            if (plans is not null && Below(full, plans)) return false;
            return true;
        }

        /// <summary>Whether <paramref name="full"/> holds the folder and is below <see cref="ancestorFloor"/> (for a command or another
        /// tool's path argument: a recursive search of AppData\Local reaches the data folder).</summary>
        private bool Ancestor(string full) => ancestors && Below(root, full) && (shell || Below(full, ancestorFloor));

        /// <summary>Whether <paramref name="full"/> is the folder, below it, or (for <see cref="Ancestor"/>) holds it, when an 8.3 short
        /// name (<c>PISHAR~1</c>) or a wildcard (<c>PiShar*</c>) may stand for a component of the folder's path.</summary>
        private bool Lookalike(string full)
        {
            var parts = Parts(full);
            var count = Math.Min(parts.Length, rootParts.Length);
            var stand = false;
            for (var index = 0; index < count; index++)
            {
                var (part, name) = (parts[index], rootParts[index]);
                if (string.Equals(part, name, Comparison)) continue;
                if (ShortName().Match(part) is { Success: true } shortName &&
                    name.Replace(" ", "", StringComparison.Ordinal).Replace(".", "", StringComparison.Ordinal).StartsWith(shortName.Groups["stem"].Value, StringComparison.OrdinalIgnoreCase))
                    stand = true;
                else if (part.IndexOfAny(['*', '?']) >= 0 && FileSystemName.MatchesSimpleExpression(part, name, ignoreCase: OperatingSystem.IsWindows()))
                    stand = true;
                else return false;
            }
            if (!stand) return false;
            if (parts.Length >= rootParts.Length) return true;
            // A shorter path stands for a folder above the data folder.
            var above = string.Join(Path.DirectorySeparatorChar, rootParts[..parts.Length]);
            if (OperatingSystem.IsWindows() && above.EndsWith(':')) above += Path.DirectorySeparatorChar;
            else if (!OperatingSystem.IsWindows()) above = "/" + above;
            return Ancestor(Clean(above));
        }

        /// <summary><paramref name="full"/> with every link on the way followed (the part that does not exist yet kept as written); null when
        /// a link can't be followed. Only local drives are looked at: a network path is returned as written, never touched. Folders already
        /// resolved in this scan are reused.</summary>
        private string? RealPath(string full)
        {
            var current = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(current) || !Local(current)) return full;
            var parts = full[current.Length..].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            var written = current;
            for (var index = 0; index < parts.Length; index++)
            {
                written = Path.Join(written, parts[index]);
                if (resolved.TryGetValue(written, out var known))
                {
                    if (known is null) return Clean(Path.Join([current, .. parts[index..]]));
                    current = known;
                    continue;
                }
                string? next = Path.Join(current, parts[index]);
                FileSystemInfo? info = Directory.Exists(next) ? new DirectoryInfo(next) : File.Exists(next) ? new FileInfo(next) : null;
                if (info is null)
                {
                    resolved[written] = null;
                    return Clean(Path.Join([current, .. parts[index..]]));
                }
                // An 8.3 short name (PISHAR~1) as the long name it stands for: whatever the short name looks like (Windows makes hashed ones,
                // PI3F2A~1, once a folder holds several alike).
                if (parts[index].Contains('~', StringComparison.Ordinal) && LongName(next) is { } longName)
                {
                    next = longName;
                    info = info is DirectoryInfo ? new DirectoryInfo(next) : new FileInfo(next);
                }
                if (info.LinkTarget is not null)
                {
                    try { next = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName; }
                    catch (IOException) { return null; }
                    if (next is null) return null;
                    var target = Path.GetPathRoot(next);
                    if (string.IsNullOrEmpty(target) || !Local(target)) return Clean(Path.Join([next, .. parts[(index + 1)..]]));
                }
                resolved[written] = next;
                current = next;
            }
            return Clean(current);
        }

        private static string Home() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        /// <summary><paramref name="full"/> with the 8.3 short names of its existing part made long (local drives only); as it is otherwise.</summary>
        private static string Long(string full)
        {
            if (!OperatingSystem.IsWindows() || !full.Contains('~', StringComparison.Ordinal) || Path.GetPathRoot(full) is not { Length: > 0 } pathRoot ||
                !Local(pathRoot))
                return full;
            var existing = full;
            var rest = new Stack<string>();
            while (!Path.Exists(existing))
            {
                rest.Push(Path.GetFileName(existing));
                if (Path.GetDirectoryName(existing) is not { Length: > 0 } parent) return full;
                existing = parent;
            }
            return LongName(existing) is { } longName ? Clean(Path.Join([longName, .. rest])) : full;
        }

        /// <summary>The long form of the existing local path <paramref name="path"/>; null when Windows can't give it.</summary>
        private static string? LongName(string path)
        {
            if (!OperatingSystem.IsWindows()) return null;
            var buffer = new char[512];
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var length = GetLongPathName(path, buffer, (uint)buffer.Length);
                if (length == 0) return null;
                if (length < buffer.Length) return new string(buffer, 0, (int)length);
                buffer = new char[length + 1];
            }
            return null;
        }

        /// <summary>Whether a path root is a local drive (not a share, a device path or a network drive).</summary>
        private static bool Local(string pathRoot)
        {
            if (!OperatingSystem.IsWindows()) return pathRoot == "/";
            if (pathRoot.StartsWith(@"\\", StringComparison.Ordinal) || pathRoot.StartsWith("//", StringComparison.Ordinal)) return false;
            try { return new DriveInfo(pathRoot).DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram; }
            catch (ArgumentException) { return false; }
        }
    }

    // ─── Text ───────────────────────────────────────────────────────────────

    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    private static bool NameChar(char c) => char.IsLetterOrDigit(c) || c is '.' or '-' or '_';

    /// <summary>A full path without a trailing separator.</summary>
    private static string Clean(string full) => Path.TrimEndingDirectorySeparator(full);

    /// <summary>On Windows, each component of <paramref name="full"/> without its trailing dots and spaces (Windows drops them, so
    /// <c>PiSharpDesktop.\token</c> is the token); other paths, and <c>\\?\</c> paths, as they are.</summary>
    private static string TrimComponents(string full)
    {
        if (!OperatingSystem.IsWindows() || full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        var pathRoot = Path.GetPathRoot(full) ?? "";
        var parts = full[pathRoot.Length..].Split(Separators);
        for (var i = 0; i < parts.Length; i++)
            if (parts[i] is not ("." or "..")) parts[i] = parts[i].TrimEnd('.', ' ');
        return pathRoot + string.Join(Path.DirectorySeparatorChar, parts);
    }

    /// <summary>
    /// On Windows, a device path as the plain path it names (security review 2026-12-17, H3 follow-up: the durable tools open
    /// <c>\\?\C:\…\PISHAR~1\token</c> as written): <c>\\?\X:\</c>, <c>\\.\X:\</c> and <c>\??\X:\</c> as <c>X:\</c>; <c>\\?\UNC\</c> and
    /// <c>\\.\UNC\</c> as <c>\\</c>; an admin share (<c>\\host\C$\</c>, whatever the host) as the drive.
    /// Other text as it is. Null for any other device path (a volume GUID, GLOBALROOT, a device, a pipe): the caller counts it as reaching
    /// the folder.
    /// </summary>
    private static string? Undevice(string path)
    {
        if (!OperatingSystem.IsWindows() || path.Length < 2) return path;
        for (var round = 0; round < 4; round++)
        {
            var slashed = path.Replace('/', '\\');
            if (slashed.Length >= 4 && (slashed.StartsWith(@"\\?\", StringComparison.Ordinal) || slashed.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                    path.StartsWith(@"\??\", StringComparison.Ordinal)))
            {
                var rest = slashed[4..];
                if (rest.Length >= 2 && char.IsAsciiLetter(rest[0]) && rest[1] == ':' && (rest.Length == 2 || rest[2] == '\\'))
                    return rest.Length == 2 ? rest + "\\" : rest;
                if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
                {
                    path = @"\\" + rest[4..];
                    continue;
                }
                return null;
            }
            // An admin share, whatever the host (security review 2026-12-17: this computer also answers on its LAN addresses, so a host
            // list can't tell its own shares from another computer's; another computer's C$ asks too).
            if (slashed.StartsWith(@"\\", StringComparison.Ordinal) &&
                AdminShare().Match(@"\\" + RepeatedSeparators().Replace(slashed.TrimStart('\\'), @"\")) is { Success: true } share)
                return share.Groups["drive"].Value + @":\" + share.Groups["rest"].Value;
            return path;
        }
        return null;
    }


    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetLongPathNameW")]
    private static extern uint GetLongPathName(string shortPath, char[] longPath, uint length);

    /// <summary>Text with one kind of separator and no repeated ones, to compare against a path.</summary>
    private static string Normal(string text)
    {
        if (OperatingSystem.IsWindows()) text = text.Replace('/', '\\');
        return RepeatedSeparators().Replace(text, Path.DirectorySeparatorChar.ToString());
    }

    private static string[] Parts(string full) => full.Split(Separators, StringSplitOptions.RemoveEmptyEntries);

    private static bool SameOrBelow(string path, string folder) =>
        string.Equals(path, folder, Comparison) || Below(path, folder);

    private static bool Below(string path, string folder)
    {
        folder = Clean(folder);
        if (folder.Length > 0 && Separators.Contains(folder[^1])) return path.Length > folder.Length && path.StartsWith(folder, Comparison);
        return path.Length > folder.Length + 1 && path.StartsWith(folder, Comparison) && Separators.Contains(path[folder.Length]);
    }

    /// <summary><c>%VAR%</c>, <c>$env:VAR</c>, <c>${VAR}</c> and <c>$VAR</c> replaced with the variables this process has; the same
    /// instance when there is none.</summary>
    private static string Expand(string text)
    {
        if (text.IndexOfAny(['%', '$']) < 0) return text;
        var builder = new StringBuilder(text.Length);
        var last = 0;
        foreach (Match match in Variable().Matches(text))
        {
            var name = match.Groups["a"].Success ? match.Groups["a"].Value : match.Groups["b"].Success ? match.Groups["b"].Value
                : match.Groups["c"].Success ? match.Groups["c"].Value : match.Groups["d"].Value;
            // HOME and USERPROFILE are the profile folder, whatever this process's environment says (Git Bash sets HOME; the host may not).
            var value = name.Equals("HOME", StringComparison.OrdinalIgnoreCase) || name.Equals("USERPROFILE", StringComparison.OrdinalIgnoreCase)
                ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } profile ? profile : null
                : Environment.GetEnvironmentVariable(name);
            if (value is null) continue;
            builder.Append(text, last, match.Index - last).Append(value);
            last = match.Index + match.Length;
        }
        if (last == 0) return text;
        return builder.Append(text, last, text.Length - last).ToString();
    }

    /// <summary>The most words of one command <see cref="ShellWords"/> reads, and the most a word's braces expand to.</summary>
    private const int MaxShellWords = 2000;
    private const int MaxBraceWords = 64;

    /// <summary>A command's words as its shell reads them. bash: single quotes literal, double quotes with <c>\\</c>, <c>\$</c>, <c>\"</c>
    /// and <c>\`</c> undone, a backslash outside quotes dropped (its character kept). PowerShell: the same with the backtick as the escape
    /// character, and <c>,</c>, <c>{</c>, <c>}</c> also separating. Words end at white space and <c>; | &amp; &lt; &gt; ( )</c> (and a
    /// backtick, for bash) outside quotes.</summary>
    private static List<string> ShellWords(string command, bool bash)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        var any = false;
        var escape = bash ? '\\' : '`';
        for (var i = 0; i < command.Length && words.Count < MaxShellWords; i++)
        {
            var c = command[i];
            if (c == '\'')
            {
                var end = command.IndexOf('\'', i + 1);
                if (end < 0) end = command.Length;
                word.Append(command, i + 1, end - i - 1);
                any = true;
                i = end;
            }
            else if (c == '"')
            {
                any = true;
                for (i++; i < command.Length && command[i] != '"'; i++)
                {
                    if (command[i] == escape && i + 1 < command.Length && (!bash || command[i + 1] is '\\' or '$' or '"' or '`' or '\n'))
                    {
                        i++;
                        if (command[i] != '\n') word.Append(command[i]);
                        continue;
                    }
                    word.Append(command[i]);
                }
            }
            else if (c == escape && i + 1 < command.Length)
            {
                i++;
                if (command[i] != '\n') word.Append(command[i]);
                any = true;
            }
            else if (char.IsWhiteSpace(c) || c is ';' or '|' or '&' or '<' or '>' or '(' or ')' || bash && c == '`' || !bash && c is ',' or '{' or '}')
            {
                if (word.Length > 0 || any) words.Add(word.ToString());
                word.Clear();
                any = false;
            }
            else word.Append(c);
        }
        if (word.Length > 0 || any) words.Add(word.ToString());
        return words;
    }

    /// <summary>bash brace expansion of <paramref name="word"/> (<c>Pi{Sharp,}Desktop</c>): up to three groups, at most
    /// <see cref="MaxBraceWords"/> words; the word itself when it has none.</summary>
    private static List<string> Braces(string word)
    {
        var words = new List<string> { word };
        for (var round = 0; round < 3; round++)
        {
            var next = new List<string>();
            var expanded = false;
            foreach (var item in words)
            {
                if (BraceGroup(item) is not { } group)
                {
                    next.Add(item);
                    continue;
                }
                expanded = true;
                foreach (var alternative in group.Alternatives)
                {
                    next.Add(item[..group.Open] + alternative + item[(group.Close + 1)..]);
                    if (next.Count >= MaxBraceWords) return next;
                }
            }
            words = next;
            if (!expanded) break;
        }
        return words;
    }

    /// <summary>The first <c>{a,b}</c> group of <paramref name="word"/> with a comma at its own level; null when there is none.</summary>
    private static (int Open, int Close, List<string> Alternatives)? BraceGroup(string word)
    {
        for (var open = word.IndexOf('{', StringComparison.Ordinal); open >= 0; open = word.IndexOf('{', open + 1))
        {
            var depth = 0;
            var start = open + 1;
            var alternatives = new List<string>();
            for (var i = open; i < word.Length; i++)
            {
                if (word[i] == '{') depth++;
                else if (word[i] == '}' && --depth == 0)
                {
                    if (alternatives.Count == 0) break;
                    alternatives.Add(word[start..i]);
                    return (open, i, alternatives);
                }
                else if (word[i] == ',' && depth == 1)
                {
                    alternatives.Add(word[start..i]);
                    start = i + 1;
                }
            }
        }
        return null;
    }

    /// <summary>The words of a command: runs without white space, quotes or shell punctuation.</summary>
    [GeneratedRegex("""[^\s;|&<>()'"`,{}]+""", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    [GeneratedRegex("""%(?<a>[A-Za-z_][A-Za-z0-9_()]*)%|\$env:(?<b>[A-Za-z_][A-Za-z0-9_]*)|\$\{(?<c>[A-Za-z_][A-Za-z0-9_]*)\}|\$(?<d>[A-Za-z_][A-Za-z0-9_]*)""",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Variable();

    /// <summary>Argument names whose values are paths or locations.</summary>
    [GeneratedRegex("(path|file|dir|folder|cwd|root|target|dest|source|src|output|uri|url|location)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PathKey();

    [GeneratedRegex(@"^(?<stem>[^~]{1,6})~[0-9]+(\.[^.]{0,3})?$", RegexOptions.CultureInvariant)]
    private static partial Regex ShortName();

    [GeneratedRegex(@"[\\/]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex RepeatedSeparators();

    /// <summary><c>\\host\X$</c> or <c>\\host\X$\rest</c>.</summary>
    [GeneratedRegex(@"^\\\\(?<host>[^\\]+)\\(?<drive>[A-Za-z])\$(\\(?<rest>.*))?$", RegexOptions.CultureInvariant)]
    private static partial Regex AdminShare();

    /// <summary>An admin share in any text (<c>\\host\C$</c>, <c>//host/C$</c>, <c>\\?\UNC\host\C$</c>, bash's <c>\\\\host\\C\$</c>), to read
    /// as <c>C:</c>.</summary>
    [GeneratedRegex(@"[\\/]{2,}(?:[?.][\\/]+UNC[\\/]+)?[^\\/\s'""`|;&<>()]+[\\/]+(?<drive>[A-Za-z])\\?\$(?=[\\/'""`\s]|$)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex AdminShareText();

    /// <summary>A drive as Git Bash, WSL and Cygwin mount it: <c>/c/</c>, <c>/mnt/c/</c>, <c>/cygdrive/c/</c>, <c>/proc/cygdrive/c/</c>.</summary>
    [GeneratedRegex(@"^/(?:mnt/|cygdrive/|proc/cygdrive/)?(?<drive>[A-Za-z])(?=/|$)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex MountedDrive();

    [GeneratedRegex("[\u00A0\u2000-\u200A\u202F\u205F\u3000]", RegexOptions.CultureInvariant)]
    private static partial Regex UnicodeSpaces();
}
