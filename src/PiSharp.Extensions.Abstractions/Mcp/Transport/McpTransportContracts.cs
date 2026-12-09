using System.Collections.Immutable;
using PiSharp.Contracts;

namespace PiSharp.Extensions.Mcp.Transport;

/// <summary>Host-admitted independent process lease. Input writes stdin; Output reads stdout. Streams remain borrowed.</summary>
public interface IMcpAdmittedDuplexLease
{
    Stream Input { get; }
    Stream Output { get; }
    Task StartAsync(CancellationToken cancellationToken);
    /// <summary>Request stop/unblock pipes, then join owned process/pipe/stderr originals. Stable Task/fault.</summary>
    Task CloseAsync();
}
/// <summary>Explicit admitted send. Return/failure joins the original send; caller transfers response ownership.</summary>
public delegate ValueTask<HttpResponseMessage> McpHttpExchange(HttpRequestMessage request, CancellationToken cancellationToken);

/// <summary>A fresh request-specific lease. Creation has no effects. Stop initiates physical abort
/// before joining the actual SendAsync/header original, and fences any later send. It must not dispose
/// a borrowed global client. Repeated StopAsync calls return the same original Task.</summary>
public interface IMcpAdmittedHttpRequestOperation
{
    ValueTask<HttpResponseMessage> SendAsync(CancellationToken cancellationToken);
    Task StopAsync();
}
public delegate IMcpAdmittedHttpRequestOperation McpAdmittedHttpRequestFactory(HttpRequestMessage request);
/// <summary>Pi f9a26365568127461c47a07a37dcb42c140a3ac5 (MIT): packages/mcp/src/transports/transport.ts DEFAULT_MAX_MESSAGE_BYTES (16 MiB per
/// message). The client correlates any number of requests in flight and answers any number of server requests over a
/// connection's lifetime (client.ts has no count bound), so the request and callback counts are unbounded by default.</summary>
public sealed record McpTransportLimits(int MaximumFrameBytes = 16 * 1024 * 1024, int ReadBufferBytes = 4096,
    int MaximumInflight = int.MaxValue, int MaximumCallbacks = int.MaxValue, long MaximumRequestId = 9_007_199_254_740_991);
/// <summary>All HTTP stream/session effects opt in explicitly. Resumption reopens GET only; never replays POST.</summary>
public sealed record McpHttpProfile(bool OpenGetStream, bool DeleteSessionOnClose, int MaximumReconnects = 0,
    int InitialReconnectMilliseconds = 1000, int MaximumReconnectMilliseconds = 30000, int DeleteTimeoutMilliseconds = 1000);
public sealed record McpHttpBinding(Uri Endpoint, ImmutableDictionary<string, string> Headers, McpHttpProfile Profile);
/// <summary>Receiver is a bounded quick dispatch, not an awaited lifecycle callback. Owner retains dispatched originals.</summary>
public sealed record McpWireCallbacks(Func<JsonData, ValueTask> Receive, Action<Exception> Disconnected)
{
    /// <summary>Optional nonfatal framing/error notification. Disconnected retains terminal semantics.</summary>
    public Action<Exception>? Error { get; init; }
}
public interface IMcpWireTransport
{
    bool SendsHeaders => false;
    Task StartAsync(McpWireCallbacks callbacks, CancellationToken cancellationToken);
    Task SendAsync(JsonData message, CancellationToken cancellationToken);
    Task SendAsync(JsonData message, IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken) => SendAsync(message, cancellationToken);
    Task SetProtocolVersionAsync(string version, CancellationToken cancellationToken);
    Task CloseAsync();
}
public delegate ValueTask McpNotificationHandler(string method, JsonData? parameters, CancellationToken cancellationToken);
public sealed class McpRemoteErrorException(double code, string message, JsonData? data = null) : IOException(message)
{
    public double Code { get; } = code;
    public new JsonData? Data { get; } = data;
}
public sealed class McpRequestTimeoutException(double milliseconds) : TimeoutException("MCP request timed out")
{
    public double TimeoutMilliseconds { get; } = milliseconds;
}
public sealed class McpHttpStatusException(int statusCode, bool sessionExpired = false, string responseText = "",
    bool responseTruncated = false) : IOException(Describe(statusCode, responseText))
{
    public int StatusCode { get; } = statusCode;
    public bool SessionExpired { get; } = sessionExpired;
    public string ResponseText { get; } = responseText;
    public bool ResponseTruncated { get; } = responseTruncated;
    private static string Describe(int status, string body)
    {
        var text = body.Trim();
        if (text.Length > 200)
        {
            var length = char.IsHighSurrogate(text[196]) ? 196 : 197;
            text = text[..length] + "...";
        }
        return "MCP HTTP status " + status + (text.Length == 0 ? "" : ": " + text);
    }
}
