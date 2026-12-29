// Pi v1.12.0 (MIT): models.json image/classifier models & overrides and Radius gateway defaultModel parsing.
using System.Text.Json.Nodes;
using PiSharp.AI.Catalogs;
using PiSharp.Cli.Models;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> Sync1120Cases() =>
    [
        ("sync1120.models-json.image-classifier-and-overrides", () => WithModels("""
            {"providers":{
              "custom-multi":{
                "baseUrl":"https://multi.invalid/v1",
                "apiKey":"k",
                "headers":{"X-Scope":"provider","Authorization":"Bearer provider"},
                "models":[
                  {"id":"c1","type":"chat","api":"openai-completions","headers":{"X-Scope":"model"}},
                  {"id":"i1","type":"image","api":"openrouter-images"},
                  {"id":"k1","type":"classifier","api":"pi-decision","contextWindow":32000}
                ]},
              "openrouter":{
                "imageModelOverrides":{"black-forest-labs/flux.2-pro":{"headers":{"X-Img":"override"}}},
                "classifierModelOverrides":{"typesafe/jev-1.14.0":{"headers":{"X-Cls":"override"}}}}}}
            """, path =>
        {
            Registry(out var registry, Env(("OPENROUTER_API_KEY", "or-key")), path);
            Equal<string?>(null, registry.GetError(), "no error");
            var chat = registry.Find("custom-multi", "c1")!;
            var auth = registry.ResolveRequestAuth(chat, out var err);
            Check(err is null && auth!.Headers!["X-Scope"] == "model", "model header overrides provider header");
            Check(registry.GetAllOfType(CatalogModelType.Image, "custom-multi").Any(m => m.Id == "i1"), "custom image model registered");
            Check(registry.GetAllOfType(CatalogModelType.Classifier, "custom-multi").Any(m => m.Id == "k1"), "custom classifier model registered");
        })),
        ("sync1120.radius.gateway-and-default-model", Sync(() =>
        {
            var payload = JsonNode.Parse("""
                {"baseUrl":"https://radius.pi.dev/v1",
                 "defaultModel":"claude-sonnet-5",
                 "models":[{"id":"claude-sonnet-5","name":"Sonnet 5","reasoning":true,"input":["text"],"cost":{"input":3,"output":15,"cacheRead":0,"cacheWrite":0},"contextWindow":200000,"maxTokens":8192}],
                 "images":[{"id":"img-1","name":"Img 1","input":["text"],"output":["image"],"cost":{"input":0,"output":1,"cacheRead":0,"cacheWrite":0}}],
                 "decision":[{"id":"dec-1","name":"Dec 1","input":["text"],"cost":{"input":0,"output":0,"cacheRead":0,"cacheWrite":0},"contextWindow":32000}]}
                """);
            var parsed = RadiusCatalog.ParseWithDefault(payload);
            Check(parsed is not null, "parsed radius config");
            Equal("claude-sonnet-5", parsed!.Value.DefaultModel, "defaultModel parsed");
            Equal(3, parsed.Value.Models.Count, "chat, image, and decision models parsed");
        })),
    ];
}
