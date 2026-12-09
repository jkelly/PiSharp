// Pi 867444aa64f64a5dd69efe74a620530fa5fd37ea (MIT): packages/ai/src/api/openrouter-chat-images.ts and openrouter-images-shared.ts.
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Contracts;
using PiSharp.Contracts.Compatibility;
using PiSharp.Contracts.ModelOperations;

namespace PiSharp.AI.ModelOperations;

internal static partial class OpenRouterImageShared
{
    internal static AssistantImages Fail(AssistantImages output, string message) =>
        output with { StopReason = ModelOperationStopReason.Error, ErrorMessage = message };

    internal static string? ParseError(JsonElement? error)
    {
        if (error is not { ValueKind: JsonValueKind.Object } value) return null;
        if (ProviderRequest.IsString(value, "message", out var msg) && msg.Trim().Length > 0) return msg.Trim();
        if (ClassifierShared.Field(value, "code") is { ValueKind: JsonValueKind.String or JsonValueKind.Number } codeField)
        {
            var code = codeField.ToString().Trim();
            if (code.Length > 0) return $"Provider error ({code})";
        }
        return null;
    }

    internal static ImageContent? ParseDataUrl(string value)
    {
        if (!value.StartsWith("data:", StringComparison.Ordinal)) return null;
        var match = DataUrl().Match(value);
        return match.Success ? new ImageContent(match.Groups[2].Value, match.Groups[1].Value) : null;
    }

    internal static TokenUsage ParseUsage(JsonElement raw, ImageModel model, bool allowDirectCostWithoutByok)
    {
        static double Count(JsonElement? value) => value is { } element && ProviderRequest.FiniteNumber(element, out var number) && number >= 0 ? number : 0;
        var details = ClassifierShared.Field(raw, "prompt_tokens_details");
        var promptTokens = Count(ClassifierShared.Field(raw, "prompt_tokens"));
        var reportedCached = details is { } d ? Count(ClassifierShared.Field(d, "cached_tokens")) : 0;
        var cacheWrite = details is { } w ? Count(ClassifierShared.Field(w, "cache_write_tokens")) : 0;
        var cacheRead = cacheWrite > 0 ? Math.Max(0, reportedCached - cacheWrite) : reportedCached;
        var input = Math.Max(0, promptTokens - cacheRead - cacheWrite);
        var completion = Count(ClassifierShared.Field(raw, "completion_tokens"));
        var split = ClassifierShared.Field(raw, "completion_tokens_details");
        var reasoning = split is { } d1 ? Count(ClassifierShared.Field(d1, "reasoning_tokens")) : 0;
        double? image = split is { } d2 && ClassifierShared.Field(d2, "image_tokens") is { } field &&
            ProviderRequest.FiniteNumber(field, out var count) && count >= 0 ? count : null;
        var totalTokens = Math.Max(input + completion + cacheRead + cacheWrite, Count(ClassifierShared.Field(raw, "total_tokens")));
        var cost = model.Cost.Calculate(input, completion, cacheRead, cacheWrite, image);
        var fromProvider = false;
        if (raw.TryGetProperty("is_byok", out var byok) && byok.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            if (Protocols.ProviderShared.ProviderCost.OpenRouterReportedTotal(raw) is { } total)
            {
                cost.Total = total;
                fromProvider = true;
            }
        }
        else if (allowDirectCostWithoutByok && raw.TryGetProperty("cost", out var directField) &&
                 ProviderRequest.FiniteNumber(directField, out var directCost) && directCost >= 0 &&
                 JsonData.Parse(JsonNumber.Text(directCost)).Value.TryGetDecimal(out _))
        {
            cost.Total = directCost;
            fromProvider = true;
        }
        return PiUsage.WithSplits(ProviderRequest.Usage(input, completion, cacheRead, cacheWrite, totalTokens, cost, fromProvider), reasoning, image);
    }

    // JavaScript's `.` excludes \n, \r, U+2028 and U+2029; `$` without the m flag is the end of the input.
    [GeneratedRegex("^data:([^;]+);base64,([^\\n\\r\\u2028\\u2029]+)\\z", RegexOptions.CultureInvariant)]
    private static partial Regex DataUrl();
}

/// <summary>
/// Image generation over OpenRouter's chat completions endpoint (<c>openrouter-chat-images</c>):
/// <c>POST {baseUrl}/chat/completions</c>. No retries unless <see cref="ModelRequestOptions.MaxRetries"/> asks for them.
/// </summary>
public sealed class OpenRouterChatImages : IImagesApi
{
    public const string ApiId = "openrouter-chat-images";
    public static OpenRouterChatImages Instance { get; } = new();
    public string Api => ApiId;

