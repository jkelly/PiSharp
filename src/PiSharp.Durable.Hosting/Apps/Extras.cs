// PiSharp-only (decision 0008): the optional extensions durable-pi's Extend tab offers (apps/dpi-backend/src/addons.ts, MIT), off by default
// and switched per agent. system-prompts adds checked prompt files to the system prompt; command-guard checks every bash and powershell
// command before it runs and stops common destructive ones. It is a guard against accidents, not a security boundary: a command can be
// written so that no rule sees it (a script file, an encoded command, a variable), so it never replaces approvals or a sandbox. durable-pi's guard asks a third-party API (Jev) and runs the command when it cannot
// reach it; this one applies offline rules, then an optional judge the host supplies, and fails open or closed as the host chooses. Each
// verdict is a durable memo of the call, so a restart never judges twice.
using System.Text.RegularExpressions;
using PiSharp.Durable.Chord;

namespace PiSharp.Durable.Hosting;

/// <summary>One prompt file of the <c>system-prompts</c> extension.</summary>
/// <param name="Id">Its file name, for example <c>release-voice.md</c>.</param>
/// <param name="Description">Its first line, without a leading <c>#</c>.</param>
/// <param name="Text">The whole file.</param>
public sealed record PromptFile(string Id, string Description, string Text);

/// <summary>The <c>system-prompts</c> extension: per agent, a checklist of the device's prompt files.</summary>
public static partial class SystemPrompts
{
    /// <summary>The extension name.</summary>
    public const string ExtensionName = "system-prompts";

    /// <summary>The agent's checklist: <c>{enabled: [ids]}</c>; a fork starts with its parent's current list.</summary>
    public static ConversationDocToken ChecklistDoc { get; } = Documents.DefineConversationDoc("pisharp.system-prompts", 1, DocumentFork.Current,
        () => JsonObjectValue.Empty, checkpointWhen: (_, _, _) => false);

    /// <summary>The prompt files of <paramref name="directory"/> (<c>*.md</c>, by name); none when it does not exist.</summary>
    public static IReadOnlyList<PromptFile> Load(string? directory)
    {
        if (directory is null || !Directory.Exists(directory)) return [];
        return [.. Directory.EnumerateFiles(directory, "*.md").OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase).Select(path =>
        {
            var text = File.ReadAllText(path);
            var first = text.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? "";
            return new PromptFile(Path.GetFileName(path), first.TrimStart('#', ' '), text);
        })];
    }

    /// <summary>The checked prompt IDs of a checklist value; <paramref name="defaults"/> when the agent never changed it.</summary>
    public static IReadOnlyList<string> Enabled(JsonObjectValue? checklist, IReadOnlyList<string> defaults) =>
        checklist is not null && checklist.TryGetValue("enabled", out var value) && value is JsonArrayValue ids
            ? [.. ids.OfType<JsonStringValue>().Select(id => id.Value)]
            : defaults;

    internal static Extension Create(string? directory, IReadOnlyList<string> defaults) => Define.Extension(new Extension
    {
        Name = ExtensionName,
        Sections =
        [
            Define.Section("system_prompts", async (input, context) =>
            {
                var checklist = await input.Read.SnapshotAsync(ChecklistDoc, input.ConversationId, context).ConfigureAwait(false);
                var enabled = Enabled(checklist, defaults);
                var prompts = Load(directory).Where(prompt => enabled.Contains(prompt.Id)).Select(prompt => prompt.Text.Trim()).ToList();
                return prompts.Count == 0 ? null : string.Join("\n\n", prompts);
            }),
        ],
    });
}

/// <summary>A command guard's judgement of one command.</summary>
/// <param name="Block">Whether the command must not run.</param>
/// <param name="Reason">Why, for the agent.</param>
public sealed record CommandVerdict(bool Block, string Reason);

/// <summary>The <c>command-guard</c> extension.</summary>
public static partial class CommandGuard
{
    /// <summary>The extension name.</summary>
    public const string ExtensionName = "command-guard";

    private const string Memo = "command-guard";

    private static readonly (Regex Pattern, string Reason)[] Rules =
    [
        (WindowsRecursiveDelete(), "recursive delete"),
        (FileSystemFormat(), "formats a disk"),
        (RawDiskWrite(), "writes a raw disk"),
        (Shutdown(), "shuts the machine down"),
        (ForkBomb(), "fork bomb"),
        (WorldWritable(), "makes everything world-writable"),
    ];

    /// <summary>The delete commands: Unix <c>rm</c>, and PowerShell's <c>Remove-Item</c> and its aliases.</summary>
    private static readonly HashSet<string> DeleteCommands = new(StringComparer.Ordinal) { "rm", "remove-item", "ri", "del", "erase", "rd", "rmdir" };

