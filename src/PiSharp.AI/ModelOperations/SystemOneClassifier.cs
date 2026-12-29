// Pi f9a26365568127461c47a07a37dcb42c140a3ac5 (MIT): packages/ai/src/api/system-one-shared.ts,
// api/typesafe-system-one.ts, api/cloudflare-workers-ai-system-one.ts and providers/cloudflare-stream.ts.
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.Contracts.ModelOperations;

namespace PiSharp.AI.ModelOperations;

/// <summary>The TypeSafe System One protocol over one service: the request URL, the request envelope and the response
/// envelope differ; questions, answers and usage are shared. Public <c>bool</c> questions travel as wire-level
/// <c>noul</c>. System One has no temperature. Images go out in the service's form (<c>compat.imageInput</c>, else
/// <c>DetectCompat</c>): <c>assets</c>, <c>images</c> data URLs or <c>state-image-urls</c> parts.</summary>
public abstract class SystemOneClassifier : IClassifierApi
{
    public abstract string Api { get; }
    /// <summary>Service name used in error messages.</summary>
    protected abstract string Label { get; }
    protected abstract Uri Url(ClassifierModel model);
    /// <summary>Wraps <c>{ state, questions }</c> in the service's request envelope.</summary>
    protected abstract JsonNode Payload(ClassifierModel model, JsonObject request);
    /// <summary>Extracts the System One output (<c>{ answers, usage }</c>) from the service's response envelope.</summary>
    protected abstract JsonElement Output(JsonElement body);
    /// <summary>Compatibility settings for models that do not set them in <c>compat</c> (upstream <c>detectCompat</c>). Not public
    /// surface: other subclasses keep System One <c>assets</c> without the opt-in header.</summary>
    private protected virtual (string ImageInput, bool SendImageOptInHeader) DetectCompat(ClassifierModel model) => ("assets", false);

    private static readonly Dictionary<string, string> AssetFormats = new(StringComparer.Ordinal) { ["image/png"] = "png", ["image/jpeg"] = "jpeg" };
    private static readonly HashSet<string> DataUrlTypes = new(StringComparer.Ordinal) { "image/png", "image/jpeg", "image/webp" };

    public async Task<ClassifierResult> ClassifyAsync(ClassifierModel model, ClassifierContext context, ClassifierOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(context);
        var output = ClassifierShared.Start(model, options);
        try
        {
            if (model.Api != Api) throw new InvalidOperationException($"Unsupported classifier API: {model.Api}");
            var request = WireRequest(context);
            var requestOptions = options;
            if (context.ImageList.Length != 0)
            {
                if (!model.AcceptsImages) throw new InvalidOperationException($"{Label} does not support image input for {model.Id}");
                var detected = DetectCompat(model);
                var compat = model.Metadata?.Value is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty("compat", out var value) &&
                    value.ValueKind == JsonValueKind.Object ? value : (JsonElement?)null;
                var imageInput = compat is { } c && c.TryGetProperty("imageInput", out var input) && input.ValueKind == JsonValueKind.String
                    ? input.GetString()! : detected.ImageInput;
                AddImages(model, imageInput, context.ImageList, request);
                if (compat is { } h && h.TryGetProperty("sendImageOptInHeader", out var header) && header.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? header.ValueKind == JsonValueKind.True : detected.SendImageOptInHeader)
                    requestOptions = (options ?? new()) with { Headers = [new("TypeSafe-Danger-Zone-Images", "true"), .. options?.Headers ?? []] };
            }
            var body = await ClassifierShared.PostAsync(Label, Url(model), model, Payload(model, request), requestOptions,
                cancellationToken).ConfigureAwait(false);
            var result = Output(body);
            if (ProviderRequest.IsString(result, "id", out var responseId) && responseId.Length > 0) output = output with { ResponseId = responseId };
            // Set before parsing answers: a request with malformed answers was still billed.
            if (ClassifierShared.Field(result, "usage") is { } raw && ClassifierShared.ParseUsage(raw, model) is { } usage)
            {
                if (Protocols.ProviderShared.ProviderCost.IsOpenRouter(model.Provider, model.BaseUrl) &&
                    Protocols.ProviderShared.ProviderCost.OpenRouterReportedTotal(raw) is { } total)
                {
                    var cost = model.Cost.Calculate(usage.Input, usage.Output, usage.CacheRead, usage.CacheWrite);
                    cost.Total = total;
                    usage = ProviderRequest.Usage(usage.Input, usage.Output, usage.CacheRead, usage.CacheWrite, usage.TotalTokens, cost, true);
                }
                output = output with { Usage = usage };
            }
            return output with { Answers = ParseAnswers(ClassifierShared.Field(result, "answers"), context) };
        }
        catch (Exception error)
        {
            return ClassifierShared.Fail(output, ProviderRequest.FormatError(error, $"{Label} error"), cancellationToken);
        }
    }

