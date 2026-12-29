// Pi 23b38e60d3506a7fefc2b31db65e680f4d7a8350 (MIT): packages/codemode/src/discovery.ts and packages/codemode/src/names.ts
// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): packages/codemode/src/discovery.ts.
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Contracts;
using PiSharp.Extensions.Mcp.Configuration;
using PiSharp.Extensions.Mcp.Discovery;

namespace PiSharp.Codemode;

/// <summary>A tool in a <see cref="CodemodeDiscoveryCatalog"/>: its declaration and the name of its namespace.</summary>
public sealed record CodemodeDiscoveryTool(
    string Name,
    string? Description = null,
    JsonElement? InputSchema = null,
    JsonElement? OutputSchema = null)
{
    public string? Namespace { get; init; }
}

/// <summary>A namespace in a <see cref="CodemodeDiscoveryCatalog"/>. <see cref="Aliases"/> are other names scripts may look it up by.</summary>
public sealed record CodemodeDiscoveryNamespace(
    string Name,
    string? Description = null,
    string? Instructions = null)
{
    public bool Pending { get; init; }
    public ImmutableArray<string> Aliases { get; init; } = [];
}

/// <summary>What the discovery globals answer from: the tools a script can call and the namespaces they belong to.</summary>
public sealed record CodemodeDiscoveryCatalog(
    IReadOnlyList<CodemodeDiscoveryTool> Tools,
    IReadOnlyList<CodemodeDiscoveryNamespace> Namespaces);

/// <summary>Tool discovery for code mode hosts: <c>CODEMODE_DESCRIPTION</c>, the <c>codemode</c> prompt section,
/// <c>offeredToolsLine</c>, <c>searchCatalog()</c>, and the <c>api()</c>/<c>searchTools()</c>/<c>describeTool()</c>/
/// <c>describeNamespace()</c> discovery globals.</summary>
public static partial class CodemodeDiscovery
{
    /// <summary>The discovery globals <see cref="Discover"/> answers, called with spread arguments.</summary>
    public static ImmutableArray<string> DiscoveryGlobals { get; } = ["api", "searchTools", "describeTool", "describeNamespace"];

    /// <summary>The code mode tool's description, the same for every conversation: the script environment and <c>api()</c>.
    /// Hosts append their extras (the <c>models</c> API, a docs path) and list the tools in the <c>codemode</c> prompt section.</summary>
    public const string CodemodeDescription =
        "Run JavaScript in a sandbox: the input is the raw body of an async function (not JSON, no code fence). Tools are `await tools.<name>(args)`: the tools you are offered, and the tools and namespaces in the `codemode` section. Calls resolve to JSON values, or text for tools without an output type, and reject on failure, unless a tool with an output type resolves with a value reporting it (check its fields). Only what you `return` or `text()` comes back, so filter, join and count inside the script. The sandbox is plain JavaScript without Node or browser APIs (no `process`, `require`, `fs`, `fetch` or timers): reach files, commands and the network through tools.\n" +
        "Before first use, `return await api(...)` shows APIs: a namespace (signatures, or its tool names when it is large), tools by name (with their whole documentation), or `{ query: \"what you want to do\", namespace? }` to search. Ask for everything you need in one call; \"\u2026\" marks text cut short.\n" +
        "Also: `console.log()`, `image(dataUrlOrImageBlock)`, `exit()`, `store(key, value)`/`load(key)` across calls, an optional first line `// @options: {\"max_output_tokens\": 10000, \"timeout_ms\": 60000}`.";

    private const int DefaultSearchLimit = 8;
    private const int CharsPerToken = 4;
    private const int NamespaceLinesChars = 4096;
    private const int MaxNameMatches = 5;
    private const int ApiSearchLimit = 6;
    private const int FullSearchHits = 2;
    private const int NamespaceBudget = 6000;
    private const int InstructionsChars = 400;
    private const int HitDescriptionChars = 600;
    private const int NoteChars = 120;
    private const int OutlineDepth = 2;
    private const int MaxRefExpansions = 32;

    private static readonly JsonSerializerOptions Relaxed = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [GeneratedRegex(@"^(?:[^.\n]|\.(?=\S))*\.?")]
    private static partial Regex FirstSentenceRegex();

    [GeneratedRegex(@"^[A-Za-z_$][A-Za-z0-9_$]*$")]
    private static partial Regex JsIdentifierRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\r?\n")]
    private static partial Regex LineBreakRegex();

    private static CodemodeTool ToCodemodeTool(CodemodeDiscoveryTool tool) => new(tool.Name)
    {
        Description = tool.Description,
        InputSchema = tool.InputSchema is { } input ? JsonData.FromElement(input) : null,
        OutputSchema = tool.OutputSchema is { } output ? JsonData.FromElement(output) : null
    };

