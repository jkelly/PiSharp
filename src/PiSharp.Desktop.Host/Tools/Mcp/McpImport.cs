// Decision 0020 (docs/desktop-host-api.md, section 5.3): importing MCP servers from other apps' config files, listed only where the file
// exists:
// - claude-code: ~\.claude.json (its mcpServers) and the project's .mcp.json;
// - claude-desktop: %APPDATA%\Claude\claude_desktop_config.json;
// - vscode: the project's .vscode\mcp.json (its key is servers);
// - cursor: ~\.cursor\mcp.json and the project's .cursor\mcp.json;
// - pi: ~\.pi\agent\mcp.json and the project's .pi\mcp.json.
// Import copies the entries as they are (secrets stay as written); an import names a file the listing offers, never another path.
// PISHARP_DESKTOP_MCP_HOME and PISHARP_DESKTOP_MCP_APPDATA move the home and roaming app-data folders (tests).
using System.Text.Json.Nodes;

namespace PiSharp.Desktop.Host;

/// <summary>One importable server.</summary>
internal sealed record McpImportServer(string Name, string Transport, string Summary, bool Exists);

/// <summary>One importable file.</summary>
internal sealed record McpImportSource(string Source, string Path, IReadOnlyList<McpImportServer> Servers);

/// <summary>The importer.</summary>
internal static class McpImport
{
    /// <summary>The user's home folder (<c>PISHARP_DESKTOP_MCP_HOME</c> in tests).</summary>
    public static string Home() =>
        Environment.GetEnvironmentVariable("PISHARP_DESKTOP_MCP_HOME") is { Length: > 0 } home ? home : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>The roaming app-data folder (<c>PISHARP_DESKTOP_MCP_APPDATA</c> in tests).</summary>
    public static string AppData() =>
        Environment.GetEnvironmentVariable("PISHARP_DESKTOP_MCP_APPDATA") is { Length: > 0 } data ? data : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    /// <summary>Every candidate file: (source, path, the key of its servers).</summary>
    private static IEnumerable<(string Source, string Path, string Key)> Candidates(string? projectPath)
    {
        var home = Home();
        yield return ("claude-code", Path.Join(home, ".claude.json"), "mcpServers");
        if (projectPath is not null) yield return ("claude-code", Path.Join(projectPath, ".mcp.json"), "mcpServers");
        yield return ("claude-desktop", Path.Join(AppData(), "Claude", "claude_desktop_config.json"), "mcpServers");
        if (projectPath is not null) yield return ("vscode", Path.Join(projectPath, ".vscode", "mcp.json"), "servers");
        yield return ("cursor", Path.Join(home, ".cursor", "mcp.json"), "mcpServers");
        if (projectPath is not null) yield return ("cursor", Path.Join(projectPath, ".cursor", "mcp.json"), "mcpServers");
        yield return ("pi", Path.Join(home, ".pi", "agent", "mcp.json"), "mcpServers");
        if (projectPath is not null) yield return ("pi", Path.Join(projectPath, ".pi", "mcp.json"), "mcpServers");
    }

    /// <summary>The files that exist, with their servers; <paramref name="existing"/> are the names the desk already has.</summary>
    public static IReadOnlyList<McpImportSource> List(string? projectPath, ISet<string> existing)
    {
        var list = new List<McpImportSource>();
        foreach (var (source, path, key) in Candidates(projectPath))
        {
            if (!File.Exists(path)) continue;
            var servers = new List<McpImportServer>();
            foreach (var (name, entry) in Entries(path, key))
                servers.Add(new McpImportServer(name, Transport(entry), Summary(entry), existing.Contains(name)));
            list.Add(new McpImportSource(source, path, servers));
        }
        return list;
    }

    /// <summary>The entries <paramref name="names"/> of the file <paramref name="path"/> of <paramref name="source"/> (it must be a listed
    /// file).</summary>
    public static IReadOnlyList<(string Name, JsonObject Entry)> Read(string? source, string? path, IReadOnlyList<string> names, string? projectPath)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var match = Candidates(projectPath).FirstOrDefault(candidate => candidate.Source == source && path is not null &&
            string.Equals(Path.GetFullPath(candidate.Path), Path.GetFullPath(path), comparison));
        if (match.Path is null) throw new DeskException("invalid", "source and path must name a file GET /v1/desk/mcp/import lists.");
        if (!File.Exists(match.Path)) throw new DeskException("not_found", $"{match.Path} no longer exists.");
        var entries = Entries(match.Path, match.Key).ToDictionary(pair => pair.Name, pair => pair.Entry, StringComparer.Ordinal);
        var list = new List<(string, JsonObject)>();
        foreach (var name in names)
            list.Add((name, entries.TryGetValue(name, out var entry) ? entry : throw new DeskException("not_found", $"{match.Path} has no server \"{name}\".")));
        return list;
    }

    private static List<(string Name, JsonObject Entry)> Entries(string path, string key)
    {
        JsonObject root;
        try { root = McpConfigFiles.ReadRoot(path, key); }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException) { return []; }
        var list = new List<(string, JsonObject)>();
        if (root[key] is JsonObject servers)
            foreach (var (name, value) in servers)
                if (value is JsonObject entry) list.Add((name, (JsonObject)entry.DeepClone()));
        return list;
    }

    private static string Transport(JsonObject entry) =>
        entry["url"] is not null || entry["type"] is JsonValue type && type.TryGetValue<string>(out var kind) && kind is "http" or "sse" or "streamable-http"
            ? "http" : "stdio";

    private static string Summary(JsonObject entry)
    {
        if (entry["url"] is JsonValue url && url.TryGetValue<string>(out var address)) return address;
        var command = entry["command"] is JsonValue c && c.TryGetValue<string>(out var text) ? text : "";
        var args = entry["args"] is JsonArray a ? a.Select(item => item is JsonValue v && v.TryGetValue<string>(out var arg) ? arg : "").Where(arg => arg.Length > 0) : [];
        return string.Join(' ', new[] { command }.Concat(args)).Trim();
    }
}