    protected static string TrimmedBase(ClassifierModel model) => model.BaseUrl.TrimEnd('/') + "/";

    /// <summary>Source addImages: <c>images</c> (Clef's data URL list), <c>state-image-urls</c> (OpenRouter's
    /// <c>image_url</c> parts before the state) or System One <c>assets</c> whose names go before the state.</summary>
    private void AddImages(ClassifierModel model, string input, ImmutableArray<ImageContent> images, JsonObject request)
    {
        // Checked before sending: an image count the service rejects would still upload every image.
        if (model.Metadata?.Value is { ValueKind: JsonValueKind.Object } meta &&
            meta.TryGetProperty("inputLimits", out var inputLimits) && inputLimits.ValueKind == JsonValueKind.Object &&
            inputLimits.TryGetProperty("images", out var imageLimits) && imageLimits.ValueKind == JsonValueKind.Object &&
            imageLimits.TryGetProperty("maxPerRequest", out var maxElem) && maxElem.ValueKind == JsonValueKind.Number &&
            maxElem.TryGetInt32(out var maxImages) && images.Length > maxImages)
            throw new InvalidOperationException($"{Label} accepts at most {maxImages} images for {model.Id}, got {images.Length}");
        if (input == "images")
        {
            request["images"] = new JsonArray([.. images.Select(image => (JsonNode)(DataUrlTypes.Contains(image.MimeType)
                ? $"data:{image.MimeType};base64,{image.Data}"
                : throw new InvalidOperationException($"{Label} accepts PNG, JPEG, and WebP images for {model.Id}, got {image.MimeType}")))]);
            return;
        }
        var state = request["state"]?.DeepClone();
        if (input == "state-image-urls")
        {
            // OpenRouter validates the images against the model that serves the request.
            request["state"] = new JsonArray([.. images.Select(image => (JsonNode)new JsonObject
            {
                ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{image.MimeType};base64,{image.Data}" },
            }), state]);
            return;
        }
        var assets = new JsonObject();
        for (var index = 0; index < images.Length; index++)
        {
            var image = images[index];
            if (!AssetFormats.TryGetValue(image.MimeType, out var format))
                throw new InvalidOperationException($"{Label} accepts PNG and JPEG images for {model.Id}, got {image.MimeType}");
            assets[$"<image-{index + 1}>"] = new JsonObject { ["type"] = "image", ["format"] = format, ["data_base64"] = image.Data };
        }
        request["assets"] = assets;
        // Every asset must be referenced from the request. The names go before the state, where Clef also places its images.
        request["state"] = new JsonArray([.. assets.Select(asset => (JsonNode)asset.Key), state]);
    }

    /// <summary>Maps public <c>bool</c> questions to TypeSafe's wire-level <c>noul</c> type.</summary>
    private static JsonObject WireRequest(ClassifierContext context)
    {
        var questions = new JsonObject();
        foreach (var (id, question) in ClassifierShared.Questions(context))
            questions[id] = ClassifierShared.QuestionJson(question, question is ClassifierBoolQuestion ? "noul" : null);
        return new JsonObject { ["state"] = ProviderRequest.Node(context.State), ["questions"] = questions };
    }

    private ImmutableArray<KeyValuePair<string, double>> Probabilities(JsonElement? value, string id)
    {
        if (value is not { ValueKind: JsonValueKind.Object } table) throw new InvalidDataException($"{Label} returned invalid probabilities for {id}");
        return ClassifierShared.Entries(ModelOperationJson.ObjectEntries(table).Select(entry =>
            KeyValuePair.Create(entry.Key, ProviderRequest.RequiredNumber(Label, entry.Value, $"probability for {id}.{entry.Key}"))));
    }

