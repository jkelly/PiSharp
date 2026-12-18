// Pi 06a466935536f8c9bcacb2d5efc0fc021be1bdff (MIT): coding-agent/src/core/tools/render-utils.ts.
// Also the rendering parts of coding-agent/src/core/tools/truncate.ts (DEFAULT_MAX_LINES, DEFAULT_MAX_BYTES, formatSize),
// coding-agent/src/core/tools/path-utils.ts (resolveToCwd) and coding-agent/src/utils/paths.ts (resolvePath,
// getCwdRelativePath, formatPathRelativeToCwdOrAbsolute), plus the JavaScript value semantics (JSON.stringify, template
// strings, truthiness, Number#toString) the renderers rely on. stripAnsi and sanitizeBinaryOutput reuse PiSharp.Tools.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Cli.Pi;
using PiSharp.Tools.Processes;
using PiSharp.Tui.Pi;

namespace PiSharp.Cli.Interactive.Mode.Components;

internal static partial class RenderUtils
{
    /// <summary>The clock and timers of the tool timers (Date.now() and setInterval); tests may replace it.</summary>
    public static TimeProvider Time { get; set; } = TimeProvider.System;

    private static double Now() => Time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>formatToolDuration: <c>4.2s</c> below a minute, then <c>1m 30s</c> and <c>2h 3m 4s</c>.</summary>
    public static string FormatToolDuration(double ms)
    {
        var seconds = ms / 1000;
        if (seconds < 60) return seconds.ToString("F1", CultureInfo.InvariantCulture) + "s";

        var totalSeconds = (long)Math.Floor(seconds);
        var minutes = totalSeconds / 60;
        var remainder = totalSeconds % 60;
        if (minutes < 60) return $"{minutes}m {remainder}s";

        return $"{minutes / 60}h {minutes % 60}m {remainder}s";
    }

    /// <summary>startToolTimer: start the row's clock once execution starts. Call from renderCall. The state lives in
    /// <see cref="ToolRenderContext.State"/> (<c>startedAt</c>, <c>endedAt</c>, <c>interval</c>).</summary>
    public static void StartToolTimer(ToolRenderContext context)
    {
        var state = context.State;
        if (context.ExecutionStarted && state.GetValueOrDefault("startedAt") is null)
        {
            state["startedAt"] = Now();
            state["endedAt"] = null;
        }
    }

    /// <summary>toolTimerText: the row's timing line, from renderResult: <c>Elapsed 4.2s</c> while the result is partial, redrawn
    /// every second, and <c>Took 4.2s</c> once it is final. Null when the row has no start time and no recorded duration.</summary>
    public static string? ToolTimerText(ToolRenderContext context, bool isPartial)
    {
        var state = context.State;
        if (state.GetValueOrDefault("startedAt") is not null && isPartial && state.GetValueOrDefault("interval") is null)
            state["interval"] = SetInterval(context.Invalidate, 1000);
        if (!isPartial || context.IsError)
        {
            if (state.GetValueOrDefault("endedAt") is null) state["endedAt"] = Now();
            if (state.GetValueOrDefault("interval") is IDisposable interval)
            {
                interval.Dispose();
                state["interval"] = null;
            }
        }
        // A final result's recorded duration wins: it is monotonic and survives reloads. The renderer's own clock is the
        // fallback for live progress and for results stored without one.
        if (!isPartial && context.DurationMs is { } recorded) return $"Took {FormatToolDuration(recorded)}";
        if (state.GetValueOrDefault("startedAt") is not double started) return null;
        var endTime = state.GetValueOrDefault("endedAt") as double? ?? Now();
        return $"{(isPartial ? "Elapsed" : "Took")} {FormatToolDuration(endTime - started)}";
    }

    /// <summary>setInterval: the callback runs on the synchronization context current at the call (the TUI loop), if any.</summary>
    private static IDisposable SetInterval(Action callback, double milliseconds)
    {
        var context = SynchronizationContext.Current;
        var period = TimeSpan.FromMilliseconds(milliseconds);
        return Time.CreateTimer(_ =>
        {
            if (context is not null) context.Post(_ => callback(), null);
            else callback();
        }, null, period, period);
    }

    /// <summary>os.homedir() (tests may replace it).</summary>
    public static Func<string> HomeDirectory { get; set; } = () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string ShortenPath(JsonNode? path) => path is not null && path.GetValueKind() == JsonValueKind.String ? ShortenPath(path.GetValue<string>()) : "";

