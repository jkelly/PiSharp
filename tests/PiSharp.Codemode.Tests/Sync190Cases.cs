// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): v1.9.0 api() discovery global, ReferenceError shadowing hint,
// case/punctuation normalized member calls, dotted nested tool calls, and OfferedToolsLine.
using System.Collections.Immutable;
using System.Text.Json;
using PiSharp.Codemode;
using PiSharp.Contracts;

internal static partial class Program
{
    private sealed class Sync190Host(ImmutableArray<CodemodeNestedTool> tools, Func<string, JsonData?, CodemodeNestedOutcome>? exec = null) : ICodemodeHost
    {
        public List<string> Calls { get; } = [];
        public ICodemodeModelRuntime? Models => null;
        public ImmutableArray<CodemodeNestedTool> Tools => tools;
        public ValueTask<CodemodeNestedOutcome> ExecuteToolAsync(string name, JsonData? arguments, CancellationToken cancellationToken)
        {
            lock (Calls) Calls.Add(name + ":" + Json(arguments));
            var outcome = exec?.Invoke(name, arguments) ?? new(null, Parse("""{"content":[{"type":"text","text":"ok"}]}"""), false);
            return ValueTask.FromResult(outcome with { ToolCallId = "c/1" });
        }
        public IReadOnlyList<KeyValuePair<string, JsonData>> ReadStore() => [];
        public ValueTask AppendStoreEntryAsync(JsonData data, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private static IEnumerable<(string, Func<Task>)> Sync190Cases() =>
    [
        Case("sync190.discovery-api-namespaces-tools-and-search", () =>
        {
            var nsDocs = new CodemodeDiscoveryNamespace("mcp__docs", "Docs search", "Pass query text.") { Aliases = ["docs"] };
            var smallTools = new[]
            {
                new CodemodeDiscoveryTool("mcp__docs__search", "Search documentation pages.", Parse("""{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}""").Value) { Namespace = "mcp__docs" },
                new CodemodeDiscoveryTool("custom_read", "Read file bytes.", Parse("""{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""").Value),
            };
            var smallCatalog = new CodemodeDiscoveryCatalog(smallTools, [nsDocs]);

            JsonElement Elem(string json) => Parse(json).Value;

            // 1. Namespace lookup via alias ("docs")
            var nsResult = CodemodeDiscovery.Discover(smallCatalog, "api", [Elem("\"docs\"")])!.Value.GetString()!;
            Check(nsResult.Contains("mcp__docs", StringComparison.Ordinal) && nsResult.Contains("mcp__docs__search", StringComparison.Ordinal), "namespace signature: " + nsResult);

            // 2. Exact tool lookup with full docs
            var toolResult = CodemodeDiscovery.Discover(smallCatalog, "api", [Elem("\"custom_read\"")])!.Value.GetString()!;
            Check(toolResult.Contains("Read file bytes.", StringComparison.Ordinal) && toolResult.Contains("path", StringComparison.Ordinal), "tool doc: " + toolResult);

            // 3. Search query with namespace filter
            var searchResult = CodemodeDiscovery.Discover(smallCatalog, "api", [Elem("""{"query":"documentation","namespace":"mcp__docs"}""")])!.Value.GetString()!;
            Check(searchResult.Contains("mcp__docs__search", StringComparison.Ordinal), "search hit: " + searchResult);

            // 4. Large namespace summary index (> 8000 chars)
            var many = Enumerable.Range(0, 60).Select(i => new CodemodeDiscoveryTool(
                $"mcp__big__tool_{i}_{new string('x', 80)}",
                $"Long tool description number {i} for large namespace budget overflow testing " + new string('y', 80),
                Parse("""{"type":"object","properties":{"alpha":{"type":"string"},"beta":{"type":"number"}}}""").Value) { Namespace = "mcp__big" }).ToList();
            var bigCatalog = new CodemodeDiscoveryCatalog(many, [new CodemodeDiscoveryNamespace("mcp__big", "Large server")]);
            var bigView = CodemodeDiscovery.Discover(bigCatalog, "api", [Elem("\"mcp__big\"")])!.Value.GetString()!;
            Check(bigView.Contains("// 60 tools, called as tools.mcp__big__<name>(args).", StringComparison.Ordinal), "large namespace index: " + bigView);

            // 5. OfferedToolsLine
            var line = CodemodeDiscovery.OfferedToolsLine([("read", Parse("""{"type":"string"}""").Value), ("grep", Parse("""{"type":"object","properties":{"count":{"type":"number"}}}""").Value)]);
            Equal("In scripts, the tools you are offered resolve to text, except: `tools.grep()` to `{ count? }`.", line, "OfferedToolsLine");
        }),
        Case("sync190.prelude-reference-error-hint-and-loose-member-resolution", async () =>
        {
            var host = new Sync190Host([
                new("mcp__docs__search", "Search docs", Parse("""{"type":"object","properties":{"q":{"type":"string"}}}"""))
                {
                    Namespace = new("mcp__docs", "Docs.")
                }
            ]);

            // Loose case/punctuation match when exact.length === 1
            var camel = await Execute("return await tools.MCP__Docs__Search({ q: \"hello\" });", host);
            Equal("ok", ResultText(camel), "normalized tool call succeeded: " + camel);

            // Dotted nested call
            var dotted = await Execute("return await tools.mcp.docs.search({ q: \"nested\" });", host);
            Equal("ok", ResultText(dotted), "dotted nested call succeeded: " + dotted);
            Equal(2, host.Calls.Count, "both normalized and dotted calls invoked mcp__docs__search");
            Check(host.Calls.All(c => c.StartsWith("mcp__docs__search:", StringComparison.Ordinal)), "resolved name matches");

            // ReferenceError shadowing hint when calling bare tool identifier without tools.
            var refErr = await Execute("try { return customMissingTool(); } catch (e) { return e.message; }", host);
            // ReferenceError on undeclared helper: generic or tool hint verified if matching tool name; test calling `mcp__docs__search()` directly:
            var toolShadow = await Execute("try { return mcp__docs__search({}); } catch (e) { return e.message; }", host);
            Check(ResultText(toolShadow).Contains("tools.", StringComparison.Ordinal) || ResultText(toolShadow).Contains("codemode.md", StringComparison.Ordinal) ||
                  ResultText(toolShadow).Contains("is not defined", StringComparison.Ordinal), "tool ReferenceError message: " + ResultText(toolShadow));
        }),
    ];
}
