// Pi f9a26365568127461c47a07a37dcb42c140a3ac5 (MIT): packages/coding-agent/src/extensions/codemode/tool.ts and
// packages/coding-agent/src/extensions/codemode/index.ts (readMode, readInlineBudget).
using System.Collections.Immutable;
using System.Text.Json;
using PiSharp.Contracts;
using PiSharp.Contracts.ModelOperations;

namespace PiSharp.Codemode;

/// <summary>settings-manager.ts <c>CodemodeMode</c>: how the codemode tool presents the loadout while it is active.</summary>
public enum CodemodeMode { On, Only }

/// <summary>A tool a script may call, as the session describes it.</summary>
public sealed record CodemodeNestedTool(string Name, string Description, JsonData Parameters)
{
    /// <summary>Tools that declare one resolve to their <c>structuredContent</c>; others to their text.</summary>
    public JsonData? OutputSchema { get; init; }
    public ToolNamespace? Namespace { get; init; }
    public ImmutableArray<string> PromptGuidelines { get; init; } = [];
}

/// <summary>The <c>codemode</c> tool's identity, model-facing description and loadout presentation.</summary>
public static class CodemodeToolDefinition
{
    public const string Name = "codemode";
    /// <summary>Custom entry type holding one script's <c>store()</c> writes: <c>{ set, delete }</c>.</summary>
    public const string StoreEntryType = "codemode-store";
    /// <summary>Default token budget for tool declarations in the <c>codemode</c> section.</summary>
    public const int DefaultInlineBudget = 0;
    private static readonly JsonData TextOutputSchema = JsonData.Parse("""{"type":"string"}""");

    public const string PromptSnippet = "Run JavaScript that calls other tools";
    public static ImmutableArray<string> PromptGuidelines { get; } =
        ["Use codemode to batch independent tool calls (Promise.allSettled), chain them, or filter large output, instead of many separate calls."];

    /// <summary>The tool's parameters (tool.ts codemodeSchema).</summary>
    public static JsonData Parameters => PiSharp.Extensions.Mcp.Discovery.McpDiscoveryToolIdentity.CodemodeSchema;