    public static string ShortenPath(string path)
    {
        return PiSharp.Cli.Pi.PiPaths.ShortenHomePath(path, HomeDirectory());
    }

    public static string LinkPath(string styledText, string rawPath, string cwd)
    {
        if (!TerminalImage.GetCapabilities().Hyperlinks) return styledText;
        var absolutePath = ToolPaths.ResolvePath(rawPath, cwd);
        string url;
        try { url = new Uri(absolutePath).AbsoluteUri; }
        catch (UriFormatException) { return styledText; }
        return TerminalImage.Hyperlink(styledText, url);
    }

    /// <summary>str(): a string as is, null/undefined as "", anything else null (an invalid argument).</summary>
    public static string? Str(JsonNode? value)
    {
        if (value is null) return "";
        return value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
    }

    /// <summary>parseLineNumber: a finite number, or a non-blank string <c>Number()</c> turns into one; otherwise null.</summary>
    private static double? ParseLineNumber(JsonNode value)
    {
        var number = value.GetValueKind() switch
        {
            JsonValueKind.Number => ToolJson.AsNumber(value),
            JsonValueKind.String when ToolJson.JsTrim(value.GetValue<string>()) is { Length: > 0 } text => ToolJson.StringToNumber(text),
            _ => null
        };
        return number is { } finite && double.IsFinite(finite) ? finite : null;
    }

    /// <summary>formatReadLineRange: the read tool's <c>:start-end</c> label from finite numbers or numeric strings. JSON null (strict
    /// schemas send it for omitted arguments) counts as absent; a malformed offset or limit gives no label.</summary>
    public static string FormatReadLineRange(JsonNode? offset, JsonNode? limit)
    {
        if (offset is null && limit is null) return "";
        var start = offset is null ? 1 : ParseLineNumber(offset);
        if (start is null) return "";
        if (limit is null) return $":{ToolJson.JsNumber(start.Value)}";
        if (ParseLineNumber(limit) is not { } count) return "";
        var end = start.Value + count - 1;
        return $":{ToolJson.JsNumber(start.Value)}{(end != 0 && !double.IsNaN(end) ? "-" + ToolJson.JsNumber(end) : "")}";
    }

    public static string ReplaceTabs(string text) => text.Replace("\t", "   ", StringComparison.Ordinal);

    public static string NormalizeDisplayText(string text) => text.Replace("\r", "", StringComparison.Ordinal);

    public static string GetTextOutput(JsonNode? result, bool showImages)
    {
        if (result is null) return "";

        var content = ToolJson.Get(result, "content") as JsonArray ?? [];
        var textBlocks = content.Where(c => ToolJson.GetString(c, "type") == "text").ToList();
        var imageBlocks = content.Where(c => ToolJson.GetString(c, "type") == "image").ToList();

        // Security review 2026-12-17 (M10): C1 controls (CSI U+009B, OSC U+009D, ...) and DEL are removed too.
        var output = string.Join("\n", textBlocks.Select(c => TextUtils.SanitizeUntrustedText(
            ShellAnsiText.SanitizeBinaryOutput(ShellAnsiText.StripAnsi(ToolJson.TruthyString(ToolJson.Get(c, "text")))).Replace("\r", "", StringComparison.Ordinal))));

        var caps = TerminalImage.GetCapabilities();
        if (imageBlocks.Count > 0 && (caps.Images == ImageProtocol.None || !showImages))
        {
            var imageIndicators = string.Join("\n", imageBlocks.Select(img =>
            {
                var mime = ToolJson.GetString(img, "mimeType");
                var mimeType = mime ?? "image/unknown";
                var data = ToolJson.GetString(img, "data");
                var dims = !string.IsNullOrEmpty(data) && !string.IsNullOrEmpty(mime) ? TerminalImage.GetImageDimensions(data, mime) : null;
                return TerminalImage.ImageFallback(mimeType, dims);
            }));
            output = output.Length > 0 ? output + "\n" + imageIndicators : imageIndicators;
        }

        return output;
    }

    private const int CollapsedArgsChars = 100;

