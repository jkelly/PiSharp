// Decision 0019 (PiSharp Desktop): how the app finds the background host (docs/desktop-host-api.md section 1). The host writes host.json
// after its server listens and deletes it on a clean stop; the bearer token is the one-line `token` file beside it. PISHARP_DESKTOP_DATA
// overrides the data folder, as the host's --data does.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiSharp.Desktop.Services;

/// <summary><c>host.json</c>.</summary>
public sealed record HostInfo
{
    public required Uri Url { get; init; }
    public int Pid { get; init; }
    public string? Version { get; init; }
    public double StartedAt { get; init; }
    public string? DataDirectory { get; init; }
}

/// <summary>Reads the host's discovery files.</summary>
public static class HostDiscovery
{
    /// <summary>The environment variable that overrides the data folder.</summary>
    public const string DataVariable = "PISHARP_DESKTOP_DATA";

    /// <summary>The host's executable name, next to the app's.</summary>
    public const string HostExecutable = "PiSharp.Desktop.Host.exe";

    /// <summary>The data folder: <paramref name="overrideDirectory"/>, else <c>PISHARP_DESKTOP_DATA</c>, else
    /// <c>%LOCALAPPDATA%\PiSharpDesktop</c>.</summary>
    public static string DataDirectory(string? overrideDirectory = null, Func<string, string?>? environment = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideDirectory)) return Path.GetFullPath(overrideDirectory);
        var fromEnvironment = (environment ?? Environment.GetEnvironmentVariable)(DataVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment)) return Path.GetFullPath(fromEnvironment.Trim());
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiSharpDesktop");
    }

    /// <summary>Parses <c>host.json</c>; null when it is not a usable description (no loopback http URL).</summary>
    public static HostInfo? ParseHostJson(string text)
    {
        JsonObject? json;
        try { json = JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
        if (json?["url"] is not JsonValue urlValue || !urlValue.TryGetValue<string>(out var urlText)) return null;
        if (!Uri.TryCreate(urlText.Trim(), UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttp || !url.IsLoopback) return null;
        return new HostInfo
        {
            Url = new Uri(url.GetLeftPart(UriPartial.Authority) + "/"),
            Pid = Number(json["pid"]) is { } pid ? (int)pid : 0,
            Version = Text(json["version"]),
            StartedAt = Number(json["startedAt"]) ?? 0,
            DataDirectory = Text(json["dataDirectory"]),
        };
    }

    /// <summary>The token file's first line, trimmed; null when it is empty.</summary>
    public static string? ParseToken(string text)
    {
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length == 0 ? null : line;
    }

    /// <summary>Reads <c>host.json</c> and <c>token</c> from <paramref name="dataDirectory"/>; null when either is missing or unusable.</summary>
    public static (HostInfo Info, string Token)? TryRead(string dataDirectory)
    {
        try
        {
            var hostFile = Path.Combine(dataDirectory, "host.json");
            var tokenFile = Path.Combine(dataDirectory, "token");
            if (!File.Exists(hostFile) || !File.Exists(tokenFile)) return null;
            var info = ParseHostJson(ReadShared(hostFile));
            var token = ParseToken(ReadShared(tokenFile));
            return info is null || token is null ? null : (info, token);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>The host executable beside the app, or null when it is not there.</summary>
    public static string? FindHostExecutable(string? appDirectory = null)
    {
        var path = Path.Combine(appDirectory ?? AppContext.BaseDirectory, HostExecutable);
        return File.Exists(path) ? path : null;
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static double? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;
}
