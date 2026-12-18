// Decision 0020 (docs/desktop-host-api.md, section 5.3): the files of the desk's MCP servers.
// - Config files in the CLI's format (McpConfigurationReader): <data>\mcp.json (user servers) and <project>\.pisharp\mcp.json (project
//   servers), each { "mcpServers": { "<name>": entry } }. Other top-level keys are kept when the desk rewrites a file.
// - <data>\mcp-secrets.json: the values of "secret:<key>" references, each protected with DPAPI for the current user; values are never
//   returned by the API.
// - <data>\mcp-state.json: trust hashes of project servers, per-tool policies and the server choices of threads. Not a secret.
// Every file is small and rewritten atomically under its owner's lock.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Extensions.Mcp.Configuration;

namespace PiSharp.Desktop.Host;

/// <summary>A server of a config file: its raw entry, and the validated entry or the validation error.</summary>
internal sealed record McpDefinition(string Key, string Name, string Scope, string? ProjectId, string Source, JsonObject Raw, McpServerEntry? Entry,
    string? Error, string Hash)
{
    public const string User = "user";
    public const string Project = "project";

    /// <summary>The key of a server: <c>user/&lt;name&gt;</c> or <c>&lt;projectId&gt;/&lt;name&gt;</c>.</summary>
    public static string KeyOf(string? projectId, string name) => (projectId ?? User) + "/" + name;

    public bool Enabled => Entry?.Config.Enabled ?? (Raw["enabled"] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : true);
}

/// <summary>Reads and writes the desk's MCP config files.</summary>
internal static partial class McpConfigFiles
{
    private static readonly JsonDocumentOptions ReadOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [GeneratedRegex(@"\A[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant)] private static partial Regex ServerName();

    /// <summary>Whether <paramref name="name"/> is a valid server name (letters, digits, <c>_</c> and <c>-</c>).</summary>
    public static bool IsValidName(string? name) => name is { Length: > 0 and <= 64 } && ServerName().IsMatch(name);

    /// <summary>The file's root object (empty when it does not exist).</summary>
    public static JsonObject ReadRoot(string path, string serversKey = "mcpServers")
    {
        if (!File.Exists(path)) return [];
        var text = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(text)) return [];
        JsonNode? node;
        try { node = JsonNode.Parse(text, documentOptions: ReadOptions); }
        catch (JsonException error) { throw new InvalidDataException($"{path} is not valid JSON: {error.Message}", error); }
        if (node is not JsonObject root || root[serversKey] is not (null or JsonObject))
            throw new InvalidDataException($"{path}: expected an object with an \"{serversKey}\" object.");
        return root;
    }

    /// <summary>The servers of a file, in file order; a file that does not parse yields one error.</summary>
    public static (IReadOnlyList<McpDefinition> Servers, string? Error) Read(string path, string? projectId)
    {
        JsonObject root;
        try { root = ReadRoot(path); }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException) { return ([], error.Message); }
        var list = new List<McpDefinition>();
        if (root["mcpServers"] is not JsonObject servers) return (list, null);
        foreach (var (name, value) in servers)
            list.Add(Define(name, value as JsonObject ?? [], projectId, path, value is JsonObject ? null : $"server \"{name}\" must be an object"));
        return (list, null);
    }

    /// <summary>A definition of entry <paramref name="raw"/>, validated as the CLI validates it.</summary>
    public static McpDefinition Define(string name, JsonObject raw, string? projectId, string source, string? error = null)
    {
        McpServerEntry? entry = null;
        if (error is null)
        {
            if (!IsValidName(name)) error = $"invalid server name \"{name}\" (use letters, digits, \"_\" and \"-\", at most 64)";
            else
            {
                using var document = JsonDocument.Parse(raw.ToJsonString());
                var validated = McpConfigurationReader.Validate(name, document.RootElement);
                if (validated.Config is { } config)
                    entry = new McpServerEntry(name, config, source, projectId is null ? McpConfigurationScope.Global : McpConfigurationScope.Project);
                else error = validated.Error;
            }
        }
        return new McpDefinition(McpDefinition.KeyOf(projectId, name), name, projectId is null ? McpDefinition.User : McpDefinition.Project, projectId,
            source, (JsonObject)raw.DeepClone(), entry, error, Hash(raw));
    }