    private ImmutableArray<KeyValuePair<string, ClassifierAnswer>> ParseAnswers(JsonElement? value, ClassifierContext context)
    {
        if (value is not { ValueKind: JsonValueKind.Object } answers) throw new InvalidDataException($"{Label} returned an unexpected response");
        var parsed = new List<KeyValuePair<string, ClassifierAnswer>>();
        var byId = ModelOperationJson.ObjectEntries(answers).ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        foreach (var (id, question) in ClassifierShared.Questions(context))
        {
            if (!byId.TryGetValue(id, out var answer) || answer.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"{Label} did not return an answer for {id}");
            ProviderRequest.IsString(answer, "type", out var type);
            switch (question)
            {
                case ClassifierChoiceQuestion:
                    if (type != "choice" || !ProviderRequest.IsString(answer, "choice", out var choice))
                        throw new InvalidDataException($"{Label} did not return a choice answer for {id}");
                    parsed.Add(new(id, new ClassifierChoiceAnswer(choice, Probabilities(ClassifierShared.Field(answer, "probabilities"), id),
                        ProviderRequest.RequiredNumber(Label, ClassifierShared.Field(answer, "confidence"), $"confidence for {id}"))));
                    break;
                case ClassifierScoreQuestion:
                    if (type != "score") throw new InvalidDataException($"{Label} did not return a score answer for {id}");
                    parsed.Add(new(id, new ClassifierScoreAnswer(
                        ProviderRequest.RequiredNumber(Label, ClassifierShared.Field(answer, "score"), $"score for {id}"),
                        ProviderRequest.RequiredNumber(Label, ClassifierShared.Field(answer, "confidence"), $"confidence for {id}"))));
                    break;
                default:
                    if (type != "noul") throw new InvalidDataException($"{Label} did not return a bool answer for {id}");
                    parsed.Add(new(id, new ClassifierBoolAnswer(
                        ProviderRequest.RequiredNumber(Label, ClassifierShared.Field(answer, "noul"), $"probability for {id}"))));
                    break;
            }
        }
        return ClassifierShared.Entries(parsed);
    }
}

