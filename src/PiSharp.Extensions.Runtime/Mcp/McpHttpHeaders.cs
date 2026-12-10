using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PiSharp.Extensions.Runtime.Mcp;

internal sealed record McpToolHeaderBinding(ImmutableArray<string> Path, string Header);

internal static partial class McpHttpHeaders
{
    private const string HeaderAnnotation = "x-mcp-header";
    private const int MaxSchemaDepth = 64;
    private static readonly HashSet<string> PrimitiveTypes = new(StringComparer.Ordinal) { "string", "integer", "boolean" };
    private static readonly HashSet<string> DataKeywords = new(StringComparer.Ordinal) { "const", "default", "enum", "examples" };

    [GeneratedRegex(@"^=\?base64\?.*\?=$", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Base64SentinelRegex();

    [GeneratedRegex(@"^[!#$%&'*+\-.^_`|~0-9A-Za-z]+$", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderTokenRegex();

    public static string EncodeHeaderValue(string value)
    {
        var plain = string.Equals(value, value.Trim(), StringComparison.Ordinal) && !Base64SentinelRegex().IsMatch(value);
        for (var i = 0; plain && i < value.Length; i++)
        {
            var code = value[i];
            plain = code is >= (char)0x20 and <= (char)0x7e;
        }
        return plain ? value : $"=?base64?{Convert.ToBase64String(Encoding.UTF8.GetBytes(value))}?=";
    }

    public static Dictionary<string, string> StandardRequestHeaders(string method, JsonElement? parameters)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["Mcp-Method"] = method };
        string? name = null;
        if (parameters is { ValueKind: JsonValueKind.Object } obj)
        {
            if (method == "resources/read" && obj.TryGetProperty("uri", out var uri) && uri.ValueKind == JsonValueKind.String)
                name = uri.GetString();
            else if (method is "tools/call" or "prompts/get" && obj.TryGetProperty("name", out var toolOrPrompt) && toolOrPrompt.ValueKind == JsonValueKind.String)
                name = toolOrPrompt.GetString();
        }
        if (name is not null) headers["Mcp-Name"] = EncodeHeaderValue(name);
        return headers;
    }

    public static bool TryReadToolHeaderBindings(JsonElement inputSchema, out ImmutableArray<McpToolHeaderBinding> bindings, out string? reason)
    {
        var list = ImmutableArray.CreateBuilder<McpToolHeaderBinding>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? problem = null;

        void Visit(JsonElement schema, ImmutableArray<string>? path, int depth)
        {
            if (problem is not null || depth > MaxSchemaDepth) return;
            if (schema.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in schema.EnumerateArray()) Visit(item, null, depth + 1);
                return;
            }
            if (schema.ValueKind != JsonValueKind.Object) return;
            if (schema.TryGetProperty(HeaderAnnotation, out var annotationValue))
            {
                if (path is null) { problem = $"{HeaderAnnotation} outside of nested properties"; return; }
                var error = ValidateAnnotation(schema, annotationValue, seen, out var header);
                if (error is not null) { problem = error; return; }
                seen.Add(header!);
                list.Add(new(path.Value, header!));
            }
            foreach (var property in schema.EnumerateObject())
            {
                if (property.Name == "properties" && path is not null && property.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var nested in property.Value.EnumerateObject())
                        Visit(nested.Value, path.Value.Add(nested.Name), depth + 1);
                }
                else if (property.Name != HeaderAnnotation && !DataKeywords.Contains(property.Name))
                {
                    Visit(property.Value, null, depth + 1);
                }
            }
        }

        if (inputSchema.ValueKind == JsonValueKind.Object)
        {
            if (inputSchema.TryGetProperty("properties", out var rootProps) && rootProps.ValueKind == JsonValueKind.Object)
                foreach (var property in rootProps.EnumerateObject())
                    Visit(property.Value, [property.Name], 1);
            foreach (var property in inputSchema.EnumerateObject())
            {
                if (property.Name == HeaderAnnotation) problem ??= $"{HeaderAnnotation} on the schema root";
                else if (property.Name != "properties" && !DataKeywords.Contains(property.Name)) Visit(property.Value, null, 1);
            }
        }

        if (problem is not null) { bindings = []; reason = problem; return false; }
        bindings = list.ToImmutable(); reason = null; return true;
    }

    private static string? ValidateAnnotation(JsonElement schema, JsonElement headerValue, HashSet<string> seen, out string? header)
    {
        header = null;
        if (headerValue.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(headerValue.GetString()))
            return $"{HeaderAnnotation} must be a non-empty string";
        var candidate = headerValue.GetString()!;
        if (!HeaderTokenRegex().IsMatch(candidate))
            return $"{HeaderAnnotation} \"{candidate}\" is not a valid header name";
        if (seen.Contains(candidate))
            return $"{HeaderAnnotation} \"{candidate}\" is not unique";
        if (!schema.TryGetProperty("type", out var typeProp))
            return $"{HeaderAnnotation} \"{candidate}\" must be on a string, integer, or boolean property";

        string? resolvedType = null;
        if (typeProp.ValueKind == JsonValueKind.Array)
        {
            var nonNull = new List<JsonElement>();
            foreach (var item in typeProp.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() == "null") continue;
                nonNull.Add(item);
            }
            if (nonNull.Count == 1 && nonNull[0].ValueKind == JsonValueKind.String)
                resolvedType = nonNull[0].GetString();
        }
        else if (typeProp.ValueKind == JsonValueKind.String)
        {
            resolvedType = typeProp.GetString();
        }

        if (resolvedType is null || !PrimitiveTypes.Contains(resolvedType))
            return $"{HeaderAnnotation} \"{candidate}\" must be on a string, integer, or boolean property";

        header = candidate;
        return null;
    }

    public static Dictionary<string, string> ToolParamHeaders(IReadOnlyList<McpToolHeaderBinding> bindings, JsonElement? arguments)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var binding in bindings)
        {
            var current = arguments;
            foreach (var segment in binding.Path)
            {
                if (current is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty(segment, out var next))
                {
                    current = null;
                    break;
                }
                current = next;
            }
            if (current is { } leaf && TryEncodeParamValue(leaf, out var encoded))
                headers[$"Mcp-Param-{binding.Header}"] = encoded;
        }
        return headers;
    }

    private static bool TryEncodeParamValue(JsonElement value, out string encoded)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                encoded = EncodeHeaderValue(value.GetString()!);
                return true;
            case JsonValueKind.True:
                encoded = "true";
                return true;
            case JsonValueKind.False:
                encoded = "false";
                return true;
            case JsonValueKind.Number:
                if (value.TryGetInt64(out var int64)) { encoded = int64.ToString(CultureInfo.InvariantCulture); return true; }
                if (value.TryGetDouble(out var dbl) && double.IsFinite(dbl) && dbl == Math.Truncate(dbl))
                { encoded = dbl.ToString("0", CultureInfo.InvariantCulture); return true; }
                break;
        }
        encoded = "";
        return false;
    }
}