    /// <summary>The trust hash of an entry: SHA-256 of its canonical JSON without <c>enabled</c> (turning a server off and on keeps its
    /// trust; any other change drops it).</summary>
    public static string Hash(JsonObject raw)
    {
        var copy = (JsonObject)raw.DeepClone();
        copy.Remove("enabled");
        var builder = new StringBuilder();
        Canonical(copy, builder);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    private static void Canonical(JsonNode? node, StringBuilder builder)
    {
        switch (node)
        {
            case JsonObject map:
                builder.Append('{');
                var first = true;
                foreach (var (key, value) in map.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    if (!first) builder.Append(',');
                    first = false;
                    builder.Append(JsonSerializer.Serialize(key)).Append(':');
                    Canonical(value, builder);
                }
                builder.Append('}');
                break;
            case JsonArray items:
                builder.Append('[');
                for (var i = 0; i < items.Count; i++)
                {
                    if (i > 0) builder.Append(',');
                    Canonical(items[i], builder);
                }
                builder.Append(']');
                break;
            case null:
                builder.Append("null");
                break;
            default:
                builder.Append(node.ToJsonString());
                break;
        }
    }

    /// <summary>Changes the servers of <paramref name="path"/> with <paramref name="edit"/> and writes the file atomically (the folder is
    /// created when needed).</summary>
    public static void Edit(string path, Action<JsonObject> edit)
    {
        var root = ReadRoot(path);
        if (root["mcpServers"] is not JsonObject servers)
        {
            servers = [];
            root["mcpServers"] = servers;
        }
        edit(servers);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, root.ToJsonString(WriteOptions) + "\n");
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>A file's change stamp (missing files have none).</summary>
    public static (long Ticks, long Length)? Stamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.LastWriteTimeUtc.Ticks, info.Length) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary><c>mcp-secrets.json</c>: values protected with DPAPI for the current user.</summary>
internal sealed partial class McpSecrets(string path)
{
    private static readonly byte[] Entropy = "PiSharp.Desktop.Mcp.Secrets.v1"u8.ToArray();
    private readonly Lock gate = new();

    [GeneratedRegex(@"\A[A-Za-z0-9_.-]{1,128}\z", RegexOptions.CultureInvariant)] private static partial Regex KeyPattern();

    public const string Prefix = "secret:";

    public static string CheckKey(string? key) => key is not null && KeyPattern().IsMatch(key) ? key
        : throw new DeskException("invalid", "A secret key is 1 to 128 letters, digits, \".\", \"_\" or \"-\".");

    /// <summary>Whether <paramref name="key"/> has a value.</summary>
    public bool Has(string key)
    {
        lock (gate) return Load().ContainsKey(key);
    }

    /// <summary>The value of <paramref name="key"/>, or null.</summary>
    public string? Get(string key)
    {
        string? protectedValue;
        lock (gate) protectedValue = Load().TryGetValue(key, out var stored) ? stored : null;
        if (protectedValue is null) return null;
        if (!OperatingSystem.IsWindows()) throw new DeskException("unavailable", "MCP secrets need Windows (DPAPI).");
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(protectedValue), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            throw new DeskException("invalid", $"The secret \"{key}\" can't be read (it was saved by another Windows user or is damaged). Set it again.");
        }
    }

    public void Set(string key, string value)
    {
        CheckKey(key);
        if (!OperatingSystem.IsWindows()) throw new DeskException("unavailable", "MCP secrets need Windows (DPAPI).");
        var protectedValue = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Entropy, DataProtectionScope.CurrentUser));
        lock (gate)
        {
            var all = Load();
            all[key] = protectedValue;
            Save(all);
        }
    }

    public bool Remove(string key)
    {
        lock (gate)
        {
            var all = Load();
            if (!all.Remove(key)) return false;
            Save(all);
            return true;
        }
    }

    private Dictionary<string, string> Load()
    {
        var all = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(path)) return all;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject root && root["secrets"] is JsonObject secrets)
                foreach (var (key, value) in secrets)
                    if (value is JsonValue text && text.TryGetValue<string>(out var stored)) all[key] = stored;
        }
        catch (JsonException error) { throw new InvalidDataException($"{path} is not valid: {error.Message}", error); }
        return all;
    }

    private void Save(Dictionary<string, string> all)
    {
        var secrets = new JsonObject();
        foreach (var (key, value) in all.OrderBy(pair => pair.Key, StringComparer.Ordinal)) secrets[key] = value;
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, new JsonObject { ["version"] = 1, ["secrets"] = secrets }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        DataFolder.RestrictToUser(temporary);
        File.Move(temporary, path, overwrite: true);
    }
}