    /// <summary>
    /// Generic tool call header: the title followed by the arguments. Collapsed, they are <c>key=value</c> pairs on the title line,
    /// cut to 100 characters. Expanded, each is a <c>key: value</c> line below the title, with strings shown raw and continuation
    /// lines indented.
    /// </summary>
    public static string FormatToolCallWithArgs(string title, JsonNode? args, Theme theme, bool expanded)
    {
        var header = theme.Fg("toolTitle", theme.Bold(title));
        if (args is null) return header;
        var entries = args is JsonObject obj
            ? obj.Select(pair => (pair.Key, pair.Value)).ToList()
            : [("args", args)];
        if (entries.Count == 0) return header;
        if (expanded)
        {
            var lines = entries.Select(entry =>
            {
                var text = entry.Value is not null && entry.Value.GetValueKind() == JsonValueKind.String
                    ? entry.Value.GetValue<string>() : ToolJson.Stringify(entry.Value, 2);
                return $"  {entry.Key}: {string.Join("\n    ", ReplaceTabs(text).Replace("\r", "", StringComparison.Ordinal).Split('\n'))}";
            });
            return header + "\n" + theme.Fg("muted", string.Join("\n", lines));
        }
        var pairs = string.Join(" ", entries.Select(entry => $"{entry.Key}={ToolJson.Stringify(entry.Value)}"));
        var preview = pairs.Length > CollapsedArgsChars ? pairs[..(CollapsedArgsChars - 3)] + "..." : pairs;
        return header + " " + theme.Fg("muted", preview);
    }

    public static string InvalidArgText(Theme theme) => theme.Fg("error", "[invalid arg]");

    public static string RenderToolPath(string? rawPath, Theme theme, string cwd, string? emptyFallback = null)
    {
        if (rawPath is null) return InvalidArgText(theme);
        var value = rawPath.Length > 0 ? rawPath : emptyFallback;
        if (string.IsNullOrEmpty(value)) return theme.Fg("toolOutput", "...");
        return LinkPath(theme.Fg("accent", ShortenPath(value)), value, cwd);
    }

    /// <summary>The expand hint used by the collapsed previews: <c>... (N more lines, ctrl+o to expand)</c>.</summary>
    internal static string MoreLinesHint(Theme theme, string text) =>
        theme.Fg("muted", text) + " " + KeybindingHints.KeyHint("app.tools.expand", "to expand") + theme.Fg("muted", ")");
}

/// <summary>truncate.ts: the limits and size formatting the renderers show.</summary>
internal static class ToolTruncate
{
    public const int DefaultMaxLines = 2000;
    public const int DefaultMaxBytes = 50 * 1024;

    /// <summary>Format bytes as human-readable size.</summary>
    public static string FormatSize(double bytes)
    {
        if (bytes < 1024) return ToolJson.JsNumber(bytes) + "B";
        if (bytes < 1024 * 1024) return (bytes / 1024).ToString("F1", CultureInfo.InvariantCulture) + "KB";
        return (bytes / (1024 * 1024)).ToString("F1", CultureInfo.InvariantCulture) + "MB";
    }
}

/// <summary>path-utils.ts resolveToCwd and utils/paths.ts resolvePath / formatPathRelativeToCwdOrAbsolute.</summary>
internal static partial class ToolPaths
{
    [GeneratedRegex("[  -   　]", RegexOptions.CultureInvariant)]
    private static partial Regex UnicodeSpaces();

    /// <summary>resolvePath with the default options (tilde expansion).</summary>
    public static string ResolvePath(string input, string baseDirectory) => PiPaths.ResolvePath(input, baseDirectory, RenderUtils.HomeDirectory());

    /// <summary>Resolve a path relative to the given cwd. Handles ~ expansion, unicode spaces, a leading @ and absolute paths.</summary>
    public static string ResolveToCwd(string filePath, string cwd)
    {
        var normalized = UnicodeSpaces().Replace(filePath, " ");
        if (normalized.StartsWith('@')) normalized = normalized[1..];
        return ResolvePath(normalized, cwd);
    }

    public static string? GetCwdRelativePath(string filePath, string cwd)
    {
        var resolvedCwd = ResolvePath(cwd, Environment.CurrentDirectory);
        var resolvedPath = ResolvePath(filePath, resolvedCwd);
        var relativePath = Relative(resolvedCwd, resolvedPath);
        var isInsideCwd = relativePath.Length == 0 ||
            (relativePath != ".." && !relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relativePath));
        return isInsideCwd ? (relativePath.Length > 0 ? relativePath : ".") : null;
    }

    public static string FormatPathRelativeToCwdOrAbsolute(string filePath, string cwd)
    {
        var absolutePath = ResolvePath(filePath, cwd);
        return (GetCwdRelativePath(absolutePath, cwd) ?? absolutePath).Replace(Path.DirectorySeparatorChar, '/');
    }

    /// <summary>node:path relative(): "" for the same path, the target itself across Windows drives.</summary>
    public static string Relative(string from, string to)
    {
        var relative = Path.GetRelativePath(from, to);
        return relative == "." ? "" : relative;
    }
}

