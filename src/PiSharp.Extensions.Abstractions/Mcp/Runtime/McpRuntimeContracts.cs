using System.Collections.Immutable;
using PiSharp.Contracts;
using PiSharp.Extensions.Mcp.Configuration;

namespace PiSharp.Extensions.Mcp.Runtime;

public sealed record McpProgress(double Progress, double? Total = null, string? Message = null);
public delegate ValueTask McpProgressCallback(McpProgress progress, CancellationToken cancellationToken);
public sealed record McpInvocationIdentity(string OwnerId, long OwnerGeneration, long SessionGeneration,
    string ToolCallId, string? ParentToolCallId);
public sealed record McpRequestOptions(double TimeoutMilliseconds, McpProgressCallback? OnProgress = null)
{
    /// <summary>transports/transport.ts DEFAULT_MAX_MESSAGE_BYTES: one response message of up to 16 MiB.</summary>
    public int MaximumResponseBytes { get; init; } = 16 * 1024 * 1024;
    /// <summary>Native captured identity, not an MCP wire parameter or remote permission grant.</summary>
    public McpInvocationIdentity? InvocationIdentity { get; init; }
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
    public Func<JsonData, CancellationToken, ValueTask<string>>? OnExtensionResult { get; init; }
}

/// <summary>
/// One explicitly admitted MCP request channel lease. Its adapter owns JSON-RPC framing, correlation,
/// physical sends/cancellation writes, progress-reset timeout and incoming requests. Returned operations
/// must join those originals and admitted progress callbacks, including cancellation/failure cleanup.
/// No implementation may abandon a physical request merely because an await was canceled.
/// </summary>
public interface IMcpAdmittedRequestChannel
{
    bool SendsHeaders => false;
    ValueTask StartAsync(CancellationToken cancellationToken);
    ValueTask ConfigureRootsAsync(JsonData roots, CancellationToken cancellationToken) =>
        ValueTask.FromException(new NotSupportedException("This admitted channel has no roots/list handler."));
    ValueTask<JsonData> RequestAsync(string method, JsonData? parameters, McpRequestOptions options, CancellationToken cancellationToken);
    ValueTask NotifyAsync(string method, JsonData? parameters, CancellationToken cancellationToken);
    ValueTask SetProtocolVersionAsync(string protocolVersion, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    ValueTask<McpSubscriptionHandle> ListenAsync(JsonData? parameters, McpRequestOptions options, CancellationToken cancellationToken) =>
        ValueTask.FromException<McpSubscriptionHandle>(new NotSupportedException("This admitted channel has no subscriptions/listen support."));
    /// <summary>Closes only this lease; joins its physical originals. Repeated calls return the same Task.</summary>
    Task CloseAsync();
}

/// <summary>Opaque retained retirement original. Joining from its borrowed callback must reject
/// before effects; outside that callback repeated joins return the same original Task.</summary>
public interface IMcpAdmittedChannelRetirement { Task JoinAsync(); }
/// <summary>Optional channel-owned notification retirement. Queueing is synchronous and effect-free
/// with respect to physical close; the owner starts close only after the exact notification original
/// returns. External CloseAsync must join the queued retirement and all cleanup originals.</summary>
public interface IMcpNotificationRetirementChannel
{
    bool IsInNotificationCallback { get; }
    IMcpAdmittedChannelRetirement RetireAfterNotification();
}

/// <summary>Transfers a fresh independently closeable admitted lease, never ownership of a global client/process.</summary>
public delegate ValueTask<IMcpAdmittedRequestChannel> McpAdmittedChannelFactory(McpServerEntry entry, CancellationToken cancellationToken);
/// <summary>Pi f9a26365568127461c47a07a37dcb42c140a3ac5 (MIT): packages/mcp/src/client.ts MAX_LIST_PAGES (1,000 tools/list pages) and
/// transports/transport.ts DEFAULT_MAX_MESSAGE_BYTES (16 MiB per message, so per response and per tool schema). The client keeps
/// every listed tool, so the tool count and the whole catalog have no bound of their own.</summary>
public sealed record McpRuntimeLimits(int MaximumPages = 1000, int MaximumTools = int.MaxValue,
    int MaximumSchemaBytes = 16 * 1024 * 1024, int MaximumResponseBytes = 16 * 1024 * 1024, int MaximumCatalogBytes = int.MaxValue);
public sealed record McpRuntimeOptions(long Generation, string ClientVersion, JsonData? Roots = null)
{
    public McpRuntimeLimits Limits { get; init; } = new();
    public string? Protocol { get; init; }
    public string? LogLevel { get; init; }
    public double? ConnectTimeoutMilliseconds { get; init; }
    public Action<Exception>? OnError { get; init; }
}

public sealed class McpInitializeRejectedException(string message, Exception? rejection, Exception? discoverError)
    : IOException(message)
{
    public Exception? Rejection { get; } = rejection;
    public Exception? DiscoverError { get; } = discoverError;
}

public sealed record McpSubscriptionFilter(
    bool ToolsListChanged = false,
    bool PromptsListChanged = false,
    bool ResourcesListChanged = false,
    ImmutableArray<string>? ResourceSubscriptions = null);

public sealed class McpSubscriptionHandle(
    McpSubscriptionFilter notifications,
    Task closed,
    Action close)
{
    public McpSubscriptionFilter Notifications { get; } = notifications;
    public Task Closed { get; } = closed;
    public void Close() => close();
}
public sealed record McpRuntimeSnapshot(long Generation, long Revision, McpServerToolSnapshot Catalog,
    JsonData? InitializeResult, ImmutableArray<JsonData> OriginalTools);
public sealed record McpCatalogPublication(McpRuntimeSnapshot Current, ImmutableArray<McpPlannedTool> Tools,
    ImmutableArray<McpPlannedTool> WithdrawnTools);
public sealed record McpCatalogPublicationReceipt(long Generation, long Revision, bool Published);
/// <summary>
/// The host validates generation/admission and atomically commits through its existing registry/tool pipeline.
/// Return a matching receipt only after original publication/reporting work joins. Failed/uncertain effects
/// are not automatically retried by the bridge. Host lifecycle/publication approval remains external.
/// </summary>
public delegate ValueTask<McpCatalogPublicationReceipt> McpCatalogPublisher(McpCatalogPublication publication, CancellationToken cancellationToken);

public sealed class McpRuntimeProtocolException(string message) : IOException(message);
/// <summary>Definite disconnected channel. Tool calls that may have executed are never replayed by this bridge.</summary>
public sealed class McpRuntimeDisconnectedException(string message) : IOException(message);