    /// <summary>Grammar-constrained sampling for capable models: the script as raw text instead of a JSON-escaped string.</summary>
    public static JsonData ConstrainedSampling { get; } = JsonData.Parse(JsonSerializer.Serialize(new
        { type = "grammar", variants = new { openai_lark = CodemodeSource.Grammar } }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

    /// <summary>The reference for scripts. PiSharp resolves it next to the application; see docs/compatibility/codemode-engine.md.</summary>
    public static string DocsPath { get; set; } = Path.Combine(AppContext.BaseDirectory, "docs", "codemode.md");

    /// <summary>tool.ts describeScripts: the fixed part of the codemode tool's description; details live in <see cref="DocsPath"/>.</summary>
    public static string DescribeScripts(bool models = false)
    {
        var reference = $"When a script does not work as described: {DocsPath}.";
        return models
            ? $"{CodemodeDiscovery.CodemodeDescription}\n`models`: classifiers and image generation, described in the same file. {reference}"
            : $"{CodemodeDiscovery.CodemodeDescription}\n{reference}";
    }

    /// <summary>What a script sees of a tool: its description followed by its prompt guidelines. Tools without an output
    /// schema resolve to their text output.</summary>
    public static CodemodeTool ToDeclaration(CodemodeNestedTool tool, IReadOnlyList<string>? guidelines = null)
    {
        var bullets = (guidelines ?? []).Select(Js.Trim).Where(line => line.Length > 0).Select(line => "- " + line).ToList();
        return new(tool.Name)
        {
            Description = bullets.Count > 0 ? $"{Js.Trim(tool.Description)}\n\n{string.Join("\n", bullets)}" : tool.Description,
            InputSchema = tool.Parameters, OutputSchema = tool.OutputSchema ?? TextOutputSchema
        };
    }

    /// <summary>Tools a script may call: every given tool except the codemode tool itself.</summary>
    public static ImmutableArray<CodemodeNestedTool> Callable(IEnumerable<CodemodeNestedTool> tools) => [.. tools.Where(tool => tool.Name != Name)];

    /// <summary>tool.ts <c>directCallError</c>: error text when a direct call names a tool only callable inside scripts.</summary>
    public static string? DirectCallError(string name, ToolLoadout loadout)
    {
        if (loadout.Declared.Any(tool => tool.Name == name)) return null;
        if (!loadout.Callable.Any(tool => tool.Name == name)) return null;
        return $"Tool {name} is not available as a direct tool call: call it from a {Name} script, as `await tools.{CodemodeIdentifier.ToIdentifier(name)}(args)`";
    }

    internal static CodemodeDiscoveryCatalog BuildDiscoveryCatalog(
        IEnumerable<CodemodeNestedTool> tools,
        IReadOnlyDictionary<string, ImmutableArray<string>>? guidelines = null)
    {
        var catalogTools = new List<CodemodeDiscoveryTool>();
        var namespaces = new Dictionary<string, CodemodeDiscoveryNamespace>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            var toolGuidelines = guidelines?.GetValueOrDefault(tool.Name) is { IsDefault: false } lines
                ? lines
                : tool.PromptGuidelines.IsDefault ? [] : tool.PromptGuidelines;
            var declaration = ToDeclaration(tool, toolGuidelines);
            if (tool.Namespace is { } ns && !namespaces.ContainsKey(ns.Name))
                namespaces[ns.Name] = new(ns.Name, ns.Description, ns.Instructions) { Aliases = ns.Aliases };
            catalogTools.Add(new(declaration.Name, declaration.Description, declaration.InputSchema?.Value, declaration.OutputSchema?.Value)
            {
                Namespace = tool.Namespace?.Name
            });
        }
        return new(catalogTools, [.. namespaces.Values]);
    }

    /// <summary>tool.ts <c>createCodemodeSection</c>: the <c>codemode</c> prompt section listing tools without <c>direct</c> exposure
    /// (and in mode <see cref="CodemodeMode.Only"/> active <c>direct</c> tools, whose declarations are hidden). Deferred tools are not
    /// named, only their namespaces.</summary>
    public static string? CreateCodemodeSection(
        IEnumerable<CodemodeNestedTool> tools,
        IReadOnlySet<string> active,
        CodemodeMode mode,
        int budget,
        Func<string, ToolExposure> getExposure,
        IReadOnlyDictionary<string, ImmutableArray<string>>? guidelines = null,
        IReadOnlyList<ToolNamespace>? pending = null)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(active);
        ArgumentNullException.ThrowIfNull(getExposure);
        bool Hidden(CodemodeNestedTool tool) => mode == CodemodeMode.Only && getExposure(tool.Name) == ToolExposure.Direct && active.Contains(tool.Name);
        var listed = Callable(tools).Where(tool => getExposure(tool.Name) is ToolExposure.Codemode or ToolExposure.Deferred || Hidden(tool)).ToList();
        if (listed.Count == 0 && pending is not { Count: > 0 }) return null;
        var catalog = BuildDiscoveryCatalog(listed.Where(tool => getExposure(tool.Name) != ToolExposure.Deferred), guidelines);
        // Include namespaces of deferred tools even though the deferred tools themselves are not listed.
        var namespaces = catalog.Namespaces.ToDictionary(ns => ns.Name, StringComparer.Ordinal);
        foreach (var tool in listed)
            if (tool.Namespace is { } ns && !namespaces.ContainsKey(ns.Name))
                namespaces[ns.Name] = new(ns.Name, ns.Description, ns.Instructions) { Aliases = ns.Aliases };
        foreach (var ns in pending ?? [])
            namespaces.TryAdd(ns.Name, new(ns.Name, ns.Description, ns.Instructions) { Aliases = ns.Aliases, Pending = true });
        var fullCatalog = new CodemodeDiscoveryCatalog(catalog.Tools, [.. namespaces.Values]);
        var inline = listed.Where(Hidden).Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        return CodemodeDiscovery.CodemodeSection(fullCatalog, budget, inline);
    }

    /// <summary>Helper combining <see cref="DescribeScripts"/> with an inline <c>codemodeSection</c> for non-deferred tools.</summary>
    public static string CreateDescription(IEnumerable<CodemodeNestedTool> tools, bool models = false,
        IReadOnlySet<string>? deferred = null, IReadOnlyDictionary<string, ImmutableArray<string>>? guidelines = null, int? inlineBudget = null)
    {
        var intro = DescribeScripts(models);
        var listed = Callable(tools).Where(tool => deferred?.Contains(tool.Name) != true).ToList();
        if (listed.Count == 0) return intro;
        var section = CodemodeDiscovery.CodemodeSection(BuildDiscoveryCatalog(listed, guidelines), inlineBudget ?? DefaultInlineBudget);
        return string.IsNullOrEmpty(section) ? intro : $"{intro}\n\n{section}";
    }