    /// <summary>The offline rules: recursive forced deletes, force pushes, hard resets, <c>git clean</c>, formatting or writing disks,
    /// shutdowns, fork bombs and recursive <c>chmod 777</c>. Null when no rule matches. A guard against accidents, not a security boundary.</summary>
    public static CommandVerdict? Offline(string command)
    {
        ArgumentNullException.ThrowIfNull(command);
        foreach (var (pattern, reason) in Rules)
            if (pattern.IsMatch(command)) return Blocked(reason, command);
        // Security review 2026-12-17 (L6): the delete and git rules read the command's words, case-insensitively, so flag spellings
        // (rm -Rf, rm -r -f, rm --recursive --force, Remove-Item -r -fo, -Recurse:$true) and force-push forms (+ref, --force-with-lease=…,
        // -f in a cluster such as -fu, git -C dir push) are all caught.
        foreach (var words in SimpleCommands(command))
        {
            for (var index = 0; index < words.Count; index++)
            {
                var rest = words.Skip(index + 1).ToList();
                if (DeleteCommands.Contains(ProgramName(words[index])) && rest.Any(Recursive) && rest.Any(Force))
                    return Blocked("recursive forced delete", command);
                if (ProgramName(words[index]) != "git" || GitSubcommand(rest) is not var (subcommand, arguments)) continue;
                if (subcommand == "push" && arguments.Any(ForcePushArgument)) return Blocked("force push", command);
                if (subcommand == "reset" && arguments.Contains("--hard")) return Blocked("hard reset discards work", command);
                if (subcommand == "clean" && arguments.Any(argument => argument == "--force" || ShortCluster(argument) is { } letters && letters.IndexOfAny(['f', 'd', 'x']) >= 0))
                    return Blocked("deletes untracked files", command);
            }
        }
        return null;
    }

    private static CommandVerdict Blocked(string reason, string command) => new(true, $"Blocked by the command guard ({reason}): {command}");

