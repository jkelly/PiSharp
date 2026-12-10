// Pi 867444aa64f64a5dd69efe74a620530fa5fd37ea (MIT): packages/ai/src/api/openrouter-images.ts.
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.Contracts.ModelOperations;

namespace PiSharp.AI.ModelOperations;

/// <summary>types.ts <c>ProviderImages</c>: one image-generation API implementation. Implementations never throw for
/// request failures; they return an error or aborted <see cref="AssistantImages"/>.</summary>
public interface IImagesApi
{
    /// <summary>The image API id this implementation serves (<c>model.api</c>).</summary>
    string Api { get; }
    Task<AssistantImages> GenerateImagesAsync(ImageModel model, ImagesContext context, ImagesOptions? options = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Image generation over OpenRouter's <c>POST /api/v1/images</c> endpoint (<c>openrouter-images</c>).
/// Sends <c>prompt</c>, <c>response_format: "b64_json"</c>, optional <c>aspect_ratio</c>, <c>resolution</c>,
/// and <c>input_references</c>, and parses <c>data[].b64_json</c>. No retries unless <see cref="ModelRequestOptions.MaxRetries"/> asks for them.
/// </summary>
public sealed class OpenRouterImages : IImagesApi
{
    public const string ApiId = "openrouter-images";
    public static OpenRouterImages Instance { get; } = new();
    public string Api => ApiId;

    public async Task<AssistantImages> GenerateImagesAsync(ImageModel model, ImagesContext context, ImagesOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(context);
        var output = new AssistantImages(model.Api, model.Provider, model.Id, [], ModelOperationStopReason.Stop, ProviderRequest.Now(options));
        try
        {
            var payload = BuildParams(model, context, options);
            var url = new Uri(model.BaseUrl.TrimEnd('/') + "/images");
            var body = await ClassifierShared.PostAsync("OpenRouter Images", url, model, payload, options, cancellationToken, defaultMaxRetries: 0).ConfigureAwait(false);
            return ParseResponse(output, model, body);
        }
        catch (Exception error)
        {
            return output with
            {
                StopReason = cancellationToken.IsCancellationRequested ? ModelOperationStopReason.Aborted : ModelOperationStopReason.Error,
                ErrorMessage = ProviderRequest.FormatError(error)
            };
        }
    }

    private static JsonObject BuildParams(ImageModel model, ImagesContext context, ImagesOptions? options)
    {
        var promptParts = new List<string>();
        var inputReferences = new JsonArray();
        foreach (var item in context.Input.IsDefault ? [] : context.Input)
        {
            switch (item)
            {
                case ImagesTextBlock block:
                    promptParts.Add(ProviderRequest.SanitizeSurrogates(block.Text));
                    break;
                case ImageContent image:
                    inputReferences.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = $"data:{image.MimeType};base64,{image.Data}" }
                    });
                    break;
                default:
                    throw new ArgumentException("Unsupported image input block.");
            }
        }
        var prompt = string.Join("\n\n", promptParts).Trim();
        if (prompt.Length == 0) throw new InvalidOperationException("Image generation request requires a text prompt");
        var body = new JsonObject
        {
            ["model"] = model.Id,
            ["prompt"] = prompt,
            ["response_format"] = "b64_json",
        };
        if (!string.IsNullOrEmpty(options?.AspectRatio)) body["aspect_ratio"] = options.AspectRatio;
        if (!string.IsNullOrEmpty(options?.Size)) body["resolution"] = options.Size;
        if (inputReferences.Count > 0) body["input_references"] = inputReferences;
        return body;
    }

    private static AssistantImages ParseResponse(AssistantImages output, ImageModel model, JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object) return OpenRouterImageShared.Fail(output, "Provider returned an unexpected response");
        if (ClassifierShared.Field(response, "usage") is { ValueKind: JsonValueKind.Object } usage)
            output = output with { Usage = OpenRouterImageShared.ParseUsage(usage, model, allowDirectCostWithoutByok: true) };
        if (OpenRouterImageShared.ParseError(ClassifierShared.Field(response, "error")) is { } responseError)
            return OpenRouterImageShared.Fail(output, responseError);
        if (ClassifierShared.Field(response, "data") is not { ValueKind: JsonValueKind.Array } data || data.GetArrayLength() == 0)
            return OpenRouterImageShared.Fail(output, "Provider returned no images");

        var images = ImmutableArray.CreateBuilder<ImagesContentBlock>();
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !ProviderRequest.IsString(item, "b64_json", out var b64) || b64.Length == 0)
                continue;
            if (OpenRouterImageShared.ParseDataUrl(b64) is { } dataUrl)
            {
                images.Add(dataUrl);
                continue;
            }
            var mimeType = ProviderRequest.IsString(item, "media_type", out var rawMime) ? rawMime.Trim() : "";
            if (mimeType.Length == 0)
                return OpenRouterImageShared.Fail(output, "Provider returned an image without a media type");
            images.Add(new ImageContent(b64, mimeType));
        }
        return images.Count == 0
            ? OpenRouterImageShared.Fail(output, "Provider returned no inline image data")
            : output with { Output = images.ToImmutable() };
    }
}
