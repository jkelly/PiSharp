// Decision 0020 (docs/desktop-host-api.md, section 5.3): an MCP CallToolResult as a durable tool result. Text and image blocks are kept;
// audio, embedded resources and resource links become text (a resource's own text when it has one); a result without content gives its
// structuredContent as JSON. isError results are tool errors (with "MCP tool <server>/<tool> returned an error" when they carry no text).
// The durable harness bounds the output (its default ToolOutputLimits).
using System.Text.Json;
using JsonValueKind = System.Text.Json.JsonValueKind;
using PiSharp.Contracts;
using PiSharp.Durable;
using PiSharp.Durable.Chord;

namespace PiSharp.Desktop.Host;

/// <summary>Converts MCP tool results.</summary>
internal static class McpToolOutput
{
    public static ToolExecutionResult Convert(string server, string tool, JsonData result)
    {
        var value = result.Value;
        var blocks = new List<JsonValue>();
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            foreach (var block in content.EnumerateArray()) blocks.Add(Block(block));
        if (blocks.Count == 0 && value.ValueKind == JsonValueKind.Object && value.TryGetProperty("structuredContent", out var structured))
            blocks.Add(Text(structured.GetRawText()));
        var isError = value.ValueKind == JsonValueKind.Object && value.TryGetProperty("isError", out var flag) && flag.ValueKind == JsonValueKind.True;
        if (isError && !blocks.OfType<JsonObjectValue>().Any(block => block.TryGetValue("type", out var type) && type is JsonStringValue { Value: "text" }))
            blocks.Add(Text($"MCP tool {server}/{tool} returned an error"));
        if (blocks.Count == 0) blocks.Add(Text(""));
        return new ToolExecutionResult { Output = JsonValue.Array(blocks), IsError = isError ? true : null };
    }

    public static ToolExecutionResult Error(string message) => new() { Output = JsonValue.Array([Text(message)]), IsError = true };

    private static JsonValue Block(JsonElement block)
    {
        var type = block.ValueKind == JsonValueKind.Object && block.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString() : null;
        switch (type)
        {
            case "text":
                return Text(String(block, "text") ?? "");
            case "image" when String(block, "data") is { } data && String(block, "mimeType") is { } mime:
                return JsonValue.Object([new("type", "image"), new("data", data), new("mimeType", mime)]);
            case "audio":
                return Text($"[audio {String(block, "mimeType") ?? ""}]".Replace(" ]", "]", StringComparison.Ordinal));
            case "resource" when block.TryGetProperty("resource", out var resource) && resource.ValueKind == JsonValueKind.Object:
                return Text(String(resource, "text") ?? $"[resource {String(resource, "uri") ?? ""} {String(resource, "mimeType") ?? ""}]".TrimEnd());
            case "resource_link":
                return Text($"[resource link {String(block, "uri") ?? ""} {String(block, "name") ?? ""}]".Replace(" ]", "]", StringComparison.Ordinal));
            default:
                return Text(block.GetRawText());
        }
    }

    private static JsonValue Text(string text) => JsonValue.Object([new("type", "text"), new("text", text)]);

    private static string? String(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
}
