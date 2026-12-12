// Pi 85d8aa1104042064da11f68c1f77cbd931dbb769 (MIT): packages/durable/src/codemode/describe.ts.
// - renderToolSample and toCodemodeIdentifier are PiSharp.Codemode's CodemodeDeclarations.RenderToolSample and
//   CodemodeIdentifier.ToIdentifier (ports of pi-codemode's declarations.ts and identifier.ts); a tool's declaration is a CodemodeTool whose
//   schemas are the registration's JSON.
// - `localeCompare` of namespace names is StringComparer.InvariantCulture (ICU collation, as main's coding-agent code mode orders them);
//   Array.prototype.sort and OrderBy are both stable. `trim()` is the durable core's Js.Trim.
// - Pi v1.6.0: namespaces come from the extensions (Extension.Namespace, a ToolNamespace), not from name prefixes. CodemodeNamespace, its
//   Prefix, NamespaceOf(name, namespaces) and CodemodeToolOptions.Namespaces are gone with no fallback, as upstream; namespacesOf() is
//   DurableCodemode.NamespacesOf and declaredNamespaces() is CodemodeDescribe.DeclaredNamespaces.
using System.Collections.Immutable;
using PiSharp.Codemode;
using PiSharp.Contracts;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Internal.PiAi.Validation;

namespace PiSharp.Durable.Tools;

/// <summary>
/// What the model reads about code mode, copied from the coding agent's code mode (upstream <c>describe.ts</c>): the tool's fixed description
/// (the script environment and its globals), and the <c>codemode</c> prompt section, which lists the tools scripts can call as TypeScript
/// declarations, grouped by the namespaces their extensions declare and limited to a token budget. Tools that do not fit, and deferred
/// tools, are found with <c>searchTools()</c>. Every selected extension's namespace is listed (with its description) whether or not it has
/// tools yet, so the section stays the same when an extension's deferred tools come and go (an MCP server connecting); the tool's description
/// never changes.
/// </summary>
internal static class CodemodeDescribe
{
    /// <summary>Default token budget of the tool declarations in the <c>codemode</c> section: none, so the section lists namespaces and
    /// tool names, and scripts look up APIs with <c>api()</c> (upstream <c>DEFAULT_CODEMODE_INLINE_BUDGET</c>).</summary>
    public const int DefaultInlineBudget = 0;

    private static readonly JsonData TextOutputSchema = JsonData.Parse("""{"type":"string"}""");

    /// <summary>The code mode tool's description: the script environment and <c>api()</c>, the same for every conversation.</summary>
    public static string Description(bool models) =>
        models ? $"{CodemodeDiscovery.CodemodeDescription}\n\n{CodemodeModels.Description}" : CodemodeDiscovery.CodemodeDescription;

    /// <summary>What a script sees of a tool: its declaration (upstream <c>declarationOf</c>). Tools without an output schema resolve to their
    /// text output.</summary>
    public static CodemodeTool DeclarationOf(ToolRegistration tool) => new(tool.Name)
    {
        Description = tool.Description,
        InputSchema = JsonData.Parse(tool.Parameters.ToJson()),
        OutputSchema = tool.StructuredOutputSchema is { } schema ? JsonData.Parse(schema.ToJson()) : TextOutputSchema,
    };

    /// <summary><c>toolSample</c> of a tool: its description and TypeScript declaration (upstream <c>sampleOf</c>).</summary>
    public static string SampleOf(ToolRegistration tool) => CodemodeDeclarations.RenderToolSample(DeclarationOf(tool));

    /// <summary>What <c>api()</c> and the other discovery globals answer from for <paramref name="agent"/> (upstream
    /// <c>discoveryCatalog</c>).</summary>
    public static CodemodeDiscoveryCatalog DiscoveryCatalog(Agent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var namespaces = NamespacesOf(agent.Extensions);
        var tools = agent.Callable
            .Where(tool => !tool.Name.StartsWith(CodemodeModels.InternalPrefix, StringComparison.Ordinal))
            .Select(tool =>
            {
                var declaration = DeclarationOf(tool);
                return new CodemodeDiscoveryTool(declaration.Name, declaration.Description, declaration.InputSchema?.Value, declaration.OutputSchema?.Value)
                {
                    Namespace = namespaces.TryGetValue(tool.Name, out var ns) ? ns.Name : null
                };
            })
            .ToList();
        var declared = DeclaredNamespaces(agent.Extensions)
            .Select(ns => new CodemodeDiscoveryNamespace(ns.Name, ns.Description, ns.Instructions))
            .ToList();
        return new(tools, declared);
    }

