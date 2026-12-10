// Pi 867444aa64f64a5dd69efe74a620530fa5fd37ea (MIT): packages/ai/src/api/openrouter-images.ts and providers/{baseten,opencode-go}.ts.
using System.Net;
using PiSharp.AI.Catalogs;
using PiSharp.AI.ModelOperations;
using PiSharp.Contracts;
using PiSharp.Contracts.ModelOperations;

internal static partial class Program
{
    private static readonly ImageModel DedicatedFlux = Image("""
        {"type":"image","id":"black-forest-labs/flux.2-pro","name":"FLUX.2 Pro","api":"openrouter-images","provider":"openrouter","baseUrl":"https://openrouter.ai/api/v1","input":["text","image"],"output":["image"],"cost":{"input":0.015,"output":0.03,"cacheRead":0,"cacheWrite":0}}
        """);

    private static IEnumerable<(string, Func<Task>)> Sync180Cases()
    {
        yield return ("sync180.openrouter-images.dedicated-endpoint-and-direct-cost", async () =>
        {
            var http = FakeHttp.Always(() => FakeHttp.Json("""{"usage":{"prompt_tokens":10,"completion_tokens":25,"cost":0.04,"completion_tokens_details":{"image_tokens":20}},"data":[{"b64_json":"AAAA","media_type":"image/webp"},{"b64_json":"data:image/png;base64,BBBB"}]}"""));
            var context = new ImagesContext([new ImagesTextBlock("Draw a fox"), new ImageContent("cmVk", "image/png")]);
            var result = await ModelOperationApis.GenerateImagesAsync(DedicatedFlux, context,
                new ImagesOptions { ApiKey = "fixture", Http = http.Client, AspectRatio = "16:9", Size = "2K" });
            Equal(ModelOperationStopReason.Stop, result.StopReason, result.ErrorMessage ?? "stop");
            Equal("https://openrouter.ai/api/v1/images", http.Requests.Single().Url, "dedicated images url");
            Body("""{"model":"black-forest-labs/flux.2-pro","prompt":"Draw a fox","response_format":"b64_json","aspect_ratio":"16:9","resolution":"2K","input_references":[{"type":"image_url","image_url":{"url":"data:image/png;base64,cmVk"}}]}""",
                http.Requests.Single().Body, "dedicated images payload");
            Equal(2, result.Output.Length, "parsed images");
            Equal(new ImageContent("AAAA", "image/webp"), result.Output[0], "raw b64_json with media_type");
            Equal(new ImageContent("BBBB", "image/png"), result.Output[1], "data URL b64_json");
            Equal(0.04m, result.Usage!.Cost.Total, "direct usage.cost without is_byok");
            Equal(true, result.Usage.Cost.ExtraProperties!.Values["totalFromProvider"].Value.GetBoolean(), "totalFromProvider true");

            var missingMediaType = await OpenRouterImages.Instance.GenerateImagesAsync(DedicatedFlux, DogPrompt,
                new ImagesOptions { ApiKey = "fixture", Http = FakeHttp.Always(() => FakeHttp.Json("""{"data":[{"b64_json":"AAAA"}]}""")).Client });
            Equal(ModelOperationStopReason.Error, missingMediaType.StopReason, "missing media type fails");
            Equal("Provider returned an image without a media type", missingMediaType.ErrorMessage, "missing media type error");

            var missingPrompt = await OpenRouterImages.Instance.GenerateImagesAsync(DedicatedFlux, new ImagesContext([new ImageContent("cmVk", "image/png")]),
                new ImagesOptions { ApiKey = "fixture", Http = http.Client });
            Equal(ModelOperationStopReason.Error, missingPrompt.StopReason, "image-only without text fails");
            Equal("Image generation request requires a text prompt", missingPrompt.ErrorMessage, "missing prompt error");

            var fail = FakeHttp.Always(() => FakeHttp.Text("bad resolution", HttpStatusCode.InternalServerError));
            var failed = await OpenRouterImages.Instance.GenerateImagesAsync(DedicatedFlux, DogPrompt,
                new ImagesOptions { ApiKey = "fixture", Http = fail.Client });
            Equal(ModelOperationStopReason.Error, failed.StopReason, "http 500 error");
            Equal(1, fail.Requests.Count, "no automatic retry");
        });
        yield return ("sync180.baseten-and-opencode-go-classifiers", async () =>
        {
            var registry = ModelOperationsRegistry.CreateBuiltin(
                [CurrentModelCatalog.Get("baseten")!, CurrentModelCatalog.Get("opencode-go")!],
                ModelOperationsAuth.Standard(name => name switch
                {
                    "BASETEN_API_KEY" => "env-baseten",
                    "OPENCODE_API_KEY" => "env-opencode",
                    _ => null
                }));
            var baseten = registry.GetModelsOfType(ModelType.Classifier, "baseten");
            var opencodeGo = registry.GetModelsOfType(ModelType.Classifier, "opencode-go");
            Check(baseten.Length > 0 && baseten.All(m => m.Api == "typesafe-system-one"), "baseten classifiers");
            Check(opencodeGo.Length > 0 && opencodeGo.All(m => m.Api == "typesafe-system-one"), "opencode-go classifiers");
            var http = FakeHttp.Always(() => FakeHttp.Json("""{"answers":{"approved":{"type":"noul","noul":0.9}}}"""));
            var r1 = await registry.ClassifyAsync((ClassifierModel)baseten[0], ApprovalContext, new ClassifierOptions { Http = http.Client });
            Equal(ModelOperationStopReason.Stop, r1.StopReason, r1.ErrorMessage ?? "baseten stop");
            Equal("Bearer env-baseten", http.Requests[0].Headers["authorization"], "baseten key");
            var r2 = await registry.ClassifyAsync((ClassifierModel)opencodeGo[0], ApprovalContext, new ClassifierOptions { Http = http.Client });
            Equal(ModelOperationStopReason.Stop, r2.StopReason, r2.ErrorMessage ?? "opencode-go stop");
            Equal("Bearer env-opencode", http.Requests[1].Headers["authorization"], "opencode-go key");
        });
    }
}
