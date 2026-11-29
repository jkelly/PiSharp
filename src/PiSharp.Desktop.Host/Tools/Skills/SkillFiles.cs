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

    /// <summary>The <c>*.tool.json</c> files of <paramref name="folder"/>, valid or not, by name.</summary>
    public static List<ScriptToolInfo> ScriptTools(string folder, string scope)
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
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var (spec, name, problem) = ParseTool(bytes, stem);
            found.Add(new ScriptToolInfo(name, spec?.Description ?? "", scope, path, spec?.Effect ?? "exec", hash, spec, problem));
        }
        return found;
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