    /// <summary>The namespace of each tool the extensions bring, by tool name: its own <see cref="ToolRegistration.Namespace"/>, else
    /// its extension's <see cref="Extension.Namespace"/> (upstream <c>namespacesOf</c>). A tool several extensions name belongs to the
    /// first one's (with none when it and the first declare none).</summary>
    public static IReadOnlyDictionary<string, ToolNamespace> NamespacesOf(IEnumerable<Extension> extensions)
    {
        var namespaces = new Dictionary<string, ToolNamespace>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var extension in extensions)
            foreach (var tool in extension.Tools ?? [])
            {
                if (!seen.Add(tool.Name)) continue;
                if ((tool.Namespace ?? extension.Namespace) is { } found) namespaces[tool.Name] = found;
            }
        return namespaces;
    }

    /// <summary>The namespaces the extensions declare, theirs and their tools' own, by name (the first declaration of a name wins),
    /// sorted by name (upstream <c>declaredNamespaces</c>).</summary>
    public static IReadOnlyList<ToolNamespace> DeclaredNamespaces(IEnumerable<Extension> extensions)
    {
        var byName = new List<ToolNamespace>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Declare(ToolNamespace? found)
        {
            if (found is not null && names.Add(found.Name)) byName.Add(found);
        }
        foreach (var extension in extensions)
        {
            Declare(extension.Namespace);
            foreach (var tool in extension.Tools ?? []) Declare(tool.Namespace);
        }
        return [.. byName.OrderBy(found => found.Name, StringComparer.InvariantCulture)];
    }

    /// <summary>
    /// The <c>codemode</c> section: what the <paramref name="offered"/> tools resolve to in scripts when not text, then the
    /// namespaces and names of <paramref name="tools"/> scripts can call, with declarations within <paramref name="budget"/> (upstream
    /// <c>codemodeSection</c>). Null without any of them.
    /// </summary>
    public static string? Section(IReadOnlyList<ToolRegistration> tools, IReadOnlyList<Extension> extensions, int budget,
        IReadOnlyList<ToolRegistration>? offered = null)
    {
        var namespaces = NamespacesOf(extensions);
        var offeredLine = offered is { Count: > 0 }
            ? CodemodeDiscovery.OfferedToolsLine(offered.Select(tool => (tool.Name, DeclarationOf(tool).OutputSchema?.Value)))
            : null;
        var catalog = new CodemodeDiscoveryCatalog(
            tools.Select(tool =>
            {
                var declaration = DeclarationOf(tool);
                return new CodemodeDiscoveryTool(declaration.Name, declaration.Description, declaration.InputSchema?.Value, declaration.OutputSchema?.Value)
                {
                    Namespace = namespaces.TryGetValue(tool.Name, out var ns) ? ns.Name : null
                };
            }).ToList(),
            DeclaredNamespaces(extensions).Select(ns => new CodemodeDiscoveryNamespace(ns.Name, ns.Description, ns.Instructions)).ToList());
        var body = CodemodeDiscovery.CodemodeSection(catalog, budget);
        var parts = new[] { offeredLine, body }.Where(part => part is not null).ToArray();
        return parts.Length == 0 ? null : string.Join("\n", parts);
    }
}

/// <summary>JavaScript string helpers code mode needs.</summary>
internal static class JsString
{
    /// <summary>JavaScript's <c>String.prototype.trim()</c>.</summary>
    public static string Trim(string value) => Js.Trim(value);

    /// <summary>JavaScript's <c>text.length > max ? text.slice(0, max - 3) + "..." : text</c> (upstream <c>cut</c>).</summary>
    public static string Cut(string text, int max) => text.Length > max ? text[..(max - 3)] + "..." : text;

    /// <summary>The JSON text of a durable JSON value as <c>JSON.stringify</c> prints it.</summary>
    public static string Stringify(JsonValue value) => value.ToJson();
}