/// <summary>JavaScript value semantics over System.Text.Json nodes.</summary>
internal static class ToolJson
{
    /// <summary>A property of an object node, null when absent, JSON null or not an object.</summary>
    public static JsonNode? Get(JsonNode? node, string name) => node is JsonObject obj && obj.TryGetPropertyValue(name, out var value) ? value : null;

    /// <summary><c>value !== undefined</c>: the property is present (JSON null included).</summary>
    public static bool Has(JsonNode? node, string name) => node is JsonObject obj && obj.ContainsKey(name);

    public static string? GetString(JsonNode? node, string name) => AsString(Get(node, name));

    public static string? AsString(JsonNode? value) => value is not null && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    public static double? AsNumber(JsonNode? value) => value is not null && value.GetValueKind() == JsonValueKind.Number
        ? double.Parse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture) : null;

    public static double? GetNumber(JsonNode? node, string name) => AsNumber(Get(node, name));

    private static bool IsJsWhitespace(char c) => c is '\t' or '\n' or '\v' or '\f' or '\r' or ' ' or '\u00a0' or '\u1680'
        or (>= '\u2000' and <= '\u200a') or '\u2028' or '\u2029' or '\u202f' or '\u205f' or '\u3000' or '\ufeff';

    /// <summary>String.prototype.trim().</summary>
    public static string JsTrim(string text)
    {
        int start = 0, end = text.Length;
        while (start < end && IsJsWhitespace(text[start])) start++;
        while (end > start && IsJsWhitespace(text[end - 1])) end--;
        return text[start..end];
    }

    private static readonly Regex DecimalLiteral = new(@"^[+-]?(?:[0-9]+\.?[0-9]*|\.[0-9]+)(?:[eE][+-]?[0-9]+)?\z", RegexOptions.CultureInvariant);

    /// <summary><c>Number(string)</c>: trimmed; empty is 0; <c>0x</c>/<c>0o</c>/<c>0b</c> integers; signed Infinity; a decimal
    /// literal; anything else NaN.</summary>
    public static double StringToNumber(string input)
    {
        var text = JsTrim(input);
        if (text.Length == 0) return 0;
        if (text is "Infinity" or "+Infinity") return double.PositiveInfinity;
        if (text == "-Infinity") return double.NegativeInfinity;
        var radix = text.Length > 2 && text[0] == '0' ? text[1] switch { 'x' or 'X' => 16, 'o' or 'O' => 8, 'b' or 'B' => 2, _ => 0 } : 0;
        if (radix != 0)
        {
            double value = 0;
            foreach (var c in text.AsSpan(2))
            {
                var digit = char.IsAsciiDigit(c) ? c - '0' : char.IsAsciiLetter(c) ? (c | 0x20) - 'a' + 10 : 99;
                if (digit >= radix) return double.NaN;
                value = value * radix + digit;
            }
            return value;
        }
        return DecimalLiteral.IsMatch(text) ? double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture) : double.NaN;
    }

    /// <summary><c>value || ""</c> for a value expected to be a string.</summary>
    public static string TruthyString(JsonNode? value) => Truthy(value) ? Template(value) : "";

    public static bool Truthy(JsonNode? value)
    {
        if (value is null) return false;
        return value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>().Length > 0,
            JsonValueKind.Number => AsNumber(value) is { } number && number != 0 && !double.IsNaN(number),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => false,
            _ => true
        };
    }

    /// <summary>String(value) / a template literal substitution.</summary>
    public static string Template(JsonNode? value)
    {
        if (value is null) return "null";
        return value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>(),
            JsonValueKind.Number => JsNumber(AsNumber(value)!.Value),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Array => string.Join(",", value.AsArray().Select(item => item is null ? "" : Template(item))),
            JsonValueKind.Object => "[object Object]",
            _ => "null"
        };
    }

    /// <summary>JSON.stringify(value) or JSON.stringify(value, null, indent).</summary>
    public static string Stringify(JsonNode? value, int indent = 0)
    {
        var builder = new StringBuilder();
        Write(builder, value, indent > 0 ? new string(' ', indent) : null, "");
        return builder.ToString();
    }

    private static void Write(StringBuilder builder, JsonNode? value, string? indent, string current)
    {
        switch (value)
        {
            case null: builder.Append("null"); return;
            case JsonObject obj:
                if (obj.Count == 0) { builder.Append("{}"); return; }
                builder.Append('{');
                var inner = current + indent;
                var first = true;
                foreach (var (key, item) in obj)
                {
                    if (!first) builder.Append(',');
                    first = false;
                    if (indent is not null) builder.Append('\n').Append(inner);
                    Quote(builder, key);
                    builder.Append(indent is not null ? ": " : ":");
                    Write(builder, item, indent, inner);
                }
                if (indent is not null) builder.Append('\n').Append(current);
                builder.Append('}');
                return;
            case JsonArray array:
                if (array.Count == 0) { builder.Append("[]"); return; }
                builder.Append('[');
                var nested = current + indent;
                for (var index = 0; index < array.Count; index++)
                {
                    if (index > 0) builder.Append(',');
                    if (indent is not null) builder.Append('\n').Append(nested);
                    Write(builder, array[index], indent, nested);
                }
                if (indent is not null) builder.Append('\n').Append(current);
                builder.Append(']');
                return;
        }
        switch (value.GetValueKind())
        {
            case JsonValueKind.String: Quote(builder, value.GetValue<string>()); return;
            case JsonValueKind.Number:
                var number = AsNumber(value)!.Value;
                builder.Append(double.IsFinite(number) ? JsNumber(number) : "null");
                return;
            case JsonValueKind.True: builder.Append("true"); return;
            case JsonValueKind.False: builder.Append("false"); return;
            default: builder.Append("null"); return;
        }
    }

    /// <summary>JSON.stringify's QuoteJSONString (well-formed: lone surrogates escaped).</summary>
    public static void Quote(StringBuilder builder, string text)
    {
        builder.Append('"');
        for (var index = 0; index < text.Length; index++)
        {
            var c = text[index];
            switch (c)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\b': builder.Append("\\b"); break;
                case '\f': builder.Append("\\f"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                default:
                    if (c < 0x20) builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else if (char.IsHighSurrogate(c) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1])) { builder.Append(c).Append(text[index + 1]); index++; }
                    else if (char.IsSurrogate(c)) builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else builder.Append(c);
                    break;
            }
        }
        builder.Append('"');
    }

    /// <summary>Number.prototype.toString() for a double (shortest round-trip digits, JavaScript exponent rules).</summary>
    public static string JsNumber(double value)
    {
        if (double.IsNaN(value)) return "NaN";
        if (double.IsPositiveInfinity(value)) return "Infinity";
        if (double.IsNegativeInfinity(value)) return "-Infinity";
        if (value == 0) return "0";
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        var sign = "";
        if (text.StartsWith('-')) { sign = "-"; text = text[1..]; }
        var mantissa = text; var exponent = 0;
        var e = text.IndexOfAny(['E', 'e']);
        if (e >= 0) { mantissa = text[..e]; exponent = int.Parse(text[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture); }
        var dot = mantissa.IndexOf('.');
        var integer = dot < 0 ? mantissa : mantissa[..dot];
        var fraction = dot < 0 ? "" : mantissa[(dot + 1)..];
        var all = integer + fraction;
        var trimmed = all.TrimStart('0');
        var leadingZeros = all.Length - trimmed.Length;
        var n = integer.Length + exponent - leadingZeros;
        var digits = trimmed.TrimEnd('0');
        var k = digits.Length;
        if (k <= n && n <= 21) return sign + digits + new string('0', n - k);
        if (0 < n && n <= 21) return sign + digits[..n] + "." + digits[n..];
        if (-6 < n && n <= 0) return sign + "0." + new string('0', -n) + digits;
        var exp = n - 1;
        var expText = exp >= 0 ? "+" + exp.ToString(CultureInfo.InvariantCulture) : exp.ToString(CultureInfo.InvariantCulture);
        return k == 1 ? sign + digits + "e" + expText : sign + digits[0] + "." + digits[1..] + "e" + expText;
    }
}