    /// <summary>The simple commands of <paramref name="command"/> (split at <c>; &amp; | ( ) { }</c>, backticks and line breaks), each as
    /// lower-case words without quotes.</summary>
    private static IEnumerable<List<string>> SimpleCommands(string command) =>
        CommandSeparators().Split(command).Select(part => part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.Replace("\"", "", StringComparison.Ordinal).Replace("'", "", StringComparison.Ordinal).ToLowerInvariant())
            .Where(word => word.Length > 0).ToList());

    /// <summary>A word as a program name: <c>\rm</c>, <c>/bin/rm</c> and <c>rm.exe</c> are <c>rm</c>.</summary>
    private static string ProgramName(string word)
    {
        var name = word.TrimStart('\\');
        name = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
        return name.EndsWith(".exe", StringComparison.Ordinal) ? name[..^4] : name;
    }

    /// <summary>Git's subcommand after its global options (<c>-C dir</c>, <c>-c name=value</c>, <c>--git-dir=…</c>), and its arguments.</summary>
    private static (string Subcommand, List<string> Arguments)? GitSubcommand(List<string> words)
    {
        for (var index = 0; index < words.Count; index++)
        {
            var word = words[index];
            if (word is "-c" or "--git-dir" or "--work-tree" or "--namespace" or "--exec-path" or "--config-env") index++; // -C and -c take a value
            else if (!word.StartsWith('-')) return (word, words.Skip(index + 1).ToList());
        }
        return null;
    }

    /// <summary>A <c>git push</c> argument that forces: <c>--force</c>, <c>--force-with-lease[=…]</c>, <c>--force-if-includes</c>,
    /// <c>-f</c> alone or in a cluster such as <c>-fu</c>, <c>--mirror</c>, or a refspec starting with <c>+</c>.</summary>
    private static bool ForcePushArgument(string argument) =>
        argument is "--force" or "--mirror" || argument.StartsWith("--force-with-lease", StringComparison.Ordinal) ||
        argument.StartsWith("--force-if-includes", StringComparison.Ordinal) || argument.StartsWith('+') ||
        ShortCluster(argument) is { } letters && letters.Contains('f', StringComparison.Ordinal);

    /// <summary>A recursive delete flag: <c>-r</c>, <c>-R</c>, <c>--recursive</c>, a cluster with <c>r</c> such as <c>-rf</c>, or PowerShell's
    /// <c>-Recurse</c> or a prefix of it (<c>-rec</c>), also as <c>-Recurse:$true</c>.</summary>
    private static bool Recursive(string word) =>
        word == "--recursive" || PowerShellSwitch(word, "recurse") ||
        PowerShellParameter(word) is null && ShortCluster(word) is { } letters && letters.Contains('r', StringComparison.Ordinal);

    /// <summary>A forced delete flag: <c>-f</c>, <c>--force</c>, a cluster with <c>f</c> such as <c>-rf</c>, or PowerShell's <c>-Force</c>
    /// or a prefix of it (<c>-fo</c>), also as <c>-Force:$true</c>.</summary>
    private static bool Force(string word) =>
        word == "--force" || PowerShellSwitch(word, "force") ||
        PowerShellParameter(word) is null && ShortCluster(word) is { } letters && letters.Contains('f', StringComparison.Ordinal);

    /// <summary>Whether <paramref name="word"/> sets PowerShell switch <paramref name="name"/> (lower case) or a prefix of it, not to
    /// <c>$false</c>.</summary>
    private static bool PowerShellSwitch(string word, string name) =>
        PowerShellParameter(word) is { } parameter && name.StartsWith(parameter.Name, StringComparison.Ordinal) &&
        parameter.Value is not ("$false" or "0");

    /// <summary>A PowerShell switch that matters here (<c>-recurse</c>, <c>-force</c> or a prefix of either, such as <c>-r</c> or <c>-fo</c>),
    /// with its <c>:value</c> if any; else null, so <c>-rf</c> stays a Unix cluster.</summary>
    private static (string Name, string? Value)? PowerShellParameter(string word)
    {
        if (word.Length < 2 || word[0] != '-' || word[1] == '-') return null;
        var colon = word.IndexOf(':', StringComparison.Ordinal);
        var name = colon < 0 ? word[1..] : word[1..colon];
        return name.Length >= 1 && ("recurse".StartsWith(name, StringComparison.Ordinal) || "force".StartsWith(name, StringComparison.Ordinal))
            ? (name, colon < 0 ? null : word[(colon + 1)..])
            : null;
    }

    /// <summary>The letters of a short option cluster (<c>-rf</c> is <c>rf</c>), or null for anything else.</summary>
    private static string? ShortCluster(string word) =>
        word.Length >= 2 && word[0] == '-' && word[1] != '-' && word.Skip(1).All(char.IsAsciiLetter) ? word[1..] : null;

    internal static Extension Create(Func<string, CancellationToken, Task<CommandVerdict?>>? judge, bool failOpen) => Define.Extension(new Extension
    {
        Name = ExtensionName,
        Hooks =
        [
            Define.Hook(HarnessTasks.ToolTask, new ToolHooks
            {
                BeforeTool = async (call, api, context) =>
                {
                    // Security review 2026-12-17 (L6): tool names compare case-insensitively (Bash, PowerShell).
                    if (!(call.TryGetValue("name", out var name) && name is JsonStringValue { Value: var tool } &&
                        (tool.Equals("bash", StringComparison.OrdinalIgnoreCase) || tool.Equals("powershell", StringComparison.OrdinalIgnoreCase)))) return null;
                    var command = call.TryGetValue("arguments", out var arguments) && arguments is JsonObjectValue args &&
                        args.TryGetValue("command", out var text) && text is JsonStringValue value ? value.Value : null;
                    if (command is null) return null;
                    var verdict = await api.MemoAsync(Memo, context).ConfigureAwait(false) as JsonObjectValue;
                    if (verdict is null)
                    {
                        var judged = Offline(command);
                        if (judged is null && judge is not null)
                        {
                            try { judged = await judge(command, context.CancellationToken).ConfigureAwait(false); }
                            catch (Exception error) when (error is not OperationCanceledException)
                            {
                                judged = failOpen ? null : new CommandVerdict(true, $"Blocked: the command guard could not judge the command ({error.Message}).");
                            }
                        }
                        judged ??= new CommandVerdict(false, "allowed");
                        verdict = (JsonObjectValue)await api.MemoAsync(Memo, JsonValue.Object([new("block", judged.Block), new("reason", judged.Reason)]), context)
                            .ConfigureAwait(false);
                    }
                    return verdict.TryGetValue("block", out var block) && block is JsonBooleanValue { Value: true } &&
                        verdict.TryGetValue("reason", out var reason) && reason is JsonStringValue because
                        ? new BeforeToolDecision(Block: because.Value)
                        : null;
                },
            }),
        ],
    });

    [GeneratedRegex(@"[;&|(){}`\r\n]")]
    private static partial Regex CommandSeparators();

    [GeneratedRegex(@"\b(rd|rmdir|del|erase)\b\s+(/[a-z]\s+)*/s\b", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsRecursiveDelete();

    [GeneratedRegex(@"\b(mkfs(\.\w+)?|format\s+[a-z]:|Format-Volume)\b", RegexOptions.IgnoreCase)]
    private static partial Regex FileSystemFormat();

    [GeneratedRegex(@"\bdd\b.*\bof=/dev/|>\s*/dev/(sd|nvme|disk)", RegexOptions.IgnoreCase)]
    private static partial Regex RawDiskWrite();

    [GeneratedRegex(@"(^|[;&|(]\s*)(sudo\s+)?(shutdown|reboot|poweroff|halt)\b|\b(Stop-Computer|Restart-Computer)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Shutdown();

    [GeneratedRegex(@":\(\)\s*\{\s*:\s*\|\s*:\s*&\s*\}\s*;\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex ForkBomb();

    [GeneratedRegex(@"\bchmod\s+(-R\s+)?777\s+/(\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex WorldWritable();
}
