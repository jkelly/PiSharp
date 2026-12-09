using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using PiSharp.Contracts;
using PiSharp.Extensions;
using PiSharp.Extensions.Mcp.Configuration;
using PiSharp.Extensions.Mcp.Resources;
using PiSharp.Extensions.Mcp.Runtime;
using PiSharp.Extensions.Mcp.Transport;

namespace PiSharp.Extensions.Runtime.Mcp;

/// <summary>Admitted MCP session method bridge. No ambient transport acquisition, host publication or credentials.</summary>
public sealed class McpServerRuntime : IAsyncDisposable
{
    private sealed class StatelessInitializeException(string message) : IOException(message);
    private sealed class Connection(IMcpAdmittedRequestChannel channel)
    {
        internal IMcpAdmittedRequestChannel Channel { get; } = channel;
        internal Lazy<Task> Close { get; } = new(channel.CloseAsync, LazyThreadSafetyMode.ExecutionAndPublication);
        internal JsonData? Initialize;
        internal bool HasTools, HasResources, Ready, Stateless, ToolsListChanged;
        internal string? Instructions;
        internal Dictionary<string, ImmutableArray<McpToolHeaderBinding>> ToolHeaders = new(StringComparer.Ordinal);
        internal Task? WatchTask;
    }
    private const string StatelessProtocolVersion = "2026-07-28";
    private const double DiscoverAfterInitializeTimeoutMilliseconds = 10_000;
    private const double RestartConnectTimeoutMilliseconds = 10_000;
    private const int MaxInputRounds = 16;
    private const long HeaderMismatchErrorCode = -32020;
    private static readonly HashSet<string> InputMethods = new(StringComparer.Ordinal) { "tools/call", "resources/read", "prompts/get" };
    private static readonly TimeSpan[] ListenRetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)];
    private readonly AsyncLocal<bool> watchingToolChanges = new();
    private readonly object gate = new();
    // Replaced by ReconfigureAsync (`/mcp` enable, disable and exposure) under the gate; the connection stays the same.
    private McpServerEntry entry;
    private readonly McpRuntimeOptions options;
    private readonly McpAdmittedChannelFactory acquire;
    private readonly McpCatalogPublisher publish;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim publicationGate = new(1, 1), refreshGate = new(1, 1);
    private readonly AsyncLocal<bool> publishing = new();
    private readonly HashSet<Task> operations = [];
    private readonly Lazy<Task> close;
    private Lazy<Task<Connection>>? opening;
    private Connection? connection;
    private sealed record Retirement(Connection Connection, IMcpAdmittedChannelRetirement? Deferred)
    {
        internal Task JoinAsync() => Deferred?.JoinAsync() ?? Connection.Close.Value;
    }
    private readonly Dictionary<Connection, Retirement> retiring = [];
    private McpRuntimeSnapshot snapshot;
    private ImmutableDictionary<string, string> nameOwners = ImmutableDictionary<string, string>.Empty;
    private ImmutableArray<McpPlannedTool> planned = [];
    private bool closed;
    private Exception? publicationFailure;

    public McpServerRuntime(McpServerEntry entry, McpRuntimeOptions options, McpAdmittedChannelFactory acquire, McpCatalogPublisher publish)
    {
        this.entry = entry ?? throw new ArgumentNullException(nameof(entry));
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        this.acquire = acquire ?? throw new ArgumentNullException(nameof(acquire));
        this.publish = publish ?? throw new ArgumentNullException(nameof(publish));
        if (acquire.GetInvocationList().Length != 1 || publish.GetInvocationList().Length != 1)
            throw new ArgumentException("One owning channel acquisition and catalog publisher required.");
        if (options.Generation <= 0 || string.IsNullOrEmpty(options.ClientVersion) ||
            options.Roots is { } roots && roots.Value.ValueKind != JsonValueKind.Array) throw new ArgumentException("MCP generation/version/roots shape differs.", nameof(options));
        if (options.Limits is not { MaximumPages: > 0 and <= 1000, MaximumTools: > 0, MaximumSchemaBytes: > 0,
            MaximumResponseBytes: > 0, MaximumCatalogBytes: > 0 }) throw new ArgumentException("Finite positive MCP limits required.", nameof(options));
        snapshot = new(options.Generation, 0, new(entry, [], Connected: false), null, []);
        close = new(CloseCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public McpRuntimeSnapshot Snapshot { get { lock (gate) return snapshot; } }

    /// <summary>Capture a resource callback from this ready runtime, with the actual prepared invocation.
    /// No channel escapes; the captured runtime generation remains distinct from extension owner generation.</summary>
    public McpResourceServer CaptureResourceServer(IExtensionToolInvocationContext invocation)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (publishing.Value) throw new InvalidOperationException("MCP callback cannot capture its owning runtime.");
        var identity = new McpInvocationIdentity(invocation.OwnerId, invocation.OwnerGeneration, invocation.SessionGeneration, invocation.ToolCallId, invocation.ParentToolCallId);
        if (string.IsNullOrWhiteSpace(identity.OwnerId) || identity.OwnerGeneration <= 0 || identity.SessionGeneration <= 0 || identity.ToolCallId is null)
            throw new InvalidOperationException("Resource capture requires an actual native invocation identity.");
        lock (gate)
        {
            if (closed) throw new ObjectDisposedException(nameof(McpServerRuntime));
            if (publicationFailure is not null || connection is not { Ready: true, HasResources: true } || !snapshot.Catalog.Connected)
                throw new InvalidOperationException("Only a ready admitted resource runtime can be captured.");
        }
        ValueTask<JsonData> Request(long generation, string method, JsonData? parameters, McpRequestOptions requestOptions, CancellationToken token)
        {
            if (requestOptions.InvocationIdentity != identity) throw new InvalidOperationException("Resource callback belongs to a different captured invocation.");
            return new(RequestResourceAsync(generation, method, parameters, requestOptions, invocation, token));
        }
        return new(entry.Name, options.Generation, entry.Config.TimeoutSeconds * 1000, Request);
    }

    /// <summary>Prepared host resource dispatch through the existing operation/connection/retirement owner.
    /// A definite disconnect retires this lease once; the read/list original is never replayed.</summary>
    public Task<JsonData> RequestResourceAsync(long capturedGeneration, string method, JsonData? parameters,
        McpRequestOptions requestOptions, IExtensionToolInvocationContext invocation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requestOptions); ArgumentNullException.ThrowIfNull(invocation);
        if (publishing.Value) throw new InvalidOperationException("MCP callback cannot reenter an owning runtime operation.");
        if (capturedGeneration != options.Generation) throw new InvalidOperationException("Stale captured MCP resource generation.");
        var identity = new McpInvocationIdentity(invocation.OwnerId, invocation.OwnerGeneration, invocation.SessionGeneration, invocation.ToolCallId, invocation.ParentToolCallId);
        if (requestOptions.InvocationIdentity != identity || string.IsNullOrWhiteSpace(identity.OwnerId) || identity.OwnerGeneration <= 0 ||
            identity.SessionGeneration <= 0 || identity.ToolCallId is null)
            throw new InvalidOperationException("Resource requests require the actual captured native invocation identity.");
        if (!double.IsFinite(requestOptions.TimeoutMilliseconds) || requestOptions.TimeoutMilliseconds <= 0 || requestOptions.MaximumResponseBytes <= 0 || requestOptions.OnProgress is not null)
            throw new ArgumentException("Bounded resource request options with runtime-owned progress required.", nameof(requestOptions));
        if (method is not ("resources/list" or "resources/templates/list" or "resources/read")) throw new ArgumentException("Only resource methods are admitted.", nameof(method));
        if (parameters is not null && parameters.Value.ValueKind != JsonValueKind.Object) throw new ArgumentException("Resource parameters must be an object.", nameof(parameters));
        var key = method == "resources/read" ? "uri" : "cursor";
        if (parameters is not null && (parameters.Value.EnumerateObject().Any(property => property.Name != key) ||
            parameters.Value.TryGetProperty(key, out var supplied) && supplied.ValueKind != JsonValueKind.String) ||
            method == "resources/read" && (parameters is null || !String(parameters.Value, "uri", out var uri) || string.IsNullOrWhiteSpace(uri)))
            throw new ArgumentException("Invalid resource method parameters.", nameof(parameters));
        return ResourceRetriedAsync(method, parameters, requestOptions, invocation, cancellationToken);
    }
    /// <summary>runtime.ts withClient(readOnly): reading and listing resources is retried once after a transient HTTP error (250 ms
    /// later), and once on a new session when the server no longer knows the session.</summary>
    private async Task<JsonData> ResourceRetriedAsync(string method, JsonData? parameters, McpRequestOptions requestOptions,
        IExtensionToolInvocationContext invocation, CancellationToken cancellationToken)
    {
        try { return await ResourceOwnedAsync(method, parameters, requestOptions, invocation, cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested && entry.Config.Transport == McpTransportKind.Http &&
            (SessionExpired(error) || Find<McpHttpStatusException>(error) is { } status && Transient(status)))
        {
            if (SessionExpired(error)) { try { await DisconnectCoreAsync().ConfigureAwait(false); } catch (Exception) { /* The retry opens a new connection. */ } }
            else await Task.Delay(ConnectRetryDelays[0], cancellationToken).ConfigureAwait(false);
        }
        return await ResourceOwnedAsync(method, parameters, requestOptions, invocation, cancellationToken).ConfigureAwait(false);
    }
    private async Task<JsonData> ResourceOwnedAsync(string method, JsonData? parameters, McpRequestOptions supplied,
        IExtensionToolInvocationContext invocation, CancellationToken cancellationToken)
    {
        using var owned = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, invocation.OperationCancellationToken,
            invocation.SessionCancellationToken, invocation.ExtensionLifetimeCancellationToken);
        Task<JsonData>? runtimeOriginal = null; CancellationToken dispatchedToken = default;
        try
        {
            runtimeOriginal = RunAsync(async requestToken =>
            {
                dispatchedToken = requestToken;
                var current = await GetConnectionAsync(requestToken).ConfigureAwait(false);
                if (!current.HasResources) throw new InvalidOperationException("MCP server has no resource capability.");
                var progress = new ResourceInvocationProgress(entry.Name, method, invocation, requestToken, publishing, options.Limits.MaximumTools);
                var request = supplied with { TimeoutMilliseconds = Math.Min(supplied.TimeoutMilliseconds, entry.Config.TimeoutSeconds * 1000),
                    MaximumResponseBytes = Math.Min(supplied.MaximumResponseBytes, options.Limits.MaximumResponseBytes), OnProgress = progress.ReportAsync };
                Task<JsonData>? original = null; JsonData? result = null; Exception? failure = null; var channelInvoked = false;
                try
                {
                    lock (gate)
                    {
                        requestToken.ThrowIfCancellationRequested();
                        if (closed || !ReferenceEquals(connection, current) || !current.Ready) throw new InvalidOperationException("MCP resource lease has retired.");
                        var prior = publishing.Value; publishing.Value = true;
                        try { channelInvoked = true; original = RequestWithStatelessSupportAsync(current, method, parameters, request, requestToken); }
                        finally { publishing.Value = prior; }
                    }
                    result = await JoinResourceOriginal(original ?? throw new InvalidOperationException("Missing resource request original."), "channel request", requestToken).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    failure = original is null && channelInvoked && error is OperationCanceledException ?
                        new McpResourceCallbackException("synchronous channel request", null, error) : error;
                }
                var progressFailure = await progress.JoinAsync().ConfigureAwait(false);
                var originalFaults = original?.Exception?.Flatten().InnerExceptions;
                if (failure is McpRuntimeDisconnectedException || originalFaults?.Any(error => error is McpRuntimeDisconnectedException) == true)
                {
                    try { await RetireDisconnectedAsync(current).ConfigureAwait(false); }
                    catch (Exception cleanup)
                    {
                        // Retain the physical retirement aggregate even if its async owner selected only one exception.
                        var physical = current.Close.IsValueCreated ? current.Close.Value : null;
                        var retained = physical is { IsFaulted: true } ? new McpResourceCallbackException("channel retirement", physical, physical.Exception!) : cleanup;
                        failure = failure is null ? retained : new AggregateException(failure, retained);
                    }
                }
                if (failure is not null && progressFailure is not null && !ReferenceEquals(failure, progressFailure)) throw new AggregateException(failure, progressFailure);
                if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
                if (progressFailure is not null) ExceptionDispatchInfo.Capture(progressFailure).Throw();
                requestToken.ThrowIfCancellationRequested();
                if (result is null) throw new McpRuntimeProtocolException("Missing MCP resource result.");
                CheckResponse(result);
                if (Encoding.UTF8.GetByteCount(result.ToString()) > request.MaximumResponseBytes || result.Value.ValueKind != JsonValueKind.Object ||
                    !result.Value.TryGetProperty(method == "resources/read" ? "contents" : method == "resources/list" ? "resources" : "resourceTemplates", out var items) || items.ValueKind != JsonValueKind.Array)
                    throw new McpRuntimeProtocolException("Invalid or oversized MCP resource method result.");
                return result;
            }, owned.Token);
            return await runtimeOriginal.ConfigureAwait(false);
        }
        catch (OperationCanceledException cancellation)
        {
            var proved = runtimeOriginal is { IsCanceled: true } &&
                (owned.IsCancellationRequested && cancellation.CancellationToken == owned.Token ||
                 dispatchedToken.IsCancellationRequested && cancellation.CancellationToken == dispatchedToken);
            if (!proved) throw new McpResourceCallbackException("unowned runtime cancellation", runtimeOriginal, (Exception?)runtimeOriginal?.Exception ?? cancellation);
            // Project only already-proven linked-token cancellation back to the supplied leaf token domain.
            if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
            throw;
        }
    }
    private static async Task<T> JoinResourceOriginal<T>(Task<T> original, string operation, CancellationToken token)
    {
        try { return await original.ConfigureAwait(false); }
        catch (Exception failure)
        {
            if (original.IsCanceled && token.IsCancellationRequested && failure is OperationCanceledException cancellation && cancellation.CancellationToken == token) throw;
            throw new McpResourceCallbackException(operation, original, (Exception?)original.Exception ?? failure);
        }
    }
    public Task<McpRuntimeSnapshot> ConnectAsync(CancellationToken cancellationToken = default) => RunAsync(async token =>
    { await GetConnectionAsync(token).ConfigureAwait(false); return Snapshot; }, cancellationToken);

    /// <summary>runtime.ts reconnect: drop the current connection (joining its close) and connect again, republishing the
    /// tools, for example after a sign-in or from the `/mcp` manager.</summary>
    public Task<McpRuntimeSnapshot> ReconnectAsync(CancellationToken cancellationToken = default) => RunAsync(async token =>
    {
        await DisconnectCoreAsync().ConfigureAwait(false);
        await GetConnectionAsync(token).ConfigureAwait(false); return Snapshot;
    }, cancellationToken);

    /// <summary>index.ts setEnabled and setExposure: the server's configuration changed in `/mcp` (same connection, see
    /// <see cref="McpConfigurationReader.SameConnection"/>). A disabled server disconnects and withdraws its tools (hideTools); an
    /// enabled one registers its tools again with the new exposures (registerTools) without reconnecting, or, when it is not
    /// connected, connects with <paramref name="connect"/> (startConnection) and otherwise keeps the configuration for its next
    /// connection.</summary>
    public Task<McpRuntimeSnapshot> ReconfigureAsync(McpServerEntry next, bool connect = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (!McpConfigurationReader.SameConnection(next, entry)) throw new ArgumentException("A reconfiguration keeps the server and its connection.", nameof(next));
        return RunAsync(async token =>
        {
            lock (gate) entry = next;
            if (!next.Config.Enabled)
            {
                await DisconnectCoreAsync().ConfigureAwait(false);
                await refreshGate.WaitAsync(token).ConfigureAwait(false);
                try { await WithdrawAsync(token).ConfigureAwait(false); }
                finally { refreshGate.Release(); }
                return Snapshot;
            }
            Connection? current; lock (gate) current = connection is { Ready: true } ready ? ready : null;
            if (current is null) { if (connect) await GetConnectionAsync(token).ConfigureAwait(false); return Snapshot; }
            await refreshGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ImmutableArray<JsonData> originals; lock (gate) originals = snapshot.OriginalTools;
                await PublishAsync(current, originals, token).ConfigureAwait(false);
            }
            finally { refreshGate.Release(); }
            return Snapshot;
        }, cancellationToken);
    }

    /// <summary>hideTools: publish an empty catalog, so the server's tools leave the session; its connection is gone.</summary>
    private async Task WithdrawAsync(CancellationToken token)
    {
        await publicationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            McpRuntimeSnapshot previous; ImmutableArray<McpPlannedTool> old;
            lock (gate)
            {
                if (closed) throw new OperationCanceledException(lifetime.Token);
                if (publicationFailure is not null) throw new InvalidOperationException("MCP publication outcome requires owning-host resolution.", publicationFailure);
                previous = snapshot; old = planned;
            }
            if (old.IsEmpty && previous.Catalog.Tools.IsEmpty) return;
            var next = new McpRuntimeSnapshot(options.Generation, checked(previous.Revision + 1),
                new(entry, [], previous.Catalog.Instructions, Connected: false, HasResources: previous.Catalog.HasResources), previous.InitializeResult, []);
            var withdrawn = old.Select(tool => tool with { Exposure = ToolExposure.Hidden, McpExposure = McpExposure.Hidden }).ToImmutableArray();
            publishing.Value = true;
            try
            {
                var receipt = await publish(new(next, [], withdrawn), token).ConfigureAwait(false);
                if (!receipt.Published || receipt.Generation != next.Generation || receipt.Revision != next.Revision)
                    throw new InvalidOperationException("Matching actual MCP catalog publication receipt required.");
            }
            catch (Exception error) { lock (gate) publicationFailure ??= error; throw; }
            finally { publishing.Value = false; }
            lock (gate) { snapshot = next; planned = []; }
        }
        finally { publicationGate.Release(); }
    }

    /// <summary>runtime.ts signOut: drop the current connection without reconnecting; the next call connects again.</summary>
    public Task DisconnectAsync(CancellationToken cancellationToken = default) => RunAsync(async _ =>
    { await DisconnectCoreAsync().ConfigureAwait(false); return true; }, cancellationToken);

    private async Task DisconnectCoreAsync()
    {
        Lazy<Task<Connection>>? pending; lock (gate) pending = opening;
        if (pending is not null) try { await pending.Value.ConfigureAwait(false); } catch (Exception) { /* The failed attempt left no connection. */ }
        Connection? current; lock (gate) current = connection;
        if (current is not null) await RetireDisconnectedAsync(current).ConfigureAwait(false);
    }

    public Task<McpRuntimeSnapshot> RefreshToolsAsync(CancellationToken cancellationToken = default) => RunAsync(async token =>
    {
        await refreshGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = await GetConnectionAsync(token).ConfigureAwait(false);
            ImmutableArray<JsonData> tools;
            try { tools = current.HasTools ? await ListToolsAsync(current, token).ConfigureAwait(false) : ImmutableArray<JsonData>.Empty; }
            catch (McpRuntimeDisconnectedException failure)
            {
                try { await RetireDisconnectedAsync(current).ConfigureAwait(false); }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }
            await PublishAsync(current, tools, token).ConfigureAwait(false);
            return Snapshot;
        }
        finally { refreshGate.Release(); }
    }, cancellationToken);

    /// <summary>The channel/host notification pump must await this original; no detached refresh tasks are created.</summary>
    public Task<bool> HandleNotificationAsync(string method, CancellationToken cancellationToken = default)
    {
        if (method != "notifications/tools/list_changed") return Task.FromResult(false);
        return RefreshNotificationAsync(cancellationToken);
    }
    private async Task<bool> RefreshNotificationAsync(CancellationToken token)
    { await RefreshToolsAsync(token).ConfigureAwait(false); return true; }

    /// <summary>Host invokes this only inside its prepared/final-authorized tool callback. Raw MCP result remains owned JSON.</summary>
    public Task<JsonData> CallToolAsync(string toolName, JsonData arguments, IExtensionToolInvocationContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(toolName); ArgumentNullException.ThrowIfNull(arguments); ArgumentNullException.ThrowIfNull(context);
        if (publishing.Value) throw new InvalidOperationException("MCP callback cannot reenter an owning runtime operation.");
        if (arguments.Value.ValueKind != JsonValueKind.Object) throw new ArgumentException("MCP arguments object required.", nameof(arguments));
        return CallOwnedAsync(toolName, arguments, context, cancellationToken);
    }
    /// <summary>Check that the server answers: <c>ping</c>, or <c>server/discover</c> on the stateless revision.</summary>
    public Task PingAsync(CancellationToken cancellationToken = default) => RunAsync(async token =>
    {
        var current = await GetConnectionAsync(token).ConfigureAwait(false);
        var method = current.Stateless ? "server/discover" : "ping";
        await RequestWithStatelessSupportAsync(current, method, null, RequestOptions(), token).ConfigureAwait(false);
        return true;
    }, cancellationToken);

    private async Task<JsonData> CallOwnedAsync(string toolName, JsonData arguments, IExtensionToolInvocationContext context, CancellationToken token)
    {
        var identity = new McpInvocationIdentity(context.OwnerId, context.OwnerGeneration, context.SessionGeneration, context.ToolCallId, context.ParentToolCallId);
        using var owned = CancellationTokenSource.CreateLinkedTokenSource(token, context.OperationCancellationToken,
            context.SessionCancellationToken, context.ExtensionLifetimeCancellationToken);
        return await RunAsync(async requestToken =>
        {
            var retriedExpired = false;
            var retriedHeaders = false;
            for (; ;)
            {
            var current = await GetConnectionAsync(requestToken).ConfigureAwait(false);
            var progress = new InvocationProgress(entry.Name, toolName, context, requestToken, publishing);
            IReadOnlyDictionary<string, string>? headers = null;
            if (current.Stateless && current.Channel.SendsHeaders &&
                current.ToolHeaders.TryGetValue(toolName, out var bindings) && !bindings.IsEmpty)
                headers = McpHttpHeaders.ToolParamHeaders(bindings, arguments.Value);
            JsonData? result = null; Exception? failure = null;
            try
            {
                result = await RequestWithStatelessSupportAsync(current, "tools/call", Json(new { name = toolName, arguments = arguments.Value }),
                    RequestOptions(progress.ReportAsync) with { InvocationIdentity = identity, Headers = headers }, requestToken).ConfigureAwait(false);
            }
            catch (Exception error) { failure = error; }
            var progressFailure = await progress.JoinAsync().ConfigureAwait(false);
            if (!retriedHeaders && failure is not null && progressFailure is null && current.Stateless &&
                Find<McpRemoteErrorException>(failure) is { Code: HeaderMismatchErrorCode })
            {
                retriedHeaders = true;
                if (current.HasTools) await ListToolsAsync(current, requestToken).ConfigureAwait(false);
                continue;
            }
            // runtime.ts withClient: the server no longer knows the session (restart, deploy), so it did not run the call. Retry once on
            // a new session; other failures are not retried, since the server may already have run the call.
            if (!retriedExpired && failure is not null && progressFailure is null && SessionExpired(failure))
            {
                retriedExpired = true;
                try { await RetireDisconnectedAsync(current).ConfigureAwait(false); } catch (Exception) { /* The retry opens a new connection. */ }
                continue;
            }
            if (failure is McpRuntimeDisconnectedException)
                try { await RetireDisconnectedAsync(current).ConfigureAwait(false); } catch (Exception cleanup) { failure = new AggregateException(failure, cleanup); }
            if (failure is not null && progressFailure is not null && !ReferenceEquals(failure, progressFailure)) throw new AggregateException(failure, progressFailure);
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
            if (progressFailure is not null) ExceptionDispatchInfo.Capture(progressFailure).Throw();
            requestToken.ThrowIfCancellationRequested();
            if (result is null) throw new McpRuntimeProtocolException("Missing MCP tools/call result");
            CheckResponse(result); return ValidateToolResult(result);
            }
        }, owned.Token).ConfigureAwait(false);
    }

    /// <summary>The HTTP server answered 404 for the session (McpSessionExpiredError).</summary>
    private static bool SessionExpired(Exception error) => Find<McpHttpStatusException>(error) is { SessionExpired: true };
    /// <summary>runtime.ts isTransientError: network failures and 408, 429 and 5xx other than 501.</summary>
    private static bool Transient(Exception error) =>
        Find<McpHttpStatusException>(error) is { } status ? status.StatusCode is 408 or 429 || status.StatusCode >= 500 && status.StatusCode != 501
            : Find<HttpRequestException>(error) is not null;
    private static T? Find<T>(Exception? error) where T : Exception
    {
        for (; error is not null; error = error.InnerException)
        {
            if (error is T match) return match;
            if (error is AggregateException aggregate) foreach (var inner in aggregate.InnerExceptions) if (Find<T>(inner) is { } nested) return nested;
        }
        return null;
    }
    /// <summary>runtime.ts CONNECT_RETRY_DELAYS_MS: delays between attempts to connect to an HTTP server that failed transiently.</summary>
    private static readonly TimeSpan[] ConnectRetryDelays = [TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1)];

    private async Task<Connection> GetConnectionAsync(CancellationToken token)
    {
        await JoinRetirementsAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested(); Lazy<Task<Connection>> owner;
        lock (gate)
        {
            if (closed) throw new ObjectDisposedException(nameof(McpServerRuntime));
            if (!entry.Config.Enabled) throw new InvalidOperationException($"MCP server \"{entry.Name}\" is disabled.");
            if (publicationFailure is not null) throw new InvalidOperationException("MCP publication outcome requires owning-host resolution.", publicationFailure);
            if (connection is { Ready: true } connected) return connected;
            owner = opening ??= new(ConnectCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);
        }
        // A canceled waiter does not abandon the shared physical startup original. Close owns its lifetime token.
        var result = await owner.Value.ConfigureAwait(false); token.ThrowIfCancellationRequested(); return result;
    }

    private async Task<Connection> ConnectOnceAsync(string protocolMode, double? connectTimeoutMs = null)
    {
        Connection? acquired = null;
        try
        {
            lifetime.Token.ThrowIfCancellationRequested();
            var channel = await acquire(entry, lifetime.Token).ConfigureAwait(false);
            acquired = new(channel ?? throw new InvalidOperationException("An admitted channel lease is required."));
            lock (gate) { if (!closed) connection = acquired; }
            lifetime.Token.ThrowIfCancellationRequested();
            if (options.Roots is { } roots) await channel.ConfigureRootsAsync(roots, lifetime.Token).ConfigureAwait(false);
            lifetime.Token.ThrowIfCancellationRequested();
            await channel.StartAsync(lifetime.Token).ConfigureAwait(false);
            lifetime.Token.ThrowIfCancellationRequested();
            var effectiveConnectTimeout = EffectiveConnectTimeoutMilliseconds(connectTimeoutMs);
            var (initialize, capabilities) = protocolMode == StatelessProtocolVersion
                ? await DiscoverAsync(acquired, effectiveConnectTimeout).ConfigureAwait(false)
                : await InitializeOrDiscoverAsync(acquired, effectiveConnectTimeout).ConfigureAwait(false);
            acquired.HasTools = capabilities.TryGetProperty("tools", out var toolsCapability) && Truthy(toolsCapability);
            acquired.ToolsListChanged = toolsCapability.ValueKind == JsonValueKind.Object &&
                toolsCapability.TryGetProperty("listChanged", out var listChanged) && listChanged.ValueKind == JsonValueKind.True;
            acquired.HasResources = capabilities.TryGetProperty("resources", out _);
            var tools = acquired.HasTools ? await ListToolsAsync(acquired, lifetime.Token).ConfigureAwait(false) : ImmutableArray<JsonData>.Empty;
            acquired.Initialize = initialize;
            await PublishAsync(acquired, tools, lifetime.Token, reconnect: true).ConfigureAwait(false);
            lock (gate) acquired.Ready = !closed;
            lifetime.Token.ThrowIfCancellationRequested();
            if (acquired.Stateless && acquired.ToolsListChanged)
                acquired.WatchTask = WatchToolChangesAsync(acquired);
            return acquired;
        }
        catch (Exception failure)
        {
            if (acquired is not null)
            {
                lock (gate) { if (ReferenceEquals(connection, acquired)) connection = null; }
                try { await acquired.Close.Value.ConfigureAwait(false); }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            }
            throw;
        }
    }

    private double EffectiveConnectTimeoutMilliseconds(double? overrideMilliseconds)
    {
        var baseTimeout = options.ConnectTimeoutMilliseconds ?? entry.Config.TimeoutSeconds * 1000;
        return overrideMilliseconds is { } supplied ? Math.Min(supplied, baseTimeout) : baseTimeout;
    }

    private async Task<(JsonData Initialize, JsonElement Capabilities)> InitializeOrDiscoverAsync(Connection acquired, double connectTimeoutMs)
    {
        try
        {
            return await InitializeAsync(acquired, connectTimeoutMs).ConfigureAwait(false);
        }
        catch (Exception error) when (!lifetime.IsCancellationRequested)
        {
            var rejection = ClassifyInitializeRejection(error);
            if (rejection is null) throw;
            var discoverTimeout = rejection == "stateless"
                ? connectTimeoutMs
                : Math.Min(connectTimeoutMs, DiscoverAfterInitializeTimeoutMilliseconds);
            try
            {
                return await DiscoverAsync(acquired, discoverTimeout).ConfigureAwait(false);
            }
            catch (Exception discoverError)
            {
                var answered = Find<McpRemoteErrorException>(discoverError) is not null;
                if (rejection == "stateless" && !answered && !IsConnectionLost(discoverError)) throw;
                var message = rejection == "stateless" && answered
                    ? Find<McpRemoteErrorException>(discoverError)!.Message
                    : (error is AggregateException { InnerExceptions.Count: 1 } single ? single.InnerExceptions[0].Message : error.Message);
                throw new McpInitializeRejectedException(message, error, discoverError);
            }
        }
    }

    private async Task<(JsonData Initialize, JsonElement Capabilities)> InitializeAsync(Connection acquired, double timeoutMs)
    {
        var initialize = await acquired.Channel.RequestAsync("initialize", Json(new
        {
            protocolVersion = "2025-11-25",
            capabilities = options.Roots is null ? JsonData.EmptyObject.Value : Json(new { roots = new { } }).Value,
            clientInfo = new { name = "pi", version = options.ClientVersion }
        }), RequestOptions() with { TimeoutMilliseconds = timeoutMs }, lifetime.Token).ConfigureAwait(false);
        lifetime.Token.ThrowIfCancellationRequested(); CheckResponse(initialize);
        var value = initialize.Value;
        if (value.ValueKind != JsonValueKind.Object || !String(value, "protocolVersion", out var version) ||
            !value.TryGetProperty("capabilities", out var capabilities) || capabilities.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("serverInfo", out var info) || info.ValueKind != JsonValueKind.Object ||
            !String(info, "name", out _) || !String(info, "version", out _) ||
            value.TryGetProperty("instructions", out var instructions) && instructions.ValueKind != JsonValueKind.String)
            throw new McpRuntimeProtocolException("Invalid MCP initialize result");
        if (version == StatelessProtocolVersion)
            throw new StatelessInitializeException("MCP server answered initialize with the stateless protocol revision");
        if (version is not ("2025-11-25" or "2025-06-18" or "2025-03-26" or "2024-11-05"))
            throw new McpRuntimeProtocolException("MCP server selected unsupported protocol version " + version);
        await acquired.Channel.SetProtocolVersionAsync(version!, lifetime.Token).ConfigureAwait(false);
        lifetime.Token.ThrowIfCancellationRequested();
        await acquired.Channel.NotifyAsync("notifications/initialized", null, lifetime.Token).ConfigureAwait(false);
        lifetime.Token.ThrowIfCancellationRequested();
        acquired.Instructions = value.TryGetProperty("instructions", out instructions) ? instructions.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(acquired.Instructions)) acquired.Instructions = null;
        return (initialize, capabilities.Clone());
    }

    private async Task<(JsonData Initialize, JsonElement Capabilities)> DiscoverAsync(Connection acquired, double timeoutMs)
    {
        acquired.Stateless = true;
        await acquired.Channel.SetProtocolVersionAsync(StatelessProtocolVersion, lifetime.Token).ConfigureAwait(false);
        lifetime.Token.ThrowIfCancellationRequested();
        var discover = await acquired.Channel.RequestAsync("server/discover", WithStatelessMeta(null),
            RequestOptions() with { TimeoutMilliseconds = timeoutMs }, lifetime.Token).ConfigureAwait(false);
        lifetime.Token.ThrowIfCancellationRequested(); CheckResponse(discover);
        var value = discover.Value;
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("supportedVersions", out var versions) || versions.ValueKind != JsonValueKind.Array ||
            versions.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String) ||
            !value.TryGetProperty("capabilities", out var capabilities) || capabilities.ValueKind != JsonValueKind.Object ||
            value.TryGetProperty("instructions", out var instructions) && instructions.ValueKind != JsonValueKind.String)
            throw new McpRuntimeProtocolException("Invalid MCP server/discover result");
        var supported = versions.EnumerateArray().Select(item => item.GetString()!).ToArray();
        if (!supported.Contains(StatelessProtocolVersion, StringComparer.Ordinal))
            throw new McpRuntimeProtocolException($"MCP server supports none of this client's protocol versions: {string.Join(", ", supported)}");
        object serverInfo = new { name = "", version = "" };
        if (value.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object &&
            meta.TryGetProperty("io.modelcontextprotocol/serverInfo", out var rawServerInfo) && rawServerInfo.ValueKind == JsonValueKind.Object &&
            String(rawServerInfo, "name", out var serverName) && String(rawServerInfo, "version", out var serverVersion))
        {
            serverInfo = String(rawServerInfo, "title", out var serverTitle)
                ? (object)new { name = serverName!, version = serverVersion!, title = serverTitle! }
                : new { name = serverName!, version = serverVersion! };
        }
        acquired.Instructions = value.TryGetProperty("instructions", out instructions) ? instructions.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(acquired.Instructions)) acquired.Instructions = null;
        var synthesized = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["protocolVersion"] = StatelessProtocolVersion,
            ["capabilities"] = capabilities.Clone(),
            ["serverInfo"] = serverInfo
        };
        if (value.TryGetProperty("instructions", out instructions)) synthesized["instructions"] = instructions.GetString();
        return (Json(synthesized), capabilities.Clone());
    }

    private static string? ClassifyInitializeRejection(Exception error)
    {
        if (Find<StatelessInitializeException>(error) is not null) return "stateless";
        long? code = null;
        if (Find<McpRemoteErrorException>(error) is { } remote)
            code = checked((long)remote.Code);
        else if (Find<McpHttpStatusException>(error) is { StatusCode: 400 } http)
            code = TryReadJsonRpcErrorCode(http.ResponseText) ?? long.MinValue;
        else
            return null;
        return code is -32020 or -32021 or -32022 ? "stateless" : "unknown";
    }

    private static long? TryReadJsonRpcErrorCode(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("jsonrpc", out var ver) && ver.ValueKind == JsonValueKind.String && ver.GetString() == "2.0" &&
                doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object &&
                err.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number && code.TryGetInt64(out var parsed))
                return parsed;
        }
        catch { }
        return null;
    }

    private static bool IsConnectionLost(Exception error) =>
        Find<McpRuntimeDisconnectedException>(error) is not null || Find<IOException>(error) is not null;

    /// <summary>runtime.ts open: HTTP servers that fail with a transient error (network, 408, 429, 5xx) get two more attempts, 250 ms
    /// and 1 s apart; stdio servers rejecting initialize get one restart with 2026-07-28; closing the runtime stops the wait.</summary>
    private async Task<Connection> ConnectCoreAsync()
    {
        try
        {
            var configuredProtocol = entry.Config.Protocol ?? options.Protocol;
            var protocolMode = configuredProtocol ?? "auto";
            McpInitializeRejectedException? rejected = null;
            for (var attempt = 0; ;)
            {
                try
                {
                    return await ConnectOnceAsync(protocolMode, rejected is not null ? RestartConnectTimeoutMilliseconds : null).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    var restart = configuredProtocol is null && rejected is null &&
                        entry.Config.Transport != McpTransportKind.Http &&
                        error is McpInitializeRejectedException rej &&
                        Find<McpRequestTimeoutException>(rej.DiscoverError) is null;
                    if (restart && !lifetime.IsCancellationRequested)
                    {
                        rejected = (McpInitializeRejectedException)error;
                        protocolMode = StatelessProtocolVersion;
                        continue;
                    }
                    var reported = (Exception?)rejected ?? error;
                    if (entry.Config.Transport == McpTransportKind.Http && attempt < ConnectRetryDelays.Length &&
                        !lifetime.IsCancellationRequested && Transient(reported))
                    {
                        attempt++;
                        try { await Task.Delay(ConnectRetryDelays[attempt - 1], lifetime.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) { ExceptionDispatchInfo.Capture(reported).Throw(); }
                        continue;
                    }
                    ExceptionDispatchInfo.Capture(reported).Throw();
                    throw;
                }
            }
        }
        finally { lock (gate) opening = null; }
    }

    private async Task<ImmutableArray<JsonData>> ListToolsAsync(Connection current, CancellationToken token)
    {
        var result = ImmutableArray.CreateBuilder<JsonData>(); var cursors = new HashSet<string>(StringComparer.Ordinal); string? cursor = null; long retainedBytes = 0;
        var headerMap = new Dictionary<string, ImmutableArray<McpToolHeaderBinding>>(StringComparer.Ordinal);
        for (var page = 0; page < options.Limits.MaximumPages; page++)
        {
            var response = await RequestWithStatelessSupportAsync(current, "tools/list", cursor is null ? null : Json(new { cursor }),
                RequestOptions(), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested(); CheckResponse(response); var value = response.Value;
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
                throw new McpRuntimeProtocolException("Invalid MCP tools/list result");
            foreach (var tool in tools.EnumerateArray())
            {
                if (tool.ValueKind != JsonValueKind.Object || !String(tool, "name", out var toolName) ||
                    !tool.TryGetProperty("inputSchema", out var schema) || schema.ValueKind != JsonValueKind.Object)
                    throw new McpRuntimeProtocolException("Invalid entry in MCP tools/list result");
                retainedBytes += Encoding.UTF8.GetByteCount(tool.GetRawText());
                if (result.Count >= options.Limits.MaximumTools || retainedBytes > options.Limits.MaximumCatalogBytes ||
                    Encoding.UTF8.GetByteCount(schema.GetRawText()) > options.Limits.MaximumSchemaBytes)
                    throw new McpRuntimeProtocolException("MCP tools/list configured tool/schema/catalog limit exceeded");
                if (current.Stateless && current.Channel.SendsHeaders)
                {
                    if (!McpHttpHeaders.TryReadToolHeaderBindings(schema, out var bindings, out var reason))
                    {
                        options.OnError?.Invoke(new InvalidOperationException($"Excluded MCP tool \"{toolName}\": {reason}"));
                        continue;
                    }
                    if (!bindings.IsEmpty) headerMap[toolName!] = bindings;
                }
                result.Add(JsonData.FromElement(tool));
            }
            if (!value.TryGetProperty("nextCursor", out var next))
            {
                current.ToolHeaders = headerMap;
                return result.ToImmutable();
            }
            if (next.ValueKind != JsonValueKind.String) throw new McpRuntimeProtocolException("Invalid MCP tools/list cursor");
            cursor = next.GetString()!;
            if (!cursors.Add(cursor)) throw new McpRuntimeProtocolException("MCP tools/list returned duplicate cursor: " + cursor);
        }
        throw new McpRuntimeProtocolException("MCP tools/list exceeded " + options.Limits.MaximumPages.ToString(CultureInfo.InvariantCulture) + " pages");
    }

    private JsonData WithStatelessMeta(JsonData? parameters)
    {
        var fields = parameters is { Value.ValueKind: JsonValueKind.Object } obj
            ? obj.Value.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value, StringComparer.Ordinal)
            : new Dictionary<string, object?>(StringComparer.Ordinal);
        var meta = fields.TryGetValue("_meta", out var existingMeta) && existingMeta is JsonElement metaEl && metaEl.ValueKind == JsonValueKind.Object
            ? metaEl.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value, StringComparer.Ordinal)
            : new Dictionary<string, object?>(StringComparer.Ordinal);
        meta["io.modelcontextprotocol/protocolVersion"] = StatelessProtocolVersion;
        meta["io.modelcontextprotocol/clientInfo"] = new { name = "pi", version = options.ClientVersion };
        meta["io.modelcontextprotocol/clientCapabilities"] = options.Roots is null ? (object)new { } : new { roots = new { } };
        if (!string.IsNullOrEmpty(options.LogLevel)) meta["io.modelcontextprotocol/logLevel"] = options.LogLevel;
        fields["_meta"] = meta;
        return Json(fields);
    }

    private Task<JsonData> RequestWithStatelessSupportAsync(Connection current, string method, JsonData? parameters, McpRequestOptions requestOptions, CancellationToken token) =>
        !current.Stateless
            ? current.Channel.RequestAsync(method, parameters, requestOptions, token).AsTask()
            : RequestStatelessAsync(current, method, parameters, requestOptions, token);

    private async Task<JsonData> RequestStatelessAsync(Connection current, string method, JsonData? parameters, McpRequestOptions requestOptions, CancellationToken token)
    {
        Dictionary<string, object?>? input = null;
        for (var round = 0; ; round++)
        {
            Dictionary<string, object?> merged = parameters is { Value.ValueKind: JsonValueKind.Object } p
                ? p.Value.EnumerateObject().ToDictionary(item => item.Name, item => (object?)item.Value, StringComparer.Ordinal)
                : new Dictionary<string, object?>(StringComparer.Ordinal);
            if (input is not null)
                foreach (var pair in input) merged[pair.Key] = pair.Value;
            var payload = WithStatelessMeta(Json(merged));
            var rawResult = await current.Channel.RequestAsync(method, payload, requestOptions, token).ConfigureAwait(false);
            var obj = rawResult.Value;
            if (obj.ValueKind != JsonValueKind.Object)
                throw new McpRuntimeProtocolException($"Invalid MCP {method} result");
            if (!obj.TryGetProperty("resultType", out var resultTypeEl) ||
                resultTypeEl.ValueKind == JsonValueKind.String && resultTypeEl.GetString() == "complete")
                return rawResult;
            if (resultTypeEl.ValueKind != JsonValueKind.String)
                throw new McpRuntimeProtocolException($"Unsupported MCP {method} result type: {resultTypeEl}");
            var resultType = resultTypeEl.GetString()!;
            if (round + 1 >= MaxInputRounds)
                throw new McpRuntimeProtocolException($"MCP {method} still asks for input after {MaxInputRounds} rounds");
            if (resultType != "input_required")
            {
                if (requestOptions.OnExtensionResult is null)
                    throw new McpRuntimeProtocolException($"Unsupported MCP {method} result type: {resultType}");
                var state = await requestOptions.OnExtensionResult(rawResult, token).ConfigureAwait(false);
                input = new Dictionary<string, object?>(StringComparer.Ordinal) { ["requestState"] = state };
                continue;
            }
            var hasInputRequests = obj.TryGetProperty("inputRequests", out var inputRequestsEl);
            var hasRequestState = obj.TryGetProperty("requestState", out var requestStateEl);
            if (hasInputRequests && !IsValidInputRequests(inputRequestsEl))
                throw new McpRuntimeProtocolException($"Invalid input requests in MCP {method} result");
            if (hasRequestState && requestStateEl.ValueKind != JsonValueKind.String)
                throw new McpRuntimeProtocolException($"Invalid request state in MCP {method} result");
            if (!hasInputRequests && !hasRequestState)
                throw new McpRuntimeProtocolException($"MCP {method} result requires input but names neither input requests nor request state");
            if (!InputMethods.Contains(method))
                throw new McpRuntimeProtocolException($"MCP {method} result asks for input, which it may not");
            var responses = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (hasInputRequests)
            {
                foreach (var reqProp in inputRequestsEl.EnumerateObject())
                {
                    var reqMethod = reqProp.Value.GetProperty("method").GetString()!;
                    if (reqMethod == "roots/list" && options.Roots is { } roots)
                        responses[reqProp.Name] = new { roots = roots.Value };
                    else if (reqMethod == "ping")
                        responses[reqProp.Name] = new { };
                    else
                        throw new McpRuntimeProtocolException($"MCP server asked for input this client does not provide: {reqMethod}");
                }
            }
            input = new Dictionary<string, object?>(StringComparer.Ordinal) { ["inputResponses"] = responses };
            if (hasRequestState) input["requestState"] = requestStateEl.GetString()!;
        }
    }

    private static bool IsValidInputRequests(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        foreach (var entry in element.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object ||
                !entry.Value.TryGetProperty("method", out var methodEl) || methodEl.ValueKind != JsonValueKind.String ||
                entry.Value.TryGetProperty("params", out var paramsEl) && paramsEl.ValueKind != JsonValueKind.Object)
                return false;
        }
        return true;
    }

    private async Task WatchToolChangesAsync(Connection target)
    {
        watchingToolChanges.Value = true;
        var lastDelayMs = (long)ListenRetryDelays[^1].TotalMilliseconds;
        var ends = 0;
        var refreshTask = Task.CompletedTask;
        bool IsCurrent()
        {
            lock (gate) return !closed && !lifetime.IsCancellationRequested && ReferenceEquals(connection, target);
        }
        try
        {
            for (var opened = 0; IsCurrent(); opened++)
            {
                var openedAt = Environment.TickCount64;
                try
                {
                    var listenParams = WithStatelessMeta(Json(new { notifications = new { toolsListChanged = true } }));
                    var subscription = await target.Channel.ListenAsync(listenParams,
                        RequestOptions() with { TimeoutMilliseconds = double.PositiveInfinity }, lifetime.Token).ConfigureAwait(false);
                    if (!subscription.Notifications.ToolsListChanged)
                    {
                        subscription.Close();
                        return;
                    }
                    if (opened > 0)
                    {
                        await refreshTask.ConfigureAwait(false);
                        refreshTask = RefreshToolsFromWatchAsync(target);
                    }
                    await subscription.Closed.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
                catch (Exception) { /* Reopen below when still current. */ }
                ends = Environment.TickCount64 - openedAt > lastDelayMs ? 1 : ends + 1;
                if (ends - 1 >= ListenRetryDelays.Length || !IsCurrent()) return;
                try { await Task.Delay(ListenRetryDelays[ends - 1], lifetime.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
        finally
        {
            try { await refreshTask.ConfigureAwait(false); }
            catch (Exception) { /* Close or subsequent refresh handles failures. */ }
        }
    }

    private async Task RefreshToolsFromWatchAsync(Connection target)
    {
        try
        {
            lock (gate) if (closed || !ReferenceEquals(connection, target)) return;
            await RefreshToolsAsync(lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception) { /* Subscription loop stops if connection retired. */ }
    }

    private async Task PublishAsync(Connection current, ImmutableArray<JsonData> originals, CancellationToken token, bool reconnect = false)
    {
        await publicationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested(); McpRuntimeSnapshot previous; ImmutableArray<McpPlannedTool> old; ImmutableDictionary<string, string> owners;
            lock (gate)
            {
                if (closed || !ReferenceEquals(connection, current)) throw new OperationCanceledException(lifetime.Token);
                if (publicationFailure is not null) throw new InvalidOperationException("MCP publication outcome requires owning-host resolution.", publicationFailure);
                previous = snapshot; old = planned; owners = nameOwners;
            }
            var tools = originals.Select(raw =>
            {
                var value = raw.Value;
                var annotationTitle = value.TryGetProperty("annotations", out var annotations) && annotations.ValueKind == JsonValueKind.Object && String(annotations, "title", out var title) ? title : null;
                return new McpOfferedTool(value.GetProperty("name").GetString()!, JsonData.FromElement(value.GetProperty("inputSchema")),
                    String(value, "description", out var description) ? description : null, String(value, "title", out var toolTitle) ? toolTitle : null, annotationTitle)
                {
                    Annotations = McpOfferedTool.ToolAnnotations(value),
                    OutputSchema = value.TryGetProperty("outputSchema", out var output) ? JsonData.FromElement(output.Clone()) : null
                };
            }).ToImmutableArray();
            var catalog = new McpServerToolSnapshot(entry, tools, current.Instructions, HasResources: current.HasResources);
            // A reconnect that finds the published tools unchanged (a new session after an expired one, `/mcp` reconnect) needs no new
            // catalog: the registered tools reach the new connection. This also lets a call reconnect while its run holds the catalog.
            if (reconnect && previous.Revision > 0 && ReferenceEquals(previous.Catalog.Entry, entry) &&
                previous.Catalog.Instructions == current.Instructions && previous.Catalog.HasResources == current.HasResources &&
                previous.OriginalTools.Select(tool => tool.ToString()).SequenceEqual(originals.Select(tool => tool.ToString()), StringComparer.Ordinal))
            {
                lock (gate) snapshot = previous with { Catalog = previous.Catalog with { Connected = true }, InitializeResult = current.Initialize };
                return;
            }
            var next = new McpRuntimeSnapshot(options.Generation, checked(previous.Revision + 1), catalog, current.Initialize, originals);
            var plan = McpCatalogPlanner.Plan([catalog], previousNameOwners: owners);
            var names = plan.Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
            var withdrawn = old.Where(tool => !names.Contains(tool.Name)).Select(tool => tool with { Exposure = ToolExposure.Hidden, McpExposure = McpExposure.Hidden }).ToImmutableArray();
            publishing.Value = true;
            McpCatalogPublicationReceipt receipt;
            try
            {
                receipt = await publish(new(next, plan.Tools, withdrawn), token).ConfigureAwait(false);
                if (!receipt.Published || receipt.Generation != next.Generation || receipt.Revision != next.Revision)
                    throw new InvalidOperationException("Matching actual MCP catalog publication receipt required.");
            }
            catch (Exception error) { lock (gate) publicationFailure ??= error; throw; }
            finally { publishing.Value = false; }
            // The matching receipt is retained even when cancellation follows a completed host commit.
            lock (gate) { snapshot = next; planned = plan.Tools; nameOwners = plan.NameOwners; }
        }
        finally { publicationGate.Release(); }
    }

    private async Task RetireDisconnectedAsync(Connection previous)
    {
        Retirement retained;
        bool callback;
        lock (gate)
        {
            callback = previous.Channel is IMcpNotificationRetirementChannel { IsInNotificationCallback: true };
            if (!retiring.TryGetValue(previous, out retained!))
            {
                // Queue ownership before clearing the connection; never poison Close's Lazy with a
                // borrowed callback self-wait rejection or drop the retired lease after disconnect.
                var deferred = callback ? ((IMcpNotificationRetirementChannel)previous.Channel).RetireAfterNotification() : null;
                retained = new(previous, deferred); retiring.Add(previous, retained);
            }
            if (ReferenceEquals(connection, previous))
            { connection = null; snapshot = snapshot with { Catalog = snapshot.Catalog with { Connected = false } }; }
        }
        if (!callback)
        {
            await retained.JoinAsync().ConfigureAwait(false);
            if (!watchingToolChanges.Value && previous.WatchTask is { } watch) await watch.ConfigureAwait(false);
            lock (gate) retiring.Remove(previous);
        }
    }
    private async Task JoinRetirementsAsync()
    {
        Retirement[] originals; lock (gate) originals = retiring.Values.ToArray();
        var failures = new List<Exception>();
        foreach (var original in originals)
        {
            try { await original.JoinAsync().ConfigureAwait(false); lock (gate) retiring.Remove(original.Connection); }
            catch (Exception error) { if (!failures.Any(existing => ReferenceEquals(existing, error))) failures.Add(error); }
        }
        if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1) throw new AggregateException(failures);
    }

    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> run, CancellationToken token)
    {
        if (publishing.Value) throw new InvalidOperationException("MCP callback cannot reenter an owning runtime operation.");
        token.ThrowIfCancellationRequested(); var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (closed) throw new ObjectDisposedException(nameof(McpServerRuntime));
            if (publicationFailure is not null) throw new InvalidOperationException("MCP publication outcome requires owning-host resolution.", publicationFailure);
            operations.Add(settled.Task);
        }
        try { using var owned = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token); return await run(owned.Token).ConfigureAwait(false); }
        finally { lock (gate) operations.Remove(settled.Task); settled.TrySetResult(); }
    }

    public Task CloseAsync()
    {
        if (publishing.Value) throw new InvalidOperationException("MCP callback cannot await its own close.");
        lock (gate)
        {
            if (connection?.Channel is IMcpNotificationRetirementChannel { IsInNotificationCallback: true } ||
                retiring.Keys.Any(item => item.Channel is IMcpNotificationRetirementChannel { IsInNotificationCallback: true }))
                throw new InvalidOperationException("MCP notification callback cannot join its runtime close");
            closed = true;
        }
        return close.Value;
    }
    public ValueTask DisposeAsync() => new(CloseAsync());
    private async Task CloseCoreAsync()
    {
        var failures = new List<Exception>(); Connection? owned; Task[] admitted; Retirement[] retained;
        lock (gate) { owned = connection; admitted = operations.ToArray(); retained = retiring.Values.ToArray(); }
        var retirementOriginals = new List<Task>();
        Task? cancellation = null, physicalClose = null;
        // A request cancellation callback can join physical work until the channel initiates stop.
        // Capture both actual originals before joining either; CancelAsync alone is not physical stop.
        try { cancellation = lifetime.CancelAsync(); } catch (Exception error) { failures.Add(error); }
        if (owned is not null) try { physicalClose = owned.Close.Value; } catch (Exception error) { failures.Add(error); }
        foreach (var original in retained)
        {
            // External owner close starts physical stop immediately, even if notification retirement
            // is still waiting for its borrowed callback to return.
            try { retirementOriginals.Add(original.Connection.Close.Value); } catch (Exception error) { failures.Add(error); }
            try { retirementOriginals.Add(original.JoinAsync()); } catch (Exception error) { failures.Add(error); }
        }
        if (cancellation is not null) try { await cancellation.ConfigureAwait(false); } catch (Exception error) { failures.Add(RetainCloseFailure(cancellation, error)); }
        if (physicalClose is not null) try { await physicalClose.ConfigureAwait(false); } catch (Exception error) { failures.Add(RetainCloseFailure(physicalClose, error)); }
        // Startup that acquires a lease after the close fence closes it itself before its original settles.
        await Task.WhenAll(admitted).ConfigureAwait(false);
        // A disconnect may have retired a lease after the first close snapshot. Its exact receipt
        // stays reachable until this owner has joined all admitted runtime operations.
        lock (gate) retained = retiring.Values.ToArray();
        foreach (var original in retained)
        {
            try { retirementOriginals.Add(original.Connection.Close.Value); } catch (Exception error) { failures.Add(error); }
            try { retirementOriginals.Add(original.JoinAsync()); } catch (Exception error) { failures.Add(error); }
        }
        foreach (var original in retirementOriginals.Distinct())
            try { await original.ConfigureAwait(false); }
            catch (Exception error)
            {
                var retainedFailure = RetainCloseFailure(original, error);
                if (!failures.Any(existing => ReferenceEquals(existing, retainedFailure))) failures.Add(retainedFailure);
            }
        lock (gate) { connection = null; snapshot = snapshot with { Catalog = snapshot.Catalog with { Connected = false } }; }
        if (owned?.WatchTask is { } ownedWatch && !watchingToolChanges.Value) try { await ownedWatch.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
        foreach (var original in retained) if (original.Connection.WatchTask is { } retainedWatch && !watchingToolChanges.Value) try { await retainedWatch.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
        lifetime.Dispose(); publicationGate.Dispose(); refreshGate.Dispose();
        if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1) throw new AggregateException(failures);
    }

    private static Exception RetainCloseFailure(Task original, Exception selected)
    {
        if (original.Exception is { InnerExceptions.Count: > 1 } complete) return complete;
        if (selected is OperationCanceledException) return new McpResourceCallbackException("runtime close", original, (Exception?)original.Exception ?? selected);
        return selected;
    }

    /// <summary>client.ts validateCallToolResult: <c>content</c> may be missing (servers that only return <c>structuredContent</c> omit
    /// it), and <c>structuredContent</c> may be any JSON value, as MCP 2026-07-28 allows.</summary>
    private static JsonData ValidateToolResult(JsonData result)
    {
        var value = result.Value;
        if (value.ValueKind != JsonValueKind.Object || value.TryGetProperty("content", out var content) && content.ValueKind != JsonValueKind.Array)
            throw new McpRuntimeProtocolException("Invalid MCP tools/call result");
        if (value.TryGetProperty("content", out _)) return result;
        var fields = value.EnumerateObject().ToDictionary(property => property.Name, property => (object?)property.Value, StringComparer.Ordinal);
        fields.Add("content", Array.Empty<object>()); return Json(fields);
    }
    private static bool String(JsonElement value, string name, out string? text)
    { text = null; if (!value.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String) return false; text = property.GetString(); return true; }
    private static JsonData Json(object value) => JsonData.Parse(JsonSerializer.Serialize(value));
    private McpRequestOptions RequestOptions(McpProgressCallback? onProgress = null) =>
        new(entry.Config.TimeoutSeconds * 1000, onProgress) { MaximumResponseBytes = options.Limits.MaximumResponseBytes };
    private void CheckResponse(JsonData value)
    { if (Encoding.UTF8.GetByteCount(value.ToString()) > options.Limits.MaximumResponseBytes) throw new McpRuntimeProtocolException("MCP configured response byte limit exceeded"); }
    private static bool Truthy(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False => false,
        JsonValueKind.Number => value.GetDouble() != 0,
        JsonValueKind.String => value.GetString()!.Length != 0,
        _ => true
    };

    private sealed class ResourceInvocationProgress(string server, string method, IExtensionToolInvocationContext context,
        CancellationToken token, AsyncLocal<bool> callback, int maximumUpdates)
    {
        private readonly object gate = new(); private readonly List<Task> originals = []; private Task pending = Task.CompletedTask; private bool closed;
        private Exception? admissionFailure;
        internal ValueTask ReportAsync(McpProgress progress, CancellationToken callbackToken)
        {
            lock (gate)
            {
                if (closed) throw new InvalidOperationException("Resource progress admission closed.");
                if (originals.Count >= maximumUpdates)
                {
                    admissionFailure ??= new McpRuntimeProtocolException("Resource progress configured update limit exceeded.");
                    throw admissionFailure;
                }
                var previous = pending;
                pending = ReportCoreAsync(previous, progress, callbackToken); originals.Add(pending);
                return new(pending);
            }
        }
        private async Task ReportCoreAsync(Task previous, McpProgress progress, CancellationToken callbackToken)
        {
            await Task.Yield();
            await previous.ConfigureAwait(false);
            using var update = CancellationTokenSource.CreateLinkedTokenSource(token, callbackToken);
            CheckCancellation(update.Token);
            var total = progress.Total is { } supplied ? "/" + supplied.ToString(CultureInfo.InvariantCulture) : "";
            var text = progress.Message ?? "Progress " + progress.Progress.ToString(CultureInfo.InvariantCulture) + total;
            var prior = callback.Value; callback.Value = true;
            try
            {
                // Preserve the physical ReportUpdateAsync task via an explicit retained non-generic join.
                Task report;
                try { report = context.ReportUpdateAsync(Json(new { content = new[] { new { type = "text", text } }, details = new { server, tool = method } }), update.Token).AsTask(); }
                catch (Exception failure) { throw new McpResourceCallbackException("synchronous progress update", null, failure); }
                try { await report.ConfigureAwait(false); }
                catch (Exception failure)
                {
                    if (report.IsCanceled && update.IsCancellationRequested && token.IsCancellationRequested && failure is OperationCanceledException cancellation && cancellation.CancellationToken == update.Token)
                        throw new OperationCanceledException(token);
                    throw new McpResourceCallbackException("progress update", report, (Exception?)report.Exception ?? failure);
                }
            }
            finally { callback.Value = prior; }
            CheckCancellation(update.Token);
        }
        private void CheckCancellation(CancellationToken updateToken)
        {
            if (!updateToken.IsCancellationRequested) return;
            if (token.IsCancellationRequested) throw new OperationCanceledException(token);
            throw new McpResourceCallbackException("progress callback cancellation", null, new OperationCanceledException(updateToken));
        }
        internal async Task<Exception?> JoinAsync()
        {
            Task[] admitted; Exception? rejected; lock (gate) { closed = true; admitted = originals.ToArray(); rejected = admissionFailure; }
            var failures = new List<Exception>();
            if (rejected is not null) failures.Add(rejected);
            foreach (var original in admitted)
                try { await original.ConfigureAwait(false); }
                catch (Exception error)
                {
                    var retained = original.IsFaulted ? (Exception)original.Exception! :
                        token.IsCancellationRequested && error is OperationCanceledException cancellation && cancellation.CancellationToken == token ? error :
                        new McpResourceCallbackException("progress operation", original, error);
                    if (!failures.Any(existing => ReferenceEquals(existing, retained))) failures.Add(retained);
                }
            return failures.Count == 0 ? null : failures.Count == 1 ? failures[0] : new AggregateException(failures);
        }
    }
    private sealed class InvocationProgress(string server, string tool, IExtensionToolInvocationContext context, CancellationToken token, AsyncLocal<bool> callback)
    {
        private readonly object gate = new(); private Task pending = Task.CompletedTask; private bool closed;
        internal ValueTask ReportAsync(McpProgress progress, CancellationToken callbackToken)
        {
            lock (gate)
            {
                if (closed) throw new InvalidOperationException("MCP progress admission closed.");
                var previous = pending;
                pending = previous.ContinueWith(async _ =>
                {
                    await previous.ConfigureAwait(false);
                    using var update = CancellationTokenSource.CreateLinkedTokenSource(token, callbackToken);
                    update.Token.ThrowIfCancellationRequested();
                    var total = progress.Total is { } supplied ? "/" + supplied.ToString(CultureInfo.InvariantCulture) : "";
                    var text = progress.Message ?? "Progress " + progress.Progress.ToString(CultureInfo.InvariantCulture) + total;
                    callback.Value = true;
                    try { await context.ReportUpdateAsync(Json(new { content = new[] { new { type = "text", text } }, details = new { server, tool } }), update.Token).ConfigureAwait(false); }
                    finally { callback.Value = false; }
                    update.Token.ThrowIfCancellationRequested();
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
                return new(pending);
            }
        }
        internal async Task<Exception?> JoinAsync()
        { Task original; lock (gate) { closed = true; original = pending; } try { await original.ConfigureAwait(false); return null; } catch (Exception error) { return error; } }
    }
}
