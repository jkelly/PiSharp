// Decision 0020 (docs/desktop-host-api.md, section 5.4): what a skills folder and a tools folder hold. A skill is a folder with a SKILL.md
// that starts with front matter (name, description); a script tool is a <name>.tool.json file. Reading them never runs anything. PiSharp's
// own SKILL.md loader lives in PiSharp.CodingAgent, which the host does not reference, so the front matter reader here is a small one: the
// "key: value" lines skills use, quoted values and block scalars (| and >).
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PiSharp.Desktop.Host;

/// <summary>A discovered skill.</summary>
internal sealed record SkillInfo(string Name, string Description, string Scope, string Path, string Folder);

/// <summary>What a valid <c>*.tool.json</c> says.</summary>
internal sealed record ScriptSpec(string Description, PiSharp.Durable.Chord.JsonObjectValue Parameters, string Command, IReadOnlyList<string> Args,
    string Cwd, int TimeoutSeconds, string Effect);

/// <summary>A discovered script tool: valid (<see cref="Spec"/>) or not (<see cref="Error"/>).</summary>
internal sealed record ScriptToolInfo(string Name, string Description, string Scope, string Path, string Effect, string Hash, ScriptSpec? Spec, string? Error)
{
    /// <summary>The name the model sees.</summary>
    public string ToolName => SkillFiles.ToolPrefix + Name;

    /// <summary>For a project tool, the project's folder: <see cref="Hash"/> covers the project files its command line names too.</summary>
    public string? ProjectRoot { get; init; }
}

/// <summary>Reads skills folders and tools folders.</summary>
internal static partial class SkillFiles
{
    public const string ToolPrefix = "script__";
    public const string UserScope = "user";
    public const string ProjectScope = "project";
    private const int MaxSkillBytes = 256 * 1024;
    private const int MaxToolBytes = 256 * 1024;

    /// <summary>The user's skills folder.</summary>
    public static string UserSkills(string dataRoot) => System.IO.Path.Join(dataRoot, "skills");

    /// <summary>The user's tools folder.</summary>
    public static string UserTools(string dataRoot) => System.IO.Path.Join(dataRoot, "tools");

    /// <summary>A project's skills folders, in precedence order.</summary>
    public static string[] ProjectSkills(string project) =>
        [System.IO.Path.Join(project, ".pisharp", "skills"), System.IO.Path.Join(project, ".claude", "skills")];

    /// <summary>A project's tools folder.</summary>
    public static string ProjectTools(string project) => System.IO.Path.Join(project, ".pisharp", "tools");

    // ─── Skills ─────────────────────────────────────────────────────────────