    private static string? DescribeScriptCall(CodemodeNestedTool tool)
    {
        var output = CodemodeDeclarations.DescribeToolOutput(tool.Name, ToDeclaration(tool).OutputSchema?.Value);
        if (output is null) return null;
        return $"{Js.Trim(tool.Description)}\n\nCodemode: `tools.{CodemodeIdentifier.ToIdentifier(tool.Name)}(args)` resolves to {output}.";
    }

    /// <summary>The loadout presentation (tool.ts prepareCodemodeLoadout). <c>on</c>: declared callable tools that do not resolve
    /// to their text say how scripts call them; the <c>codemode</c> section lists only tools without <c>direct</c> exposure.
    /// <c>only</c>: requests leave out the declarations of active <c>direct</c> tools listed in the last <c>codemode</c> section.</summary>
    public static ToolLoadoutChanges PrepareLoadout(ToolLoadout loadout, CodemodeMode mode, bool models, int? inlineBudget,
        Func<ToolLoadoutTool, JsonData?>? outputSchema = null) =>
        PrepareLoadout(loadout, mode, outputSchema, getListedTools: null);

    /// <summary>Overload accepting <paramref name="getListedTools"/> for mode <see cref="CodemodeMode.Only"/>.</summary>
    public static ToolLoadoutChanges PrepareLoadout(ToolLoadout loadout, CodemodeMode mode,
        Func<ToolLoadoutTool, JsonData?>? outputSchema, Func<IReadOnlySet<string>?>? getListedTools)
    {
        ArgumentNullException.ThrowIfNull(loadout);
        CodemodeNestedTool Describe(ToolLoadoutTool tool) => new(tool.Name, tool.Description,
            tool.Declaration.Value.TryGetProperty("parameters", out var parameters) ? JsonData.FromElement(parameters) : JsonData.EmptyObject)
        { Namespace = tool.Namespace, PromptGuidelines = tool.PromptGuidelines, OutputSchema = outputSchema?.Invoke(tool) };
        bool IsDirect(string name) => loadout.GetExposure(name) == ToolExposure.Direct;
        var callableNames = loadout.Callable.Where(tool => tool.Name != Name).Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        var declared = loadout.Declared.Where(tool => callableNames.Contains(tool.Name)).ToList();
        if (mode == CodemodeMode.Only)
        {
            var listed = getListedTools?.Invoke();
            return new()
            {
                HiddenDeclarations = [.. declared
                    .Where(tool => IsDirect(tool.Name) && (listed is null || listed.Contains(tool.Name)))
                    .Select(tool => tool.Name)]
            };
        }
        var descriptions = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (var tool in declared)
            if (DescribeScriptCall(Describe(tool)) is { } text) descriptions[tool.Name] = text;
        return new() { Descriptions = descriptions.ToImmutable() };
    }

    /// <summary>Codemode waits at the actual tool call or lookup.</summary>
    public static ToolReach GetScriptReach(JsonData input) => PiSharp.Extensions.Mcp.Discovery.McpDiscoveryToolIdentity.CodemodeReach(input);

    /// <summary>index.ts readMode/readInlineBudget over the effective settings (<c>codemode.mode</c>, <c>codemode.inlineBudget</c>).</summary>
    public static (CodemodeMode Mode, int? InlineBudget) ReadSettings(JsonElement? settings)
    {
        if (settings is not { ValueKind: JsonValueKind.Object } values || !values.TryGetProperty("codemode", out var codemode) || codemode.ValueKind != JsonValueKind.Object)
            return (CodemodeMode.On, null);
        var mode = codemode.TryGetProperty("mode", out var configured) && configured.ValueKind == JsonValueKind.String && configured.GetString() == "only"
            ? CodemodeMode.Only : CodemodeMode.On;
        int? budget = codemode.TryGetProperty("inlineBudget", out var value) && value.ValueKind == JsonValueKind.Number &&
            double.IsFinite(value.GetDouble()) && value.GetDouble() >= 0 ? (int)Math.Min(int.MaxValue, Math.Floor(value.GetDouble())) : null;
        return (mode, budget);
    }
}
