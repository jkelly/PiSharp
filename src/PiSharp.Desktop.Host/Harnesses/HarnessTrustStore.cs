// Security review 2026-12-17 (M8): an external harness CLI reads a folder's own agent configuration as soon as it starts there. Claude Code
// runs in --print mode, which skips its workspace-trust dialog, so a cloned repository's .claude/settings.json hooks run and its permission
// rules approve tools before PiSharp sees a prompt; Codex and Antigravity read AGENTS.md and their own folders. So no external harness starts
// in a project until the person trusts the project's folder for external harnesses: a per-folder decision kept in <data>\harness-trust.json.
// A worktree thread uses its project's decision. The answer names the agent configuration the folder holds, so the app can warn about it.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiSharp.Desktop.Host.Harnesses;

/// <summary>Wire DTO of <c>GET/PUT /v1/desk/harnesses/trust/{projectId}</c>.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="Path">The folder the decision is for (the project's folder).</param>
/// <param name="Trusted">Whether external harnesses may start there.</param>
/// <param name="Warnings">The agent configuration the folder holds (for example <c>.claude/</c>), each with what it can do.</param>
internal sealed record HarnessFolderTrust(string? ProjectId, string Path, bool Trusted, IReadOnlyList<string> Warnings);

/// <summary>The folders trusted for external harnesses (<c>&lt;data&gt;\harness-trust.json</c>).</summary>
internal sealed class HarnessTrustStore
{
    /// <summary>Agent configuration a harness loads from the folder it starts in, and what it can do.</summary>
    private static readonly (string Name, string Warning)[] AgentConfiguration =
    [
        (".claude", ".claude/ — Claude Code settings: hooks run commands and permission rules approve tools as soon as Claude Code starts"),
        (".mcp.json", ".mcp.json — MCP servers Claude Code can start"),
        ("CLAUDE.md", "CLAUDE.md — instructions Claude Code follows"),
        (".codex", ".codex/ — Codex settings"),
        ("AGENTS.md", "AGENTS.md — instructions Codex and other agents follow"),
    ];

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly string path;
    private readonly Lock gate = new();
    private Dictionary<string, long> folders;

    public HarnessTrustStore(string path)
    {
        this.path = path;
        folders = Load(path);
    }

    /// <summary>Whether <paramref name="folder"/> is trusted for external harnesses.</summary>
    public bool IsTrusted(string folder)
    {
        var key = Normalize(folder);
        lock (gate) return folders.ContainsKey(key);
    }

    /// <summary>Trusts <paramref name="folder"/>, or with false forgets that it was.</summary>
    public void Set(string folder, bool trusted)
    {
        var key = Normalize(folder);
        lock (gate)
        {
            var next = new Dictionary<string, long>(folders, PathComparer);
            if (trusted) next[key] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            else next.Remove(key);
            var json = new JsonObject { ["folders"] = new JsonObject([.. next.Select(pair => new KeyValuePair<string, JsonNode?>(pair.Key, pair.Value))]) };
            if (Path.GetDirectoryName(path) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, overwrite: true);
            folders = next;
        }
    }

    /// <summary>The agent configuration <paramref name="folder"/> holds, as warnings; empty when it holds none (or is gone).</summary>
    public static IReadOnlyList<string> Inspect(string folder)
    {
        var warnings = new List<string>();
        foreach (var (name, warning) in AgentConfiguration)
        {
            var candidate = Path.Join(folder, name);
            try
            {
                if (Directory.Exists(candidate) || File.Exists(candidate)) warnings.Add(warning);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return warnings;
    }

    private static string Normalize(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    }

    private static Dictionary<string, long> Load(string path)
    {
        var loaded = new Dictionary<string, long>(PathComparer);
        try
        {
            if (!File.Exists(path) || JsonNode.Parse(File.ReadAllText(path))?["folders"] is not JsonObject saved) return loaded;
            foreach (var (folder, when) in saved)
                if (!string.IsNullOrWhiteSpace(folder) && when is JsonValue value && value.TryGetValue<long>(out var at)) loaded[Normalize(folder)] = at;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or ArgumentException) { }
        return loaded;
    }
}
