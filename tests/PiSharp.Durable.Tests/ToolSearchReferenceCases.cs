using System.Text.Json;
using PiSharp.Codemode;
using PiSharp.Durable;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Tools;
using static Program;
using MainToolSearch = PiSharp.Extensions.Mcp.Discovery.ToolSearch;

internal static partial class ToolSearchTests
{
    private static void ReferenceMetadata()
    {
        const string json = """
            {"$ref":"#/$defs/alias","$defs":{
              "alias":{"$ref":"#/$defs/shape"},
              "shape":{"description":"reachable","properties":{
                "first":{"$ref":"#/$defs/a~1b~0c"},"second":{"$ref":"#/$defs/a~1b~0c"},
                "empty":{"$ref":"#/$defs/"},"percent":{"$ref":"#/$defs/space%20name"},
                "cycle":{"$ref":"#"},"remote":{"$ref":"https://invalid.example/schema"},
                "bad":{"$ref":"#/$defs/%GG"},"utf8":{"$ref":"#/$defs/%FF"},"missing":{"$ref":"#/$defs/missing"}}},
              "a/b~c":{"description":"saffron","properties":{"uniqueField":{"type":"string"}}},
              "":{"description":"emptykey"},"space name":{"description":"percentkey"},
              "unused":{"description":"unusedsecret"}}}
            """;
        const string expected = "base reachable first saffron uniqueField second empty emptykey percent percentkey cycle remote bad utf8 missing";
        using var schema = JsonDocument.Parse(json);
        Equal(expected, MainToolSearch.CreateDocument("sample", "base", schema.RootElement).Text, "Durable reference graph");
        var catalog = new CodemodeDiscoveryCatalog([new CodemodeDiscoveryTool("sample", "base", schema.RootElement)], []);
        Equal("sample", string.Join(",", CodemodeDiscovery.SearchCatalog(catalog, "saffron", 8).Select(t => t.Name)), "search matches $ref description");
        Equal("sample", string.Join(",", CodemodeDiscovery.SearchCatalog(catalog, "uniqueField", 8).Select(t => t.Name)), "search matches nested $ref property");
        Equal("", string.Join(",", CodemodeDiscovery.SearchCatalog(catalog, "unusedsecret", 8).Select(t => t.Name)), "unused $defs excluded");
        using var nonrefs = JsonDocument.Parse("""{"properties":{"a":{"description":"same"},"b":{"description":"same"}}}""");
        Equal("base a same b same", MainToolSearch.CreateDocument("sample", "base", nonrefs.RootElement).Text, "shared inline nodes keep non-reference term frequencies");
        using var inlineThenReference = JsonDocument.Parse("""{"properties":{"a":{"description":"needle"},"b":{"$ref":"#/properties/a"},"c":{"$ref":"#/properties/a"}}}""");
        Equal("base a needle b needle c", MainToolSearch.CreateDocument("sample", "base", inlineThenReference.RootElement).Text,
            "inline occurrence and first reference both retain term frequency; subsequent references deduplicate");
    }
}