/// <summary>typesafe-system-one.ts: TypeSafe's native System One protocol, <c>POST {baseUrl}/systemone</c> with
/// <c>{ model, state, questions }</c>. OpenRouter, OpenCode Zen, Vercel AI Gateway and llama.cpp decision models serve
/// the same protocol at their own base URLs. TypeSafe takes images as <c>assets</c> behind the
/// <c>TypeSafe-Danger-Zone-Images</c> opt-in header; OpenRouter drops <c>assets</c> silently and takes <c>image_url</c> parts in
/// the state. Models behind a proxy that hides both the provider ID and the OpenRouter host must set <c>compat.imageInput</c>.</summary>
public sealed class TypeSafeSystemOneClassifier : SystemOneClassifier
{
    public const string ApiId = "typesafe-system-one";
    public static TypeSafeSystemOneClassifier Instance { get; } = new();
    public override string Api => ApiId;
    protected override string Label => "System One API";
    protected override Uri Url(ClassifierModel model) => new(new Uri(TrimmedBase(model)), "systemone");
    // OpenRouter by provider ID, which survives baseUrl overrides, or by host, which covers regional endpoints.
    private protected override (string ImageInput, bool SendImageOptInHeader) DetectCompat(ClassifierModel model) =>
        Protocols.ProviderShared.ProviderCost.IsOpenRouter(model.Provider, model.BaseUrl) ? ("state-image-urls", false) : ("assets", true);
    protected override JsonNode Payload(ClassifierModel model, JsonObject request)
    {
        var payload = new JsonObject { ["model"] = model.Id };
        foreach (var (name, value) in request.ToArray()) { request.Remove(name); payload[name] = value; }
        return payload;
    }
    protected override JsonElement Output(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object ? body : throw new InvalidDataException("System One API returned an unexpected response");
}

/// <summary>cloudflare-workers-ai-system-one.ts: System One models on the Workers AI REST endpoint,
/// <c>POST {baseUrl}/run</c> with <c>{ model, input }</c>. Third-party models such as <c>typesafe/jev</c> answer with a
/// run record (<c>{ success, result: { state: "Completed", result: { answers, usage } } }</c>); Cloudflare-hosted models
/// such as <c>@cf/cloudflare/clef</c> answer with the output directly (<c>{ success, result: { answers, usage } }</c>).
/// Clef models take images as an <c>images</c> list of data URLs, TypeSafe's models as System One <c>assets</c> without the
/// opt-in header. The catalog sets <c>compat.imageInput</c>; the model ID check only covers models without it.</summary>
public sealed class CloudflareWorkersAISystemOneClassifier : SystemOneClassifier
{
    public const string ApiId = "cloudflare-workers-ai-system-one";
    private const string Name = "Cloudflare Workers AI";
    public static CloudflareWorkersAISystemOneClassifier Instance { get; } = new();
    public override string Api => ApiId;
    protected override string Label => Name;
    protected override Uri Url(ClassifierModel model) => new(new Uri(TrimmedBase(model)), "run");
    private protected override (string ImageInput, bool SendImageOptInHeader) DetectCompat(ClassifierModel model) =>
        (model.Id.StartsWith("@cf/cloudflare/clef", StringComparison.Ordinal) ? "images" : "assets", false);
    protected override JsonNode Payload(ClassifierModel model, JsonObject request) => new JsonObject { ["model"] = model.Id, ["input"] = request };
    protected override JsonElement Output(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"{Name} returned an unexpected response");
        if (body.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
            throw new InvalidDataException(ErrorMessage(ClassifierShared.Field(body, "errors")));
        if (ClassifierShared.Field(body, "result") is not { ValueKind: JsonValueKind.Object } result)
            throw new InvalidDataException($"{Name} returned an unexpected response");
        if (result.TryGetProperty("answers", out _)) return result;
        var state = ClassifierShared.Field(result, "state");
        if (state is not { ValueKind: JsonValueKind.String } completed || completed.GetString() != "Completed")
            throw new InvalidDataException($"{Name} run did not complete (state: {JsString(state)})");
        return ClassifierShared.Field(result, "result") is { ValueKind: JsonValueKind.Object } output ? output
            : throw new InvalidDataException($"{Name} returned an unexpected response");
    }

    private static string ErrorMessage(JsonElement? errors)
    {
        if (errors is { ValueKind: JsonValueKind.Array } list)
        {
            var messages = list.EnumerateArray().Where(error => ProviderRequest.IsString(error, "message", out _))
                .Select(error => error.GetProperty("message").GetString()!).ToArray();
            if (messages.Length > 0) return $"{Name} error: {string.Join("; ", messages)}";
        }
        return $"{Name} request failed";
    }

    /// <summary><c>String(value)</c> of a JSON value.</summary>
    private static string JsString(JsonElement? value) => value switch
    {
        null => "undefined",
        { ValueKind: JsonValueKind.String } text => text.GetString()!,
        { ValueKind: JsonValueKind.Null } => "null",
        { ValueKind: JsonValueKind.True } => "true",
        { ValueKind: JsonValueKind.False } => "false",
        { ValueKind: JsonValueKind.Object } => "[object Object]",
        { ValueKind: JsonValueKind.Array } array => string.Join(",", array.EnumerateArray().Select(item =>
            item.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? "" : JsString(item))),
        { } number => ProviderRequest.Stringify(JsonNode.Parse(number.GetRawText()))
    };

    /// <summary>cloudflare-stream.ts <c>resolveCloudflareModel</c>: fills the <c>{CLOUDFLARE_ACCOUNT_ID}</c> and
    /// <c>{CLOUDFLARE_GATEWAY_ID}</c> endpoint placeholders from the resolved provider env.</summary>
    public static T ResolveModel<T>(T model, IReadOnlyDictionary<string, string>? env) where T : OperationModel
    {
        if (env is null || env.Count == 0) return model;
        var baseUrl = model.BaseUrl;
        foreach (var name in new[] { "CLOUDFLARE_ACCOUNT_ID", "CLOUDFLARE_GATEWAY_ID" })
            if (env.TryGetValue(name, out var value)) baseUrl = baseUrl.Replace("{" + name + "}", value, StringComparison.Ordinal);
        return baseUrl == model.BaseUrl ? model : model with { BaseUrl = baseUrl };
    }
}
