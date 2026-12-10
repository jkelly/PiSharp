// Pi 06a466935536f8c9bcacb2d5efc0fc021be1bdff (MIT): packages/coding-agent/src/core/mcp-servers.ts, packages/coding-agent/src/extensions/mcp/tools.ts and packages/coding-agent/src/extensions/mcp/index.ts.
// Pi faac585884ae2c013a6b1400f3e9e77f10b34bac (MIT): packages/mcp/src/naming.ts (Namespace, CreateToolName, ServerSummary).
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PiSharp.Contracts;

namespace PiSharp.Extensions.Mcp.Configuration;

/// <summary>Metadata supplied by the owning connection. No client, transport or executable callback crosses this leaf.</summary>
public sealed record McpOfferedTool(string Name, JsonData InputSchema, string? Description = null,
    string? Title = null, string? AnnotationTitle = null)
{
    /// <summary>tools.ts toToolAnnotations: the boolean hints of the tool's annotations (readOnlyHint, destructiveHint, idempotentHint,
    /// openWorldHint); null when it has none. The extension API carries them as a tool's `annotations` (getAllTools).</summary>
    public ImmutableDictionary<string, bool>? Annotations { get; init; }
    /// <summary>The tool's own <c>outputSchema</c> as the server lists it (the shape of its <c>structuredContent</c>); null when it
    /// declares none. tools.ts createMcpResultSchema places it under the CallToolResult scripts receive.</summary>
    public JsonData? OutputSchema { get; init; }

    /// <summary>toToolAnnotations of a raw MCP tool.</summary>
    public static ImmutableDictionary<string, bool>? ToolAnnotations(System.Text.Json.JsonElement tool)
    {
        if (tool.ValueKind != System.Text.Json.JsonValueKind.Object || !tool.TryGetProperty("annotations", out var annotations) ||
            annotations.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
        var hints = ImmutableDictionary.CreateBuilder<string, bool>(StringComparer.Ordinal);
        foreach (var hint in new[] { "readOnlyHint", "destructiveHint", "idempotentHint", "openWorldHint" })
            if (annotations.TryGetProperty(hint, out var value) && value.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
                hints[hint] = value.GetBoolean();
        return hints.Count > 0 ? hints.ToImmutable() : null;
    }
}
public sealed record McpServerToolSnapshot(McpServerEntry Entry, ImmutableArray<McpOfferedTool> Tools,
    string? Instructions = null, bool Connected = true, bool HasResources = false);
/// <summary><paramref name="Namespace"/> carries the configured server description. The server's instructions are
/// longer usage guidance kept out of tool listings, carried as <paramref name="NamespaceInstructions"/>.</summary>
public sealed record McpPlannedTool(string Server, string OriginalName, string Name, string Label,
    string Description, JsonData Parameters, ToolNamespace Namespace, McpExposure McpExposure, ToolExposure Exposure,
    double TimeoutMilliseconds, string? NamespaceInstructions = null)
{
    /// <summary>The offered tool's annotation hints (<see cref="McpOfferedTool.Annotations"/>).</summary>
    public ImmutableDictionary<string, bool>? Annotations { get; init; }
    /// <summary>The offered tool's own output schema (<see cref="McpOfferedTool.OutputSchema"/>).</summary>
    public JsonData? OutputSchema { get; init; }
}
public sealed record McpToolCatalogPlan(ImmutableArray<McpPlannedTool> Tools,
    ImmutableDictionary<string, string> NameOwners, bool NeedsCodemode, bool NeedsToolSearch,
    bool AutoEnableCodemode, McpExposure? ResourceToolsExposure);

/// <summary>Pure configuration/borrowed-catalog planning. Plans neither activate tools nor open connections.</summary>
public static partial class McpCatalogPlanner
{
    [GeneratedRegex("^[a-zA-Z0-9_.-]{1,64}$")]
    private static partial Regex DeclarablePropertyName();

    /// <summary>input-schema.ts <c>isMcpInputSchemaDeclarable</c>: whether every property name in the input schema, at any depth,
    /// matches <c>^[a-zA-Z0-9_.-]{1,64}$</c>. Tools with other parameter names would make provider requests fail if declared, so
    /// direct tools failing this check are demoted to codemode-only exposure.</summary>
    public static bool IsMcpInputSchemaDeclarable(JsonElement schema)
    {
        if (schema.ValueKind == JsonValueKind.Array)
            return schema.EnumerateArray().All(IsMcpInputSchemaDeclarable);
        if (schema.ValueKind != JsonValueKind.Object) return true;
        foreach (var entry in schema.EnumerateObject())
        {
            if (entry.Name == "properties" && entry.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in entry.Value.EnumerateObject())
                    if (!DeclarablePropertyName().IsMatch(prop.Name) || !IsMcpInputSchemaDeclarable(prop.Value))
                        return false;
                continue;
            }
            if (entry.Name is "const" or "enum" or "default" or "examples") continue;
            if (!IsMcpInputSchemaDeclarable(entry.Value)) return false;
        }
        return true;
    }

    /// <summary>Checks whether a direct-configured tool has parameter names rejected by providers and must be demoted to codemode.</summary>
    public static bool IsDemoted(McpServerConfiguration config, McpOfferedTool tool) =>
        McpConfigurationReader.GetToolExposure(config, tool.Name) == McpExposure.Direct &&
        !IsMcpInputSchemaDeclarable(tool.InputSchema.Value);
    public static McpServerCatalog ComposeServers(McpLoadedConfiguration configured, IEnumerable<McpRegisteredServer> registered)
    {
        ArgumentNullException.ThrowIfNull(configured); ArgumentNullException.ThrowIfNull(registered);
        var result = configured.Servers.ToBuilder(); var overridden = ImmutableArray.CreateBuilder<string>();
        var rows = new List<McpRegisteredServer>(); var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in registered)
        {
            var validated = McpConfigurationReader.Validate(entry.Name, entry.Config.Raw.Value);
            if (!validated.IsValid) throw new ArgumentException(validated.Error, nameof(registered));
            if (positions.TryGetValue(entry.Name, out var index)) rows[index] = entry;
            else
            {
                // Names that differ only in `-` and `_` would share a namespace; registration rejects them.
                if (rows.FirstOrDefault(row => Namespace(row.Name) == Namespace(entry.Name)) is { } clash)
                    throw new ArgumentException($"MCP server \"{entry.Name}\" conflicts with registered server \"{clash.Name}\"", nameof(registered));
                positions.Add(entry.Name, rows.Count); rows.Add(entry);
            }
        }
        foreach (var entry in rows)
        {
            var config = configured.Servers.FirstOrDefault(server => Namespace(server.Name) == Namespace(entry.Name));
            if (config is not null)
                overridden.Add($"\"{entry.Name}\" registered by {entry.ExtensionPath} is overridden by \"{config.Name}\" in {config.Source}");
            else result.Add(new(entry.Name, entry.Config, entry.ExtensionPath, McpConfigurationScope.Extension));
        }
        return new(result.ToImmutable(), overridden.ToImmutable());
    }

    /// <summary>Namespace of a server's tools: `mcp__&lt;server&gt;` with `-` replaced by `_`, like the tool names.</summary>
    public static string Namespace(string server)
    { ArgumentNullException.ThrowIfNull(server); return "mcp__" + server.Replace('-', '_'); }

    /// <summary>naming.ts mcpServerSummary: a server's one-line summary for the system prompt, the first line of its configured
    /// `description`, else of the instructions it sent in `initialize`; empty when it has neither. Heading lines that end
    /// in `:` ("Azure MCP server usage rules:") are skipped when a line follows.</summary>
    public static string ServerSummary(string? description, string? instructions)
    {
        var trimmed = description is null ? "" : McpJson.JsTrim(description);
        if (trimmed.Length == 0) trimmed = instructions is null ? "" : McpJson.JsTrim(instructions);
        var lines = trimmed.Split('\n').Select(McpJson.JsTrim).ToArray();
        return lines.FirstOrDefault(line => line.Length > 0 && !line.EndsWith(':'))
            ?? (lines.Length > 0 ? lines[0] : "");
    }

    /// <summary>`codemode` and `deferred` both leave tools out of the codemode description; they differ only in
    /// which discovery tool reaches them.</summary>
    public static ToolExposure ToToolExposure(McpExposure exposure) => exposure switch
    {
        McpExposure.Codemode or McpExposure.Deferred => ToolExposure.Deferred,
        McpExposure.Direct => ToolExposure.Direct,
        McpExposure.Hidden => ToolExposure.Hidden,
        _ => throw new ArgumentOutOfRangeException(nameof(exposure))
    };

    /// <summary>`mcp__&lt;server&gt;__&lt;tool&gt;` with everything but `[A-Za-z0-9_]` replaced by `_`, so the name is also a
    /// script identifier; shortened with a hash of the raw names when too long or when <paramref name="isTaken"/>.</summary>
    public static string CreateToolName(string server, string tool, Func<string, bool>? isTaken = null)
    {
        ArgumentNullException.ThrowIfNull(server); ArgumentNullException.ThrowIfNull(tool);
        var raw = $"mcp__{server}__{tool}";
        var name = new string(raw.Select(character => char.IsAsciiLetterOrDigit(character) || character == '_' ? character : '_').ToArray());
        if (name.Length <= 64 && !(isTaken?.Invoke(name) ?? false)) return name;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(server + "\0" + tool))).ToLowerInvariant()[..8];
        return name[..Math.Min(name.Length, 55)] + "_" + hash;
    }

    public static McpToolCatalogPlan Plan(IEnumerable<McpServerToolSnapshot> snapshots, bool autoEnableCodemode = true,
        ImmutableDictionary<string, string>? previousNameOwners = null)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        var owners = (previousNameOwners ?? ImmutableDictionary<string, string>.Empty).WithComparers(StringComparer.Ordinal).ToBuilder();
        var tools = ImmutableArray.CreateBuilder<McpPlannedTool>();
        var exposures = new HashSet<McpExposure>(); var resourceExposures = new HashSet<McpExposure>();
        foreach (var snapshot in snapshots)
        {
            var entry = snapshot.Entry;
            if (!snapshot.Connected || !entry.Config.Enabled) continue;
            if (snapshot.Tools.IsDefault) throw new ArgumentException("An initialized borrowed tool snapshot is required.", nameof(snapshots));
            var summary = McpServersSection.Truncate(ServerSummary(entry.Config.Description, snapshot.Instructions), McpServersSection.MaxServerDescriptionChars);
            // Like upstream registerTools: server summary (truncated) for the `codemode` section and server instructions.
            var group = new ToolNamespace(Namespace(entry.Name), string.IsNullOrEmpty(summary) ? null : summary)
                // index.ts: `describeNamespace("docs")` finds `mcp__docs`.
                { Aliases = [entry.Name], Instructions = string.IsNullOrEmpty(snapshot.Instructions) ? null : snapshot.Instructions };
            var current = new HashSet<string>(StringComparer.Ordinal);
            // Like Codex, every tool whose name sanitizes to a shared name gets the hash suffix, so which one
            // would keep the plain name does not depend on the order of the list.
            var shared = snapshot.Tools.Select(tool => tool.Name).Distinct(StringComparer.Ordinal)
                .Select(tool => CreateToolName(entry.Name, tool)).GroupBy(name => name, StringComparer.Ordinal)
                .Where(names => names.Count() > 1).Select(names => names.Key).ToHashSet(StringComparer.Ordinal);
            if (snapshot.HasResources) { exposures.Add(entry.Config.Exposure); resourceExposures.Add(entry.Config.Exposure); }
            foreach (var tool in snapshot.Tools)
            {
                var owner = entry.Name + "\0" + tool.Name;
                var name = CreateToolName(entry.Name, tool.Name, candidate =>
                    (owners.TryGetValue(candidate, out var existing) && existing != owner) || current.Contains(candidate) || shared.Contains(candidate));
                owners[name] = owner; current.Add(name);
                var demoted = IsDemoted(entry.Config, tool);
                var exposure = demoted ? McpExposure.Codemode : McpConfigurationReader.GetToolExposure(entry.Config, tool.Name);
                exposures.Add(exposure);
                var toolExposure = demoted ? ToolExposure.Codemode : ToToolExposure(exposure);
                var description = tool.Description is { } offered ? McpJson.JsTrim(offered) : null;
                if (string.IsNullOrEmpty(description)) description = tool.Title ?? tool.AnnotationTitle;
                if (string.IsNullOrEmpty(description)) description = $"MCP tool {tool.Name} from server {entry.Name}";
                tools.Add(new(entry.Name, tool.Name, name, entry.Name + "/" + tool.Name, description,
                    NormalizeInputSchema(tool.InputSchema), group, exposure, toolExposure, entry.Config.TimeoutSeconds * 1000,
                    snapshot.Instructions) { Annotations = tool.Annotations, OutputSchema = tool.OutputSchema });
            }
        }
        McpExposure? resources = null;
        foreach (var candidate in new[] { McpExposure.Direct, McpExposure.Codemode, McpExposure.Deferred })
            if (resourceExposures.Contains(candidate)) { resources = candidate; break; }
        return new(tools.ToImmutable(), owners.ToImmutable(), exposures.Contains(McpExposure.Codemode),
            exposures.Contains(McpExposure.Deferred), autoEnableCodemode, resources);
    }

    public static JsonData NormalizeInputSchema(JsonData schema)
    {
        if (schema.Value.ValueKind != JsonValueKind.Object) throw new ArgumentException("MCP input schema must be an object.", nameof(schema));
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in schema.Value.EnumerateObject())
            {
                if (property.Name == "type" && property.Value.ValueKind == JsonValueKind.Null) writer.WriteString("type", "object");
                else property.WriteTo(writer);
            }
            if (!schema.Value.TryGetProperty("type", out _)) writer.WriteString("type", "object");
            if (!schema.Value.TryGetProperty("properties", out _)) { writer.WritePropertyName("properties"); writer.WriteStartObject(); writer.WriteEndObject(); }
            writer.WriteEndObject();
        }
        return JsonData.Parse(Encoding.UTF8.GetString(buffer.ToArray()));
    }
}