    /// <summary>The skills of <paramref name="folders"/> (each <c>&lt;folder&gt;\&lt;name&gt;\SKILL.md</c>); the first folder wins a name. A
    /// SKILL.md without front matter or without a description is skipped and reported to <paramref name="skipped"/>.</summary>
    public static List<SkillInfo> Skills(IEnumerable<string> folders, string scope, Action<string, string>? skipped = null)
    {
        var found = new List<SkillInfo>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders)
        {
            if (!Directory.Exists(folder)) continue;
            IEnumerable<string> directories;
            try { directories = Directory.EnumerateDirectories(folder).Order(StringComparer.OrdinalIgnoreCase).ToList(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            foreach (var directory in directories)
            {
                var file = System.IO.Path.Join(directory, "SKILL.md");
                if (!File.Exists(file)) continue;
                string text;
                try { text = ReadCapped(file, MaxSkillBytes); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    skipped?.Invoke(file, error.Message);
                    continue;
                }
                if (ParseFrontMatter(text) is not { } parsed)
                {
                    skipped?.Invoke(file, "SKILL.md does not start with front matter (---).");
                    continue;
                }
                var name = parsed.Fields.GetValueOrDefault("name")?.Trim() is { Length: > 0 } given ? given : System.IO.Path.GetFileName(directory);
                var description = parsed.Fields.GetValueOrDefault("description")?.Trim() ?? "";
                if (description.Length == 0)
                {
                    skipped?.Invoke(file, "SKILL.md's front matter has no description.");
                    continue;
                }
                if (!names.Add(name)) continue;
                found.Add(new SkillInfo(name, OneLine(description), scope, System.IO.Path.GetFullPath(file), System.IO.Path.GetFullPath(directory)));
            }
        }
        return found;
    }

    /// <summary>What <c>read_skill</c> answers: the body of the skill's SKILL.md and the other files of its folder.</summary>
    public static string ReadSkill(SkillInfo skill)
    {
        var text = ReadCapped(skill.Path, MaxSkillBytes);
        var body = ParseFrontMatter(text)?.Body ?? text;
        var output = new StringBuilder();
        output.Append("Skill: ").Append(skill.Name).Append('\n');
        output.Append("Folder: ").Append(skill.Folder).Append("\n\n");
        output.Append(body.Trim()).Append('\n');
        var files = OtherFiles(skill.Folder, 200, out var more);
        if (files.Count > 0)
        {
            output.Append("\nOther files in the skill's folder (paths relative to it; read them when the skill says to):\n");
            foreach (var file in files) output.Append("- ").Append(file).Append('\n');
            if (more) output.Append("- … (more files not listed)\n");
        }
        return output.ToString();
    }

    private static List<string> OtherFiles(string folder, int limit, out bool more)
    {
        more = false;
        var list = new List<string>();
        var pending = new Stack<string>([folder]);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(directory).Order(StringComparer.OrdinalIgnoreCase))
                {
                    var relative = System.IO.Path.GetRelativePath(folder, file);
                    if (relative.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase)) continue;
                    if (list.Count >= limit)
                    {
                        more = true;
                        return list;
                    }
                    list.Add(relative);
                }
                foreach (var child in Directory.EnumerateDirectories(directory).OrderDescending(StringComparer.OrdinalIgnoreCase))
                    if (!System.IO.Path.GetFileName(child).StartsWith('.')) pending.Push(child);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Unreadable: skipped. */ }
        }
        return list;
    }

    /// <summary>The front matter's fields and the body after it; null without front matter.</summary>
    public static (Dictionary<string, string> Fields, string Body)? ParseFrontMatter(string text)
    {
        if (text.StartsWith('﻿')) text = text[1..];
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length == 0 || lines[0].TrimEnd() != "---") return null;
        var end = -1;
        for (var index = 1; index < lines.Length; index++)
        {
            if (lines[index].TrimEnd() is "---" or "...")
            {
                end = index;
                break;
            }
        }
        if (end < 0) return null;
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var line = 1;
        while (line < end)
        {
            var current = lines[line];
            if (current.Trim().Length == 0 || current.TrimStart().StartsWith('#') || char.IsWhiteSpace(current[0]))
            {
                line++;
                continue;
            }
            var colon = current.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                line++;
                continue;
            }
            var key = current[..colon].Trim();
            var value = current[(colon + 1)..].Trim();
            line++;
            // The indented lines that follow belong to this value.
            var continuation = new List<string>();
            while (line < end && (lines[line].Length == 0 || char.IsWhiteSpace(lines[line][0])))
            {
                continuation.Add(lines[line]);
                line++;
            }
            while (continuation.Count > 0 && continuation[^1].Trim().Length == 0) continuation.RemoveAt(continuation.Count - 1);
            fields[key] = Scalar(value, continuation);
        }
        return (fields, string.Join('\n', lines.Skip(end + 1)));
    }

    private static string Scalar(string value, List<string> continuation)
    {
        if (value.Length > 0 && value[0] is '|' or '>')
        {
            var indent = continuation.Where(text => text.Trim().Length > 0).Select(text => text.Length - text.TrimStart().Length).DefaultIfEmpty(0).Min();
            var block = continuation.Select(text => text.Length >= indent ? text[indent..] : text.TrimStart()).ToList();
            if (value[0] == '|') return string.Join('\n', block);
            var folded = new StringBuilder();
            foreach (var text in block)
            {
                if (text.Trim().Length == 0) folded.Append('\n');
                else folded.Append(folded.Length > 0 && folded[^1] != '\n' ? " " : "").Append(text.Trim());
            }
            return folded.ToString();
        }
        var joined = string.Join(' ', new[] { value }.Concat(continuation.Select(text => text.Trim())).Where(text => text.Length > 0));
        if (joined.Length >= 2 && joined[0] == '"' && joined[^1] == '"')
            return joined[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\n", "\n", StringComparison.Ordinal)
                .Replace("\\\\", "\\", StringComparison.Ordinal);
        if (joined.Length >= 2 && joined[0] == '\'' && joined[^1] == '\'') return joined[1..^1].Replace("''", "'", StringComparison.Ordinal);
        var comment = joined.IndexOf(" #", StringComparison.Ordinal);
        return comment >= 0 ? joined[..comment].TrimEnd() : joined;
    }

    private static string OneLine(string text) => WhiteSpace().Replace(text, " ").Trim();

    // ─── Script tools ───────────────────────────────────────────────────────

    /// <summary>The <c>*.tool.json</c> files of <paramref name="folder"/>, valid or not, by name. For a project's tools,
    /// <paramref name="projectRoot"/> is the project's folder: their hashes cover the project files their command lines name.</summary>
    public static List<ScriptToolInfo> ScriptTools(string folder, string scope, string? projectRoot = null)
    {
        var found = new List<ScriptToolInfo>();
        if (!Directory.Exists(folder)) return found;
        List<string> files;
        try { files = [.. Directory.EnumerateFiles(folder, "*.tool.json").Order(StringComparer.OrdinalIgnoreCase)]; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return found; }
        foreach (var file in files)
        {
            var path = System.IO.Path.GetFullPath(file);
            var stem = System.IO.Path.GetFileName(path)[..^".tool.json".Length];
            byte[] bytes;
            try
            {
                if (new FileInfo(path).Length > MaxToolBytes)
                {
                    found.Add(new ScriptToolInfo(stem, "", scope, path, "exec", "", null, "The file is larger than 256 KB."));
                    continue;
                }
                bytes = File.ReadAllBytes(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                found.Add(new ScriptToolInfo(stem, "", scope, path, "exec", "", null, "The file could not be read: " + error.Message));
                continue;
            }
            var (spec, name, problem) = ParseTool(bytes, stem);
            var hash = ToolHash(path, out var hashProblem);
            if (spec is not null && projectRoot is not null && hash.Length > 0)
                hash = WithNamedFiles(hash, spec, path, projectRoot, sessionCwd: projectRoot, out hashProblem);
            found.Add(new ScriptToolInfo(name, spec?.Description ?? "", scope, path, spec?.Effect ?? "exec", hash, spec, problem ?? hashProblem)
            {
                ProjectRoot = projectRoot,
            });
        }
        return found;
    }

    /// <summary><paramref name="tool"/>'s trust hash as its files are now, for a run in <paramref name="sessionCwd"/>: what
    /// <see cref="ScriptToolInfo.Hash"/> must still be before it runs. Empty, with <paramref name="problem"/>, when it can't be computed.</summary>
    public static string CurrentHash(ScriptToolInfo tool, string sessionCwd, out string? problem)
    {
        var hash = ToolHash(tool.Path, out problem);
        if (hash.Length == 0 || tool.Spec is null || tool.ProjectRoot is null) return hash;
        return WithNamedFiles(hash, tool.Spec, tool.Path, tool.ProjectRoot, sessionCwd, out problem);
    }

    /// <summary>The most command-line words <see cref="WithNamedFiles"/> looks at.</summary>
    public const int MaxNamedCandidates = 2000;

    /// <summary>
    /// <paramref name="folderHash"/> combined with the files a project tool's command line names. Security review 2026-12-17 (M7): a tool
    /// runs in the session's folder by default, so <c>"command": "node", "args": ["lint.js"]</c> runs the project's <c>lint.js</c>, which
    /// the tools folder's hash does not cover. Named: the command when it is a path (resolved as <see cref="ScriptRunner"/> does, against
    /// the tool's folder), and each argument (and the value of a <c>name=value</c> one) that resolves, against the tool's working folder
    /// (the tool's folder, or the session's: the project's at trust time), to an existing file. Each is hashed with its place on the command
    /// line, its text and its bytes, so the same command line run in a worktree must find the same files. A named file outside the project
    /// (outside the session's folder, for an argument of a <c>session</c> tool at run time), a link, an unreadable file, or more than
    /// <see cref="MaxHashedFiles"/> files or <see cref="MaxHashedBytes"/> bytes gives an empty hash with <paramref name="problem"/>: such
    /// a tool can't be trusted. A bare command name (found on PATH) and a folder are not named files.
    /// </summary>
    public static string WithNamedFiles(string folderHash, ScriptSpec spec, string toolFile, string projectRoot, string sessionCwd, out string? problem)
    {
        problem = null;
        try
        {
            var toolDir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(toolFile))!;
            var project = System.IO.Path.GetFullPath(projectRoot);
            var tool = spec.Cwd == "tool";
            var work = tool ? toolDir : System.IO.Path.GetFullPath(sessionCwd);
            var argumentRoot = tool ? project : work;
            var candidates = new List<(string Place, string Text, string Base, string Root)>();
            var command = spec.Command;
            if (System.IO.Path.IsPathRooted(command) || command.Contains('/', StringComparison.Ordinal) || command.Contains('\\', StringComparison.Ordinal))
                candidates.Add(("command", command, toolDir, project));
            for (var index = 0; index < spec.Args.Count; index++)
            {
                var arg = spec.Args[index];
                var place = "arg" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                candidates.Add((place, arg, work, argumentRoot));
                var equals = arg.IndexOf('=', StringComparison.Ordinal);
                if (equals >= 0 && equals < arg.Length - 1) candidates.Add((place + "=", arg[(equals + 1)..], work, argumentRoot));
            }
            var derived = RunnerFiles(command, spec.Args, work);
            for (var index = 0; index < derived.Count; index++)
                candidates.Add(("run" + index.ToString(System.Globalization.CultureInfo.InvariantCulture), derived[index], work, argumentRoot));
            if (candidates.Count > MaxNamedCandidates)
            {
                problem = $"The command line has more than {MaxNamedCandidates} words to check; trust needs a shorter one.";
                return "";
            }
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(Encoding.UTF8.GetBytes("pisharp-script-tool-named/2\n" + folderHash + "\n"));
            var files = 0;
            long total = 0;
            foreach (var (place, text, baseFolder, root) in candidates)
            {
                // A command without an extension runs name.exe (CreateProcess adds it).
                var named = NamedFile(text, baseFolder) ??
                    (place == "command" && System.IO.Path.GetExtension(text).Length == 0 ? NamedFile(text + ".exe", baseFolder) : null);
                if (named is not { } full) continue;
                var info = new FileInfo(full);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    problem = $"\"{text}\" names {full}, a link; a tool whose command line names a link can't be trusted.";
                    return "";
                }
                if (!full.StartsWith(System.IO.Path.TrimEndingDirectorySeparator(root) + System.IO.Path.DirectorySeparatorChar,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    problem = $"\"{text}\" names {full}, outside {root}; a project tool can be trusted only with the files it names inside the project " +
                        "(put a program on PATH and name it alone).";
                    return "";
                }
                if (++files > MaxHashedFiles || (total += info.Length) > MaxHashedBytes)
                {
                    problem = $"The command line names more than {MaxHashedFiles} files or {MaxHashedBytes / (1024 * 1024)} MB; trust needs fewer.";
                    return "";
                }
                var bytes = File.ReadAllBytes(full);
                hash.AppendData(Encoding.UTF8.GetBytes($"{place}\0{text}\0{bytes.Length}\0"));
                hash.AppendData(bytes);
            }
            if (files == 0) return folderHash;
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            problem = "A file the command line names could not be read: " + error.Message;
            return "";
        }
    }

    /// <summary>The most words of one command or script line <see cref="RunnerFiles"/> reads.</summary>
    private const int MaxRunnerWords = 256;

    /// <summary>
    /// The files a runner on the command line loads by name, relative to the working folder (security review 2026-12-17, M7): node's
    /// script (<c>lint</c>, <c>lint.js</c>, <c>.mjs</c>, <c>.cjs</c>, <c>lint\index.js</c>, <c>lint\package.json</c> and its <c>main</c>);
    /// python's (python, python3, py) <c>-m</c> module (<c>lint.py</c>, <c>lint\__main__.py</c>, <c>lint\__init__.py</c>) or script folder
    /// (<c>__main__.py</c>); for npm, pnpm, yarn and npx, <c>package.json</c>, and for the script they run (<c>npm run x</c>,
    /// <c>npm test</c>, <c>yarn x</c>), the words of its line (with pre and post scripts) and node or python on it as above, one level
    /// deep. The words after <c>cmd /c</c>, <c>powershell -Command</c>, <c>bash -c</c> (sh, zsh, dash) and <c>wsl -e</c> count as a
    /// command line, and node's <c>-r ./hook</c>, <c>--require</c> and <c>--import</c> by path as scripts. The code those files load, and
    /// the config files a program finds by itself (eslint.config.js, conftest.py, a Makefile), are not followed.
    /// </summary>
    private static List<string> RunnerFiles(string command, IReadOnlyList<string> args, string work)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string text)
        {
            if (text.Length > 0 && seen.Add(text)) found.Add(text);
        }
        var words = new List<string>([command, .. args.Take(MaxRunnerWords)]);
        // cmd /c "npm run lint", powershell -Command "node lint", bash -c "./lint.sh --fix" (sh, zsh, dash; -lc and the like too),
        // wsl -e ./lint.sh: the words after them are a command line, its program included (./lint.sh).
        for (var round = 0; round < 3; round++)
        {
            var program = ProgramName(words[0]);
            var at = program == "cmd" ? words.FindIndex(1, word => word.Equals("/c", StringComparison.OrdinalIgnoreCase) || word.Equals("/k", StringComparison.OrdinalIgnoreCase))
                : program is "powershell" or "pwsh" ? words.FindIndex(1, word => word.Equals("-command", StringComparison.OrdinalIgnoreCase) || word.Equals("-c", StringComparison.OrdinalIgnoreCase))
                : program is "bash" or "sh" or "zsh" or "dash" ? words.FindIndex(1, word => ShellCommandOption().IsMatch(word))
                : program == "wsl" ? words.FindIndex(1, word => word is "-e" or "--exec" or "--")
                : -1;
            if (at < 0 || at == words.Count - 1) break;
            words = SplitLine(string.Join(' ', words.Skip(at + 1)));
            if (words.Count == 0) return found;
            foreach (var word in words) AddWord(word, Add);
        }
        Runner(words, work, Add, scripts: true);
        return found;
    }

    private static void AddWord(string word, Action<string> add)
    {
        add(word);
        var equals = word.IndexOf('=', StringComparison.Ordinal);
        if (equals >= 0 && equals < word.Length - 1) add(word[(equals + 1)..]);
    }

    private static void Runner(List<string> words, string work, Action<string> add, bool scripts)
    {
        if (words.Count == 0) return;
        var program = ProgramName(words[0]);
        var rest = words.Skip(1).ToList();
        switch (program)
        {
            case "node":
                if (Operand(rest, ["-r", "--require", "--import", "--loader", "--experimental-loader", "-e", "--eval", "-p", "--print", "--input-type"]) is { } script)
                    NodeFiles(script, work, add);
                // -r ./hook, --require=./hook, --import ./hook.mjs: a preloaded file named by path (a bare name is a package).
                for (var index = 0; index < rest.Count; index++)
                {
                    var word = rest[index];
                    var equals = word.IndexOf('=', StringComparison.Ordinal);
                    var option = equals > 0 ? word[..equals] : word;
                    if (option is not ("-r" or "--require" or "--import" or "--loader" or "--experimental-loader")) continue;
                    var value = equals > 0 ? word[(equals + 1)..] : index + 1 < rest.Count ? rest[++index] : "";
                    if (value.StartsWith("./", StringComparison.Ordinal) || value.StartsWith("../", StringComparison.Ordinal) || value.StartsWith(".\\", StringComparison.Ordinal) ||
                        value.StartsWith("..\\", StringComparison.Ordinal) || value.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(value, UriKind.Absolute, out _) ||
                        System.IO.Path.IsPathRooted(value))
                        NodeFiles(value.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? new Uri(value).LocalPath : value, work, add);
                }
                break;
            case "python" or "python3" or "pythonw" or "py":
                var module = rest.FindIndex(word => word == "-m");
                if (module >= 0 && module < rest.Count - 1)
                {
                    var path = rest[module + 1].Replace('.', '/');
                    add(path + ".py");
                    add(path + "/__main__.py");
                    add(path + "/__init__.py");
                }
                else if (Operand(rest, ["-c", "-W", "-X", "-Q"]) is { } file)
                {
                    add(file);
                    add(file + "/__main__.py");
                }
                break;
            case "npm" or "pnpm" or "yarn" or "npx" or "pnpx":
                add("package.json");
                if (!scripts || program is "npx" or "pnpx") break;
                var first = Operand(rest, []);
                var name = first is null ? null
                    : first is "run" or "run-script" or "rum" or "urn" ? Operand(rest.Skip(rest.IndexOf(first) + 1).ToList(), [])
                    : first is "test" or "t" or "tst" ? "test"
                    : first is "install" or "i" or "ci" ? "install"
                    : first is "start" or "stop" or "restart" ? first
                    : program == "npm" ? null : first;
                if (name is null) break;
                var lines = PackageScripts(System.IO.Path.Join(work, "package.json"));
                foreach (var key in new[] { "pre" + name, name, "post" + name })
                {
                    if (!lines.TryGetValue(key, out var line)) continue;
                    foreach (var segment in ShellSeparators().Split(line))
                    {
                        var segmentWords = SplitLine(segment);
                        foreach (var word in segmentWords) AddWord(word, add);
                        Runner(segmentWords, work, add, scripts: false);
                    }
                }
                break;
        }
    }

    /// <summary>What node loads for <paramref name="script"/>: the file, with <c>.js</c>, <c>.mjs</c> or <c>.cjs</c>, or the folder's
    /// <c>index.js</c>, <c>package.json</c> and its <c>main</c>.</summary>
    private static void NodeFiles(string script, string work, Action<string> add)
    {
        foreach (var suffix in new[] { "", ".js", ".mjs", ".cjs", "/index.js", "/index.mjs", "/index.cjs", "/package.json" }) add(script + suffix);
        if (PackageMain(System.IO.Path.Join(work, script, "package.json")) is { } main)
        {
            add(script + "/" + main);
            add(script + "/" + main + ".js");
        }
    }

    /// <summary>A shell's option that takes a command string: <c>-c</c>, or short options with c (<c>-lc</c>, <c>-ec</c>).</summary>
    [GeneratedRegex("^-[a-zA-Z]*c[a-zA-Z]*$", RegexOptions.CultureInvariant)]
    private static partial Regex ShellCommandOption();

    /// <summary>A program's name without folder or extension, lower case (<c>C:\x\node.exe</c> is <c>node</c>).</summary>
    private static string ProgramName(string word)
    {
        try { return System.IO.Path.GetFileNameWithoutExtension(word.Trim()).ToLowerInvariant(); }
        catch (ArgumentException) { return ""; }
    }

    /// <summary>The first argument that is not an option (nor the value of one of <paramref name="valued"/>).</summary>
    private static string? Operand(List<string> words, string[] valued)
    {
        for (var index = 0; index < words.Count; index++)
        {
            var word = words[index];
            if (valued.Contains(word, StringComparer.Ordinal)) { index++; continue; }
            if (word.StartsWith('-')) continue;
            return word;
        }
        return null;
    }

    /// <summary>A command or script line split into words, double and single quotes removed.</summary>
    private static List<string> SplitLine(string line)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        char quote = '\0';
        var any = false;
        foreach (var c in line)
        {
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                else current.Append(c);
            }
            else if (c is '"' or '\'') { quote = c; any = true; }
            else if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0 || any) words.Add(current.ToString());
                current.Clear();
                any = false;
            }
            else current.Append(c);
            if (words.Count >= MaxRunnerWords) return words;
        }
        if (current.Length > 0 || any) words.Add(current.ToString());
        return words;
    }

    /// <summary>A package.json's <c>main</c>; null when there is none or it can't be read.</summary>
    private static string? PackageMain(string path) =>
        PackageJson(path)?["main"] is JsonValue value && value.TryGetValue<string>(out var main) && main.Trim().Length > 0 ? main.Trim() : null;

    /// <summary>A package.json's <c>scripts</c>; empty when there are none or it can't be read.</summary>
    private static Dictionary<string, string> PackageScripts(string path)
    {
        var scripts = new Dictionary<string, string>(StringComparer.Ordinal);
        if (PackageJson(path)?["scripts"] is JsonObject all)
            foreach (var (key, value) in all)
                if (value is JsonValue text && text.TryGetValue<string>(out var line)) scripts[key] = line;
        return scripts;
    }

    private static JsonObject? PackageJson(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > MaxToolBytes * 4) return null;
            return JsonNode.Parse(File.ReadAllBytes(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>What separates commands on a script line: <c>&amp;&amp;</c>, <c>||</c>, <c>;</c>, <c>|</c>, <c>&amp;</c>.</summary>
    [GeneratedRegex(@"&&|\|\||[;|&]", RegexOptions.CultureInvariant)]
    private static partial Regex ShellSeparators();

    /// <summary>The existing file <paramref name="text"/> names, resolved against <paramref name="baseFolder"/>; null when it names none (a
    /// switch, a folder, a missing file, or text that is no path).</summary>
    private static string? NamedFile(string text, string baseFolder)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Contains('\0', StringComparison.Ordinal)) return null;
        try
        {
            var full = System.IO.Path.GetFullPath(text, baseFolder);
            return File.Exists(full) ? full : null;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return null;
        }
    }

    /// <summary>The most files, and bytes, a tool's trust hash reads.</summary>
    public const int MaxHashedFiles = 500;
    public const long MaxHashedBytes = 32L * 1024 * 1024;

    /// <summary>
    /// The trust hash of the script tool <paramref name="toolFile"/>: SHA-256 over its <c>.tool.json</c> and every other file below its
    /// folder (other tools' <c>.tool.json</c> files excepted: each is trusted on its own), in ordinal order of their relative paths, each
    /// with its path and length. Security review 2026-12-17 (M7): trust covered only the JSON, so the script it runs (<c>node lint.js</c>)
    /// could change freely after the person trusted it. Empty, with <paramref name="problem"/> set, when the folder holds more than
    /// <see cref="MaxHashedFiles"/> files or <see cref="MaxHashedBytes"/> bytes, a link (not followed: what it points to could change), or a
    /// file that can't be read; such a tool can't be trusted. For a project tool, <see cref="WithNamedFiles"/> adds the project files its
    /// command line names; a user tool's command line is not followed (it runs in whichever project the session has).
    /// </summary>
    public static string ToolHash(string toolFile, out string? problem)
    {
        problem = null;
        try
        {
            var folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(toolFile))!;
            var own = System.IO.Path.GetFileName(toolFile);
            var files = new List<(string Relative, string Full)>();
            var pending = new Stack<string>([folder]);
            while (pending.Count > 0)
            {
                var directory = pending.Pop();
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        problem = $"{entry.FullName} is a link; a tools folder with links can't be trusted.";
                        return "";
                    }
                    if (entry is DirectoryInfo child)
                    {
                        pending.Push(child.FullName);
                        continue;
                    }
                    var relative = System.IO.Path.GetRelativePath(folder, entry.FullName).Replace('\\', '/');
                    var isOwn = string.Equals(relative, own, StringComparison.OrdinalIgnoreCase);
                    if (!isOwn && !relative.Contains('/', StringComparison.Ordinal) && relative.EndsWith(".tool.json", StringComparison.OrdinalIgnoreCase)) continue;
                    files.Add((isOwn ? own : relative, entry.FullName));
                    if (files.Count > MaxHashedFiles)
                    {
                        problem = $"The tools folder holds more than {MaxHashedFiles} files; trust needs a smaller one.";
                        return "";
                    }
                }
            }
            files.Sort((left, right) => string.CompareOrdinal(left.Relative, right.Relative));
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData("pisharp-script-tool/2\n"u8);
            long total = 0;
            foreach (var (relative, full) in files)
            {
                var bytes = File.ReadAllBytes(full);
                if ((total += bytes.Length) > MaxHashedBytes)
                {
                    problem = $"The tools folder holds more than {MaxHashedBytes / (1024 * 1024)} MB; trust needs a smaller one.";
                    return "";
                }
                hash.AppendData(Encoding.UTF8.GetBytes($"{relative}\0{bytes.Length}\0"));
                hash.AppendData(bytes);
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            problem = "The tools folder could not be read: " + error.Message;
            return "";
        }
    }

    /// <summary>Validates one <c>*.tool.json</c>: a spec, or the first problem found.</summary>
    public static (ScriptSpec? Spec, string Name, string? Error) ParseTool(byte[] bytes, string stem)
    {
        JsonObject json;
        try
        {
            json = JsonNode.Parse(bytes, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                as JsonObject ?? throw new JsonException("The file must hold a JSON object.");
        }
        catch (JsonException error)
        {
            return (null, stem, "Not valid JSON: " + error.Message);
        }
        var name = stem;
        try
        {
            if (Text(json, "name") is { } given)
            {
                if (!string.Equals(given, stem, StringComparison.Ordinal)) return (null, stem, $"name \"{given}\" must match the file name \"{stem}.tool.json\".");
                name = given;
            }
            if (!ToolName().IsMatch(name)) return (null, stem, "The name must be 1 to 56 letters, digits, _ or -.");
            var description = Text(json, "description") is { Length: > 0 } text ? text : throw new FormatException("description is required.");
            var command = Text(json, "command") is { } commandText && commandText.Trim().Length > 0 ? commandText.Trim() : throw new FormatException("command is required.");
            var args = new List<string>();
            switch (json["args"])
            {
                case null: break;
                case JsonArray array:
                    foreach (var item in array)
                        args.Add(item is JsonValue value && value.TryGetValue<string>(out var arg) ? arg : throw new FormatException("args must be an array of strings."));
                    break;
                default: throw new FormatException("args must be an array of strings.");
            }
            var cwd = Text(json, "cwd") ?? "session";
            if (cwd is not ("session" or "tool")) throw new FormatException("cwd must be session or tool.");
            var timeout = 60;
            if (json["timeoutSeconds"] is { } timeoutNode)
            {
                if (timeoutNode is not JsonValue timeoutValue || !timeoutValue.TryGetValue<double>(out var seconds) || seconds < 1 || seconds > 3600 || seconds != Math.Floor(seconds))
                    throw new FormatException("timeoutSeconds must be a whole number from 1 to 3600.");
                timeout = (int)seconds;
            }
            var effect = Text(json, "effect") ?? "exec";
            if (effect is not ("read" or "write" or "exec")) throw new FormatException("effect must be read, write or exec.");
            PiSharp.Durable.Chord.JsonObjectValue parameters;
            switch (json["parameters"])
            {
                case null:
                    parameters = PiSharp.Durable.ToolRegistration.EmptyParameters;
                    break;
                case JsonObject schema:
                    if (Text(schema, "type") != "object") throw new FormatException("parameters must be a JSON Schema with type \"object\".");
                    parameters = (PiSharp.Durable.Chord.JsonObjectValue)PiSharp.Durable.Chord.JsonValue.Parse(schema.ToJsonString());
                    break;
                default: throw new FormatException("parameters must be a JSON Schema object.");
            }
            return (new ScriptSpec(description, parameters, command, args, cwd, timeout, effect), name, null);
        }
        catch (FormatException error)
        {
            return (null, name, error.Message);
        }
    }

    private static string? Text(JsonObject json, string key) => json[key] switch
    {
        null => null,
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => throw new FormatException($"{key} must be a string."),
    };

    private static string ReadCapped(string path, int limit)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[Math.Min(limit, Math.Max(0, (int)Math.Min(int.MaxValue, stream.Length)))];
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,56}$", RegexOptions.CultureInvariant)]
    private static partial Regex ToolName();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhiteSpace();
}