/// <summary><c>mcp-state.json</c>: trust hashes, per-tool policies and the server choices of threads.</summary>
internal sealed class McpStateStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string path;
    private readonly Lock gate = new();
    private Document document;

    public McpStateStore(string path)
    {
        this.path = path;
        document = Load(path);
    }

    /// <summary>The trusted hash of server <paramref name="key"/>, or null.</summary>
    public string? TrustedHash(string key)
    {
        lock (gate) return document.Trust.TryGetValue(key, out var hash) ? hash : null;
    }

    /// <summary>Whether the user servers were trusted once as found (security review 2026-12-17, H3).</summary>
    public bool UserTrustSeeded
    {
        get { lock (gate) return document.UserTrustSeeded; }
    }

    /// <summary>Trusts <paramref name="servers"/> (key, hash) as they are and records that the user servers were seeded.</summary>
    public void SeedUserTrust(IEnumerable<(string Key, string Hash)> servers)
    {
        lock (gate)
        {
            var trust = new Dictionary<string, string>(document.Trust, StringComparer.Ordinal);
            foreach (var (key, hash) in servers) trust.TryAdd(key, hash);
            Save(document with { Trust = trust, UserTrustSeeded = true });
        }
    }

    public void SetTrust(string key, string? hash)
    {
        lock (gate)
        {
            var trust = new Dictionary<string, string>(document.Trust, StringComparer.Ordinal);
            if (hash is null) trust.Remove(key);
            else trust[key] = hash;
            Save(document with { Trust = trust });
        }
    }

    /// <summary>The per-tool policies of server <paramref name="key"/> (tool name → allow, ask or deny).</summary>
    public IReadOnlyDictionary<string, string> Policies(string key)
    {
        lock (gate) return document.Policies.TryGetValue(key, out var policies) ? policies : new Dictionary<string, string>(StringComparer.Ordinal);
    }

    public void SetPolicies(string key, IReadOnlyDictionary<string, string?> changes)
    {
        lock (gate)
        {
            var all = new Dictionary<string, Dictionary<string, string>>(document.Policies.ToDictionary(pair => pair.Key,
                pair => new Dictionary<string, string>(pair.Value, StringComparer.Ordinal)), StringComparer.Ordinal);
            var policies = all.TryGetValue(key, out var existing) ? existing : new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (tool, policy) in changes)
                if (policy is null) policies.Remove(tool);
                else policies[tool] = policy;
            if (policies.Count == 0) all.Remove(key);
            else all[key] = policies;
            Save(document with { Policies = all });
        }
    }

    /// <summary>Forgets server <paramref name="key"/>'s trust and policies.</summary>
    public void Forget(string key)
    {
        lock (gate)
        {
            if (!document.Trust.ContainsKey(key) && !document.Policies.ContainsKey(key)) return;
            var trust = new Dictionary<string, string>(document.Trust, StringComparer.Ordinal);
            trust.Remove(key);
            var policies = new Dictionary<string, Dictionary<string, string>>(document.Policies, StringComparer.Ordinal);
            policies.Remove(key);
            Save(document with { Trust = trust, Policies = policies });
        }
    }

    /// <summary>Thread <paramref name="sessionId"/>'s own server choice, or null for the default set.</summary>
    public IReadOnlyList<string>? ThreadChoice(string sessionId)
    {
        lock (gate) return document.Threads.TryGetValue(sessionId, out var names) ? names : null;
    }

    public void SetThreadChoice(string sessionId, IReadOnlyList<string>? names)
    {
        lock (gate)
        {
            var threads = new Dictionary<string, List<string>>(document.Threads, StringComparer.Ordinal);
            if (names is null) threads.Remove(sessionId);
            else threads[sessionId] = [.. names];
            Save(document with { Threads = threads });
        }
    }

    private void Save(Document next)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(next, Json));
        File.Move(temporary, path, overwrite: true);
        document = next;
    }

    private static Document Load(string path)
    {
        if (!File.Exists(path)) return new Document();
        try
        {
            var loaded = JsonSerializer.Deserialize<Document>(File.ReadAllText(path), Json) ?? new Document();
            return new Document
            {
                Trust = new Dictionary<string, string>(loaded.Trust, StringComparer.Ordinal),
                Policies = new Dictionary<string, Dictionary<string, string>>(loaded.Policies.ToDictionary(pair => pair.Key,
                    pair => new Dictionary<string, string>(pair.Value, StringComparer.Ordinal)), StringComparer.Ordinal),
                Threads = new Dictionary<string, List<string>>(loaded.Threads, StringComparer.Ordinal),
                UserTrustSeeded = loaded.UserTrustSeeded,
            };
        }
        catch (JsonException failure)
        {
            throw new InvalidDataException($"{path} is not valid: {failure.Message}", failure);
        }
    }

    private sealed record Document
    {
        public int Version { get; init; } = 1;
        public Dictionary<string, string> Trust { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, string>> Policies { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<string>> Threads { get; init; } = new(StringComparer.Ordinal);
        public bool UserTrustSeeded { get; init; }
    }
}