    public async Task<AssistantImages> GenerateImagesAsync(ImageModel model, ImagesContext context, ImagesOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(context);
        var output = new AssistantImages(model.Api, model.Provider, model.Id, [], ModelOperationStopReason.Stop, ProviderRequest.Now(options));
        try
        {
            var payload = BuildChatParams(model, context, options);
            var url = new Uri(model.BaseUrl.TrimEnd('/') + "/chat/completions");
            var body = await ClassifierShared.PostAsync("OpenRouter Images", url, model, payload, options, cancellationToken, defaultMaxRetries: 0).ConfigureAwait(false);
            return ParseChatResponse(output, model, body);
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

    private static JsonObject BuildChatParams(ImageModel model, ImagesContext context, ImagesOptions? options)
    {
        var content = new JsonArray();
        foreach (var item in context.Input.IsDefault ? [] : context.Input)
            content.Add(item switch
            {
                ImagesTextBlock block => new JsonObject { ["type"] = "text", ["text"] = ProviderRequest.SanitizeSurrogates(block.Text) },
                ImageContent image => new JsonObject
                {
                    ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{image.MimeType};base64,{image.Data}" }
                },
                _ => throw new ArgumentException("Unsupported image input block.")
            });
        var body = new JsonObject
        {
            ["model"] = model.Id,
            ["messages"] = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = content } },
            ["stream"] = false,
            ["modalities"] = !model.Output.IsDefault && model.Output.Contains("text") ? new JsonArray("image", "text") : new JsonArray("image")
        };
        var config = new JsonObject();
        if (!string.IsNullOrEmpty(options?.AspectRatio)) config["aspect_ratio"] = options.AspectRatio;
        if (!string.IsNullOrEmpty(options?.Size)) config["image_size"] = options.Size;
        if (config.Count > 0) body["image_config"] = config;
        return body;
    }

    private static AssistantImages ParseChatResponse(AssistantImages output, ImageModel model, JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object) return OpenRouterImageShared.Fail(output, "Provider returned an unexpected response");
        if (ProviderRequest.IsString(response, "id", out var id) && id.Length > 0) output = output with { ResponseId = id };
        if (ClassifierShared.Field(response, "usage") is { ValueKind: JsonValueKind.Object } usage)
            output = output with { Usage = OpenRouterImageShared.ParseUsage(usage, model, allowDirectCostWithoutByok: false) };
        var responseError = OpenRouterImageShared.ParseError(ClassifierShared.Field(response, "error"));
        if (ClassifierShared.Field(response, "choices") is not { ValueKind: JsonValueKind.Array } choices || choices.GetArrayLength() == 0)
            return OpenRouterImageShared.Fail(output, responseError ?? "Provider returned no choices");
        var choice = choices[0];
        if (choice.ValueKind != JsonValueKind.Object)
            return OpenRouterImageShared.Fail(output, responseError ?? "Provider returned no choices");
        if ((OpenRouterImageShared.ParseError(ClassifierShared.Field(choice, "error")) ?? responseError) is { } messageError)
            return OpenRouterImageShared.Fail(output, messageError);
        if (ProviderRequest.IsString(choice, "finish_reason", out var reason) && reason is not ("" or "stop" or "end"))
        {
            var detail = ProviderRequest.IsString(choice, "native_finish_reason", out var native) && native.Length > 0 && native != reason
                ? $" (native_finish_reason: {native})" : "";
            return OpenRouterImageShared.Fail(output, $"Provider finish_reason: {reason}{detail}");
        }
        var blocks = ImmutableArray.CreateBuilder<ImagesContentBlock>();
        var message = ClassifierShared.Field(choice, "message");
        if (message is { ValueKind: JsonValueKind.Object } msg)
        {
            if (ProviderRequest.IsString(msg, "content", out var content) && content.Length > 0) blocks.Add(new ImagesTextBlock(content));
            if (ClassifierShared.Field(msg, "images") is { ValueKind: JsonValueKind.Array } images)
                foreach (var image in images.EnumerateArray())
                {
                    if (image.ValueKind != JsonValueKind.Object) continue;
                    var imageUrl = ClassifierShared.Field(image, "image_url") switch
                    {
                        { ValueKind: JsonValueKind.String } text => text.GetString(),
                        { ValueKind: JsonValueKind.Object } nested when ProviderRequest.IsString(nested, "url", out var url) => url,
                        _ => null
                    };
                    if (imageUrl is null) continue;
                    if (OpenRouterImageShared.ParseDataUrl(imageUrl) is { } parsed) blocks.Add(parsed);
                }
        }
        return output with { Output = blocks.ToImmutable() };
    }
}