    /// <summary>Answer a call of discovery global <paramref name="global"/> with the script's arguments
    /// <paramref name="args"/>. Throws for invalid arguments.</summary>
    public static JsonData? Discover(CodemodeDiscoveryCatalog catalog, string global, IReadOnlyList<JsonElement> args)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(global);
        ArgumentNullException.ThrowIfNull(args);
        return global switch
        {
            "api" => JsonData.Parse(Js.Stringify(AnswerApi(catalog, FlattenOnce(args)))),
            "searchTools" => ToJson(SearchTools(catalog, args)),
            "describeTool" => DescribeTool(catalog, args.Count > 0 ? args[0] : default) is { } sample
                ? JsonData.Parse(Js.Stringify(sample))
                : null,
            "describeNamespace" => DescribeNamespace(catalog, args.Count > 0 ? args[0] : default),
            _ => throw new ArgumentOutOfRangeException(nameof(global), global, "Unknown discovery global.")
        };
    }

    private sealed record SectionEntry(string Name, string Text, int Cost);

    /// <summary>The <c>codemode</c> prompt section: the names of the catalog's tools without a namespace, then the catalog's namespaces
    /// by name, one line each with its description. Declarations follow (tools without a namespace first, then each namespace's under
    /// its line) as far as <paramref name="budget"/> (estimated tokens) allows, and always for the tools in <paramref name="inline"/>;
    /// a tool shown with its declaration is not named. Returns null when there are no tools and no namespaces.</summary>
    public static string? CodemodeSection(CodemodeDiscoveryCatalog catalog, int budget, IReadOnlySet<string>? inline = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (catalog.Tools.Count == 0 && catalog.Namespaces.Count == 0) return null;
        inline ??= new HashSet<string>(StringComparer.Ordinal);
        var namespaces = catalog.Namespaces.OrderBy(ns => ns.Name, StringComparer.InvariantCulture).ToList();
        var ungrouped = new List<SectionEntry>();
        var groups = namespaces.ToDictionary(ns => ns.Name, _ => new List<SectionEntry>(), StringComparer.Ordinal);
        foreach (var tool in catalog.Tools)
        {
            var id = CodemodeIdentifier.ToIdentifier(tool.Name);
            var heading = id == tool.Name ? $"### `{id}`" : $"### `{id}` (`{tool.Name}`)";
            var text = $"{heading}\n{Js.Trim(CodemodeDeclarations.RenderToolSample(ToCodemodeTool(tool)))}";
            var group = tool.Namespace is not null && groups.TryGetValue(tool.Namespace, out var existing) ? existing : ungrouped;
            group.Add(new(tool.Name, text, (int)Math.Ceiling(text.Length / (double)CharsPerToken)));
        }

        var allGroups = new List<List<SectionEntry>> { ungrouped };
        allGroups.AddRange(namespaces.Select(ns => groups[ns.Name]));
        var budgeted = allGroups.Select(entries => entries.Where(entry => !inline.Contains(entry.Name)).ToList()).ToList();
        var shown = SelectDeclarations(budgeted, budget);
        foreach (var name in inline) shown.Add(name);

        IEnumerable<string> Declarations(IEnumerable<SectionEntry> entries) =>
            entries.Where(entry => shown.Contains(entry.Name)).Select(entry => $"\n{entry.Text}\n");

        var lines = Declarations(ungrouped).ToList();
        var unlisted = ungrouped.Where(entry => !shown.Contains(entry.Name)).ToList();
        if (unlisted.Count > 0)
            lines.Add($"Tools scripts can call: {string.Join(", ", unlisted.Select(entry => CodemodeIdentifier.ToIdentifier(entry.Name)))}");
        if (namespaces.Count > 0)
            lines.Add("Namespaces of tools scripts can call; a namespace is not a tool, api(\"<namespace>\") shows its tools:");
        var namesChars = namespaces.Sum(ns => ns.Name.Length + 3);
        var perLine = (int)Math.Floor((NamespaceLinesChars - namesChars) / (double)Math.Max(namespaces.Count, 1)) - 2;
        foreach (var ns in namespaces)
        {
            var whole = WhitespaceRegex().Replace(Js.Trim(ns.Description ?? ""), " ");
            var summary = whole.Length <= perLine
                ? whole
                : perLine > 1
                    ? $"{whole[..(perLine - 1)].TrimEnd()}\u2026"
                    : "";
            var note = ns.Pending && groups[ns.Name].Count == 0 ? $" ({PendingNote})" : "";
            lines.Add($"- {ns.Name}{note}{(summary.Length > 0 ? $": {summary}" : "")}");
            lines.AddRange(Declarations(groups[ns.Name]));
        }
        return string.Join("\n", lines);
    }

    /// <summary>What the tools the model is offered resolve to in scripts, in one line, for hosts whose tool declarations do not say it:
    /// <c>In scripts, the tools you are offered resolve to text, except: `tools.bash()` to `{ output, exit_code }`.</c>
    /// Tools that resolve to their text are left out; tools whose results look the same share one entry. Null when every tool resolves
    /// to text.</summary>
    public static string? OfferedToolsLine(IEnumerable<(string Name, JsonElement? OutputSchema)> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var callsByShape = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var shapeOrder = new List<string>();
        foreach (var (name, outputSchema) in tools)
        {
            var shape = CodemodeDeclarations.DescribeToolOutput(name, outputSchema);
            if (shape is null) continue;
            if (!callsByShape.TryGetValue(shape, out var calls))
            {
                calls = [];
                callsByShape[shape] = calls;
                shapeOrder.Add(shape);
            }
            calls.Add($"`tools.{CodemodeIdentifier.ToIdentifier(name)}()`");
        }
        if (shapeOrder.Count == 0) return null;
        var entries = shapeOrder.Select(shape => $"{string.Join(", ", callsByShape[shape])} to {shape}");
        return $"In scripts, the tools you are offered resolve to text, except: {string.Join("; ", entries)}.";
    }

    /// <summary>The <paramref name="limit"/> best matches for <paramref name="query"/> among the catalog's tools, best first (BM25 over
    /// names, descriptions, parameters and namespace text), among the tools of <paramref name="within"/> when given. Within one namespace
    /// its text is left out so every tool in it is not equally matched.</summary>
    public static IReadOnlyList<CodemodeDiscoveryTool> SearchCatalog(
        CodemodeDiscoveryCatalog catalog,
        string query,
        int limit,
        IReadOnlyList<CodemodeDiscoveryNamespace>? within = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(query);
        var namespaces = new Dictionary<string, CodemodeDiscoveryNamespace>(StringComparer.Ordinal);
        foreach (var ns in catalog.Namespaces) namespaces.TryAdd(ns.Name, ns);
        var withinNames = within?.Select(ns => ns.Name).ToHashSet(StringComparer.Ordinal);
        var pool = withinNames is null
            ? catalog.Tools
            : catalog.Tools.Where(tool => tool.Namespace is not null && withinNames.Contains(tool.Namespace)).ToList();
        var documents = new List<ToolSearchDocument>(pool.Count);
        var byName = new Dictionary<string, CodemodeDiscoveryTool>(StringComparer.Ordinal);
        foreach (var tool in pool)
        {
            byName.TryAdd(tool.Name, tool);
            var ns = within is null && tool.Namespace is not null && namespaces.TryGetValue(tool.Namespace, out var found)
                ? new ToolNamespace(found.Name, found.Description) { Instructions = found.Instructions, Aliases = found.Aliases }
                : null;
            var parameters = tool.InputSchema ?? EmptyObjectElement;
            documents.Add(ToolSearch.CreateDocument(tool.Name, tool.Description ?? "", parameters, ns));
        }
        return new Bm25Ranker().Rank(query, documents, limit).Select(match => byName[match.Name]).ToList();
    }

    private static readonly JsonElement EmptyObjectElement = JsonData.EmptyObject.Value;

    private static HashSet<string> SelectDeclarations(IReadOnlyList<IReadOnlyList<SectionEntry>> groups, int budget)
    {
        var queues = groups.Select(entries => new Queue<SectionEntry>(entries.OrderBy(entry => entry.Cost))).ToList();
        var shown = new HashSet<string>(StringComparer.Ordinal);
        long remaining = budget;
        var active = queues.Where(queue => queue.Count > 0).ToList();
        while (active.Count > 0)
            active = active.Where(queue =>
            {
                var next = queue.Peek();
                if (next.Cost > remaining) return false;
                remaining -= next.Cost;
                shown.Add(next.Name);
                queue.Dequeue();
                return queue.Count > 0;
            }).ToList();
        return shown;
    }

    private static JsonData ToJson(object value) => JsonData.Parse(JsonSerializer.Serialize(value, Relaxed));

    private static object[] SearchTools(CodemodeDiscoveryCatalog catalog, IReadOnlyList<JsonElement> args)
    {
        var query = args.Count > 0 ? args[0] : default;
        var options = args.Count > 1 ? args[1] : default;
        if (query.ValueKind != JsonValueKind.String) throw new InvalidOperationException("searchTools() expects a query string");
        var limit = DefaultSearchLimit;
        if (options.ValueKind == JsonValueKind.Object && options.TryGetProperty("limit", out var limitValue) &&
            limitValue.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            if (limitValue.ValueKind != JsonValueKind.Number || limitValue.GetDouble() is var n && (Math.Floor(n) != n || n <= 0))
                throw new InvalidOperationException("searchTools() limit must be a positive integer");
            limit = limitValue.GetDouble() >= int.MaxValue ? int.MaxValue : (int)limitValue.GetDouble();
        }
        string? ns = null;
        if (options.ValueKind == JsonValueKind.Object && options.TryGetProperty("namespace", out var nsValue) &&
            nsValue.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            if (nsValue.ValueKind != JsonValueKind.String) throw new InvalidOperationException("searchTools() namespace must be a string");
            ns = nsValue.GetString();
        }
        var within = !string.IsNullOrEmpty(ns) ? FindNamespaces(catalog, ns) : null;
        return SearchCatalog(catalog, query.GetString()!, limit, within)
            .Select(tool => (object)new
            {
                name = CodemodeIdentifier.ToIdentifier(tool.Name),
                description = CodemodeDeclarations.RenderToolSample(ToCodemodeTool(tool))
            })
            .ToArray();
    }

    private static string? DescribeTool(CodemodeDiscoveryCatalog catalog, JsonElement nameElement)
    {
        if (nameElement.ValueKind != JsonValueKind.String) throw new InvalidOperationException("describeTool() expects a tool name");
        var name = nameElement.GetString()!;
        var tool = catalog.Tools.FirstOrDefault(candidate =>
            candidate.Name == name || CodemodeIdentifier.ToIdentifier(candidate.Name) == name);
        return tool is null ? null : CodemodeDeclarations.RenderToolSample(ToCodemodeTool(tool));
    }

    private static JsonData? DescribeNamespace(CodemodeDiscoveryCatalog catalog, JsonElement nameElement)
    {
        if (nameElement.ValueKind != JsonValueKind.String) throw new InvalidOperationException("describeNamespace() expects a namespace name");
        var name = nameElement.GetString()!;
        var id = CodemodeIdentifier.ToIdentifier(name);
        var ns = catalog.Namespaces.FirstOrDefault(candidate =>
            new[] { candidate.Name }.Concat(candidate.Aliases)
                .Any(alias => alias == name || CodemodeIdentifier.ToIdentifier(alias) == id));
        if (ns is null) return null;
        var result = new JsonObject { ["name"] = ns.Name };
        if (!string.IsNullOrEmpty(ns.Description)) result["description"] = ns.Description;
        if (!string.IsNullOrEmpty(ns.Instructions)) result["instructions"] = ns.Instructions;
        result["tools"] = new JsonArray([.. ToolsOf(catalog, ns).Select(tool => (JsonNode)CodemodeIdentifier.ToIdentifier(tool.Name))]);
        return JsonData.Parse(result.ToJsonString(Relaxed));
    }

    private static IReadOnlyList<JsonElement> FlattenOnce(IReadOnlyList<JsonElement> args)
    {
        var flat = new List<JsonElement>(args.Count);
        foreach (var arg in args)
        {
            if (arg.ValueKind == JsonValueKind.Array)
                foreach (var inner in arg.EnumerateArray()) flat.Add(inner);
            else
                flat.Add(arg);
        }
        return flat;
    }

    private static IReadOnlyList<CodemodeDiscoveryTool> ToolsOf(CodemodeDiscoveryCatalog catalog, CodemodeDiscoveryNamespace ns) =>
        catalog.Tools.Where(tool => tool.Namespace == ns.Name).ToList();

    private static string LooseName(string name)
    {
        var replaced = Js.Trim(name).Replace(".", "__", StringComparison.Ordinal).Replace("/", "__", StringComparison.Ordinal);
        var lower = CodemodeIdentifier.ToIdentifier(replaced).ToLowerInvariant();
        return lower.StartsWith("mcp__", StringComparison.Ordinal) ? lower["mcp__".Length..] : lower;
    }

    private const string PendingNote = "connecting: its tools are not listed yet; a call to one by name waits for it";

    public static string? PendingNamespaceOf(string name, IEnumerable<string> namespaces) =>
        namespaces.Where(ns => name.StartsWith(ns + "__", StringComparison.Ordinal)).MaxBy(ns => ns.Length);

    public static IEnumerable<string> NamedNamespaces(IEnumerable<CodemodeDiscoveryNamespace> namespaces, string global, JsonElement[] args)
    {
        static JsonElement Scope(JsonElement value) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty("namespace", out var scope) ? scope : default;
        IEnumerable<JsonElement> names = global switch
        {
            "api" => args.SelectMany(arg => arg.ValueKind == JsonValueKind.Array ? arg.EnumerateArray().ToArray() : new[] { arg })
                .Select(arg => arg.ValueKind == JsonValueKind.Object ? Scope(arg) : arg),
            "searchTools" => [Scope(args.ElementAtOrDefault(1))],
            "describeNamespace" or "describeTool" => [args.FirstOrDefault()],
            _ => []
        };
        var wanted = names.Where(arg => arg.ValueKind == JsonValueKind.String).Select(arg => LooseName(arg.GetString()!)).ToArray();
        return namespaces.Where(ns => ns.Aliases.Prepend(ns.Name).Select(LooseName).Any(alias =>
            wanted.Any(name => name == alias || name.StartsWith(alias + "__", StringComparison.Ordinal)))).Select(ns => ns.Name);
    }

    private static List<CodemodeDiscoveryNamespace> FindNamespaces(CodemodeDiscoveryCatalog catalog, string name)
    {
        var wanted = LooseName(name);
        return catalog.Namespaces.Where(ns =>
            new[] { ns.Name }.Concat(ns.Aliases).Any(alias => LooseName(alias) == wanted)).ToList();
    }

    private static List<CodemodeDiscoveryTool> FindTools(CodemodeDiscoveryCatalog catalog, string name)
    {
        var wanted = LooseName(name);
        var named = catalog.Tools.Where(tool => LooseName(tool.Name) == wanted).ToList();
        if (named.Count > 0) return named;
        var prefixed = catalog.Tools.Where(tool =>
            tool.Namespace is not null && wanted == $"{LooseName(tool.Namespace)}__{LooseName(tool.Name)}").ToList();
        if (prefixed.Count > 0) return prefixed;
        return catalog.Tools.Where(tool => LooseName(tool.Name).EndsWith($"__{wanted}", StringComparison.Ordinal))
            .Take(MaxNameMatches).ToList();
    }

    private static string JsScalarToString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Null => "null",
        JsonValueKind.Undefined => "undefined",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Number => Js.Number(value.GetDouble()),
        _ => value.GetRawText()
    };

    private static string AnswerApi(CodemodeDiscoveryCatalog catalog, IReadOnlyList<JsonElement> args)
    {
        var answer = new Answer(catalog);
        foreach (var arg in args)
        {
            if (arg.ValueKind == JsonValueKind.Object)
            {
                var query = arg.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String ? Js.Trim(q.GetString()!) : "";
                var ns = arg.TryGetProperty("namespace", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                var limit = arg.TryGetProperty("limit", out var l) && l.ValueKind == JsonValueKind.Number && l.GetDouble() is var lv && lv > 0
                    ? lv >= int.MaxValue ? int.MaxValue : (int)Math.Ceiling(lv)
                    : ApiSearchLimit;
                if (query.Length > 0) answer.Search(query, ns, limit);
                else if (ns is not null) answer.Namespace(ns);
                else answer.Line("// api() takes tool and namespace names, { query, namespace?, limit? } and { namespace }");
                continue;
            }
            var name = JsScalarToString(arg);
            var namespaces = FindNamespaces(catalog, name);
            if (namespaces.Count > 0)
            {
                foreach (var ns in namespaces) answer.NamespaceView(ns);
                continue;
            }
            var tools = FindTools(catalog, name);
            if (tools.Count > 0) answer.Tools(tools);
            else
            {
                answer.Line($"// no namespace or tool named \"{name}\"; searching instead");
                answer.Search(name, null, ApiSearchLimit);
            }
        }
        return answer.Text();
    }

    private enum Detail { Summary, Hit, Full }

    private sealed class Answer(CodemodeDiscoveryCatalog catalog)
    {
        private readonly List<string> blocks = [];
        private readonly HashSet<string> headers = new(StringComparer.Ordinal);
        private TypeWriter types = new();

        public void Line(string text) => blocks.Add(text);

        public void Namespace(string name)
        {
            var namespaces = FindNamespaces(catalog, name);
            if (namespaces.Count == 0) Line($"// no namespace named \"{name}\"");
            foreach (var ns in namespaces) NamespaceView(ns);
        }

        public void NamespaceView(CodemodeDiscoveryNamespace ns)
        {
            if (Fitting(ns, Detail.Full) || Fitting(ns, Detail.Summary)) return;
            var tools = ToolsOf(catalog, ns);
            var hdr = Header(ns.Name);
            var prefix = $"{ns.Name}__";
            var names = tools.Select(tool => tool.Name.StartsWith(prefix, StringComparison.Ordinal) ? tool.Name[prefix.Length..] : tool.Name).ToList();
            var called = tools.All(tool => tool.Name.StartsWith(prefix, StringComparison.Ordinal))
                ? $", called as tools.{CodemodeIdentifier.ToIdentifier(prefix)}<name>(args)"
                : "";
            var examples = string.Join(", ", names.Take(2).Select(Js.Stringify));
            var lines = new List<string>();
            if (hdr.Length > 0) lines.Add(hdr);
            lines.Add($"// {tools.Count} tools{called}. Signatures, several names at once: api({examples}); search: api({{ query: \"what you want to do\", namespace: \"{ns.Name}\" }}).");
            lines.Add(string.Join(", ", names));
            blocks.Add(string.Join("\n", lines.Where(line => line.Length > 0)));
        }

        private bool Fitting(CodemodeDiscoveryNamespace ns, Detail detail)
        {
            var fork = types.Fork();
            var shown = headers.Contains(ns.Name);
            var rendered = ToolsOf(catalog, ns).Select(tool => Signature(tool, detail, fork));
            var parts = new List<string>();
            var hdr = Header(ns.Name);
            if (hdr.Length > 0) parts.Add(hdr);
            parts.AddRange(rendered);
            var text = string.Join("\n", parts.Where(part => part.Length > 0));
            if (text.Length > NamespaceBudget)
            {
                if (!shown) headers.Remove(ns.Name);
                return false;
            }
            types = fork;
            blocks.Add(text);
            return true;
        }

        public void Tools(IReadOnlyList<CodemodeDiscoveryTool> tools)
        {
            blocks.Add(string.Join("\n", tools.Select(tool =>
            {
                var hdr = Header(tool.Namespace);
                var sig = Signature(tool, Detail.Full, types);
                return hdr.Length > 0 ? $"{hdr}\n{sig}" : sig;
            })));
        }

        public void Search(string query, string? ns, int limit)
        {
            var within = ns is null ? null : FindNamespaces(catalog, ns);
            if (within is { Count: > 0 })
            {
                var probe = new Answer(catalog);
                if (within.All(candidate => probe.Fitting(candidate, Detail.Full)))
                {
                    foreach (var candidate in within) Fitting(candidate, Detail.Full);
                    return;
                }
            }
            var connecting = (within ?? catalog.Namespaces).Where(entry => entry.Pending && ToolsOf(catalog, entry).Count == 0).Select(entry => entry.Name);
            var skipped = string.Join(", ", connecting);
            if (skipped.Length > 0) Line($"// not searched, still connecting: {skipped}; look again in a later script, or call a tool by name");
            var where = ns is null ? "" : $" in {ns}";
            var found = within is { Count: 0 } || query.Length == 0 ? [] : SearchCatalog(catalog, query, limit, within);
            if (found.Count == 0)
            {
                Line(within is { Count: 0 } ? $"// no namespace named \"{ns}\"" : $"// nothing matches \"{query}\"{where}");
                return;
            }
            var lines = new List<string> { $"// best matches for \"{query}\"{where}" };
            for (var index = 0; index < found.Count; index++)
            {
                var tool = found[index];
                var hdr = index < FullSearchHits ? Header(tool.Namespace) : "";
                if (hdr.Length > 0) lines.Add(hdr);
                lines.Add(index < FullSearchHits ? Signature(tool, Detail.Hit, types) : Brief(tool));
            }
            if (found.Count > FullSearchHits) lines.Add("// full signatures: api(\"<name>\")");
            blocks.Add(string.Join("\n", lines));
        }

        private string Header(string? name)
        {
            if (name is null || !headers.Add(name)) return "";
            var ns = catalog.Namespaces.FirstOrDefault(entry => entry.Name == name);
            if (ns is { Pending: true } && ToolsOf(catalog, ns).Count == 0) return $"// {name} ({PendingNote})";
            var instructions = ns?.Instructions;
            var text = instructions is null ? "" : Js.Trim(WhitespaceRegex().Replace(instructions, " "));
            if (text.Length == 0) return $"// {name}";
            if (text.Length > InstructionsChars) return $"// {name} (instructions: describeNamespace(\"{name}\"))";
            return $"// {name}\n// {Comment(text)}";
        }

        public string Text() => string.Join("\n\n", types.Declarations().Concat(blocks));
    }

    private static string Signature(CodemodeDiscoveryTool tool, Detail detail, TypeWriter types)
    {
        var description = Js.Trim(tool.Description ?? "");
        var first = FirstSentence(description);
        var whole = detail == Detail.Full || detail == Detail.Hit && description.Length <= HitDescriptionChars;
        var lines = whole
            ? LineBreakRegex().Split(description)
            : [first.Length < description.Length ? $"{first} \u2026" : first];
        var typeDetail = detail == Detail.Full ? NotesMode.Whole : NotesMode.Short;
        var summaryOutline = detail != Detail.Full;
        var input = tool.InputSchema is { } inputSchema ? types.Render(inputSchema, typeDetail, outline: false) : "unknown";
        var output = tool.OutputSchema is { } outputSchema ? types.Render(outputSchema, detail == Detail.Full ? NotesMode.Whole : NotesMode.None, outline: summaryOutline) : "unknown";
        var parts = lines.Where(line => Js.Trim(line).Length > 0).Select(line => $"// {Comment(line)}").ToList();
        parts.Add($"tools.{CodemodeIdentifier.ToIdentifier(tool.Name)}(args: {input}): Promise<{output}>;");
        return string.Join("\n", parts);
    }

    private static string Brief(CodemodeDiscoveryTool tool)
    {
        var schema = tool.InputSchema is { ValueKind: JsonValueKind.Object } obj ? obj : default;
        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array)
            foreach (var entry in req.EnumerateArray())
                if (entry.ValueKind == JsonValueKind.String) required.Add(entry.GetString()!);
        var paramNames = schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object
            ? Properties(props).Select(pair => required.Contains(pair.Key) ? pair.Key : $"{pair.Key}?")
            : [];
        return $"{CodemodeIdentifier.ToIdentifier(tool.Name)}({string.Join(", ", paramNames)}) \u2014 {FirstSentence(Js.Trim(tool.Description ?? ""))}";
    }

    private static string FirstSentence(string text) => Js.Trim(FirstSentenceRegex().Match(text).Value);

    private static string Comment(string text) => text.Replace("*/", "*\\/", StringComparison.Ordinal);

    private static List<KeyValuePair<string, JsonElement>> Properties(JsonElement value)
    {
        var properties = new List<KeyValuePair<string, JsonElement>>();
        foreach (var property in value.EnumerateObject())
        {
            var index = properties.FindIndex(entry => entry.Key == property.Name);
            if (index >= 0) properties[index] = new(property.Name, property.Value);
            else properties.Add(new(property.Name, property.Value));
        }
        return properties;
    }

    private enum NotesMode { Whole, Short, None }

    private sealed class RenderContext(JsonElement root, NotesMode notes, int depthLimit)
    {
        public JsonElement Root { get; } = root;
        public HashSet<string> Resolving { get; } = new(StringComparer.Ordinal);
        public int Expansions { get; set; }
        public NotesMode Notes { get; } = notes;
        public int DepthLimit { get; } = depthLimit;
    }

    private sealed class TypeWriter
    {
        private readonly Dictionary<string, (string SchemaRaw, NotesMode Notes, string Text)> named = new(StringComparer.Ordinal);
        private readonly List<string> order = [];

        public TypeWriter Fork()
        {
            var copy = new TypeWriter();
            foreach (var name in order)
            {
                copy.order.Add(name);
                copy.named[name] = named[name];
            }
            return copy;
        }

        public IEnumerable<string> Declarations() => order.Select(name => $"type {name} = {named[name].Text};");

        public string Render(JsonElement schema, NotesMode notes, bool outline)
        {
            var context = new RenderContext(schema, notes, outline ? OutlineDepth : int.MaxValue);
            return Type(schema, 0, context);
        }

        private string Type(JsonElement schema, int depth, RenderContext context, string? typeOverride = null)
        {
            if (schema.ValueKind == JsonValueKind.True || schema.ValueKind == JsonValueKind.Undefined) return "unknown";
            if (schema.ValueKind == JsonValueKind.False) return "never";
            if (schema.ValueKind != JsonValueKind.Object) return "unknown";
            if (typeOverride is null && Get(schema, "$ref", out var refValue) && refValue.ValueKind == JsonValueKind.String)
                return Reference(refValue.GetString()!, depth, context);
            if (typeOverride is null && Get(schema, "const", out var constant))
                return Js.Stringify(constant);
            if (typeOverride is null && Get(schema, "enum", out var enumValues) && enumValues.ValueKind == JsonValueKind.Array)
                return Union(enumValues.EnumerateArray().Select(Js.Stringify));
            if (typeOverride is null)
            {
                var variants = Get(schema, "anyOf", out var anyOf) && anyOf.ValueKind == JsonValueKind.Array ? anyOf
                    : Get(schema, "oneOf", out var oneOf) && oneOf.ValueKind == JsonValueKind.Array ? oneOf
                    : default;
                if (variants.ValueKind == JsonValueKind.Array)
                    return Union(variants.EnumerateArray().Select(variant => Type(variant, depth, context)));
                if (Get(schema, "allOf", out var allOf) && allOf.ValueKind == JsonValueKind.Array)
                {
                    var parts = allOf.EnumerateArray().Select(part => Type(part, depth, context)).Where(part => part != "unknown").ToList();
                    return parts.Count == 0
                        ? "unknown"
                        : string.Join(" & ", parts.Select(part => part.Contains(" | ", StringComparison.Ordinal) ? $"({part})" : part));
                }
            }

            string? typeName = typeOverride;
            if (typeName is null && Get(schema, "type", out var typeValue))
            {
                if (typeValue.ValueKind == JsonValueKind.Array)
                    return Union(typeValue.EnumerateArray()
                        .Where(entry => entry.ValueKind == JsonValueKind.String)
                        .Select(entry => Type(schema, depth, context, entry.GetString())));
                if (typeValue.ValueKind == JsonValueKind.String) typeName = typeValue.GetString();
            }

            switch (typeName)
            {
                case "string": return "string";
                case "number":
                case "integer": return "number";
                case "boolean": return "boolean";
                case "null": return "null";
                case "array":
                {
                    var hasItems = Get(schema, "items", out var items);
                    var item = !hasItems || items.ValueKind == JsonValueKind.Array ? "unknown" : Type(items, depth, context);
                    return IsCompound(item) ? $"({item})[]" : $"{item}[]";
                }
                case "object": return Object(schema, depth, context);
                case null:
                    if (Get(schema, "properties", out var props) && props.ValueKind == JsonValueKind.Object ||
                        Get(schema, "additionalProperties", out _))
                        return Object(schema, depth, context);
                    if (Get(schema, "items", out _)) return Type(schema, depth, context, "array");
                    return "unknown";
                default: return "unknown";
            }
        }

        private string Reference(string reference, int depth, RenderContext context)
        {
            if (context.Resolving.Contains(reference) || context.Expansions >= MaxRefExpansions) return "unknown";
            if (CodemodeDeclarations.ResolveSchemaRef(reference, context.Root) is not { } target) return "unknown";
            context.Expansions++;
            context.Resolving.Add(reference);
            try { return Type(target, depth, context); }
            finally { context.Resolving.Remove(reference); }
        }

        private string Object(JsonElement schema, int depth, RenderContext context)
        {
            var hasProps = Get(schema, "properties", out var propsElement) && propsElement.ValueKind == JsonValueKind.Object;
            var properties = hasProps ? Properties(propsElement) : [];
            if (properties.Count == 0)
            {
                if (Get(schema, "additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.Object)
                    return $"Record<string, {Type(additional, depth + 1, context)}>";
                return hasProps && (!Get(schema, "additionalProperties", out var addVal) || addVal.ValueKind != JsonValueKind.True) ? "{}" : "object";
            }
            if (depth >= context.DepthLimit) return "{\u2026}";
            var title = depth > 0 && context.DepthLimit == int.MaxValue &&
                Get(schema, "title", out var titleVal) && titleVal.ValueKind == JsonValueKind.String &&
                JsIdentifierRegex().IsMatch(titleVal.GetString()!)
                ? titleVal.GetString()
                : null;
            var schemaRaw = title is null ? null : schema.GetRawText();
            var hasDeclared = false;
            if (title is not null && named.TryGetValue(title, out var declared))
            {
                hasDeclared = true;
                if (declared.SchemaRaw == schemaRaw && declared.Notes == context.Notes) return title;
            }

            var required = new HashSet<string>(StringComparer.Ordinal);
            if (Get(schema, "required", out var reqList) && reqList.ValueKind == JsonValueKind.Array)
                foreach (var name in reqList.EnumerateArray())
                    if (name.ValueKind == JsonValueKind.String) required.Add(name.GetString()!);

            var members = properties.Select(pair =>
            {
                var key = JsIdentifierRegex().IsMatch(pair.Key) ? pair.Key : Js.Stringify(pair.Key);
                var optional = required.Contains(pair.Key) ? "" : "?";
                return $"{key}{optional}: {Type(pair.Value, depth + 1, context)}{Note(pair.Value, context)}";
            });
            var text = $"{{ {string.Join("; ", members)} }}";
            if (title is null || hasDeclared) return text;
            order.Add(title);
            named[title] = (schemaRaw!, context.Notes, text);
            return title;
        }
    }

    private static bool Get(JsonElement value, string name, out JsonElement property)
    {
        property = default;
        if (value.ValueKind != JsonValueKind.Object) return false;
        var found = false;
        foreach (var candidate in value.EnumerateObject())
            if (candidate.Name == name) { property = candidate.Value; found = true; }
        return found;
    }

    private static string Note(JsonElement property, RenderContext context)
    {
        if (context.Notes == NotesMode.None || property.ValueKind != JsonValueKind.Object ||
            !Get(property, "description", out var desc) || desc.ValueKind != JsonValueKind.String) return "";
        var text = Js.Trim(WhitespaceRegex().Replace(desc.GetString()!, " "));
        if (text.EndsWith('.')) text = text[..^1];
        if (text.Length == 0) return "";
        if (context.Notes == NotesMode.Short && text.Length > NoteChars)
            text = $"{text[..(NoteChars - 1)].TrimEnd()}\u2026";
        return $" /* {Comment(text)} */";
    }

    private static bool IsCompound(string type)
    {
        var depth = 0;
        for (var index = 0; index < type.Length; index++)
        {
            var c = type[index];
            if (c == '"')
            {
                while (++index < type.Length && type[index] != '"')
                    if (type[index] == '\\') index++;
            }
            else if ("{([<".Contains(c, StringComparison.Ordinal)) depth++;
            else if ("})]>".Contains(c, StringComparison.Ordinal)) depth--;
            else if (depth == 0 && c is '|' or '&') return true;
        }
        return false;
    }

    private static string Union(IEnumerable<string> types)
    {
        var unique = types.Distinct(StringComparer.Ordinal).ToList();
        if (unique.Contains("unknown")) return "unknown";
        return unique.Count == 0 ? "never" : string.Join(" | ", unique);
    }
}
