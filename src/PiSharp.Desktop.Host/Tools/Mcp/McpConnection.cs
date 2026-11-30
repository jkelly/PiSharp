// Decision 0020 (docs/desktop-host-api.md, section 5.3): one host-wide connection to one MCP server (a scope, a project and a server),
// shared by every session that uses the server. It owns an McpServerRuntime (PiSharp.Extensions.Runtime) over the channel the CLI's own
// builders make (PiSharp.ModelRuntime's McpChannels: the stdio admission with Windows command resolution, or the streamable-HTTP binding),
// with "secret:<key>" values read from the host's secrets and the CLI's $VAR, ${VAR} and !command values resolved as the CLI resolves them.
//
// It opens lazily (EnsureStarted, or RestartAsync). A failed attempt retries after 1 s, 2 s, 4 s ... up to 60 s; after 5 attempts it stays
// failed until a restart. An HTTP server that answers 401 needs a sign-in: it reports needs-auth and does not retry. A server that uses
// OAuth gets the hub's token authentication (McpHub.SignIn.cs), which refreshes expired tokens; a sign-in restarts it. notifications/tools/list_changed refreshes the tools (the runtime republishes them); notifications/message and the
// server's stderr go to <data>\logs\mcp-<scope>-<name>.log and to a 500-line ring. A server that dies while connected is found by its next
// call, and the runtime reconnects on the call after it (a call that may have run is never sent again).
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PiSharp.Cli.Mcp;
using PiSharp.Cli.Mcp.Transport;
using PiSharp.Contracts;
using PiSharp.Extensions;
using PiSharp.Extensions.Mcp.Authentication;
using PiSharp.Extensions.Mcp.Configuration;
using PiSharp.Extensions.Mcp.Runtime;
using PiSharp.Extensions.Mcp.Transport;
using PiSharp.Extensions.Runtime.Mcp;

namespace PiSharp.Desktop.Host;

/// <summary>The states of a server (section 5.3).</summary>
internal static class McpStates
{
    public const string Disabled = "disabled";
    public const string Untrusted = "untrusted";
    public const string Idle = "idle";
    public const string Connecting = "connecting";
    public const string Connected = "connected";
    public const string Failed = "failed";
    public const string NeedsAuth = "needs-auth";
}

/// <summary>What a connection needs from its hub.</summary>
internal sealed record McpConnectionHost(string Cwd, string Home, string LogFile, HttpClient Http, McpConfigValueResolver Resolve, ILogger Log,
    Action<McpConnection> Changed, Func<Uri, McpAdmittedHttpAuthentication?>? Authentication = null);

/// <summary>One server's connection.</summary>
internal sealed class McpConnection : IAsyncDisposable
{
    /// <summary>Attempts before a connection stays failed.</summary>
    public const int MaximumAttempts = 5;
    private const int RingLines = 500;
    private static long generations;

    private readonly McpConnectionHost host;
    private readonly Lock gate = new();
    private readonly Queue<string> ring = new();
    private readonly Lock logGate = new();
    private McpServerRuntime? runtime;
    private McpNativeDuplexLease? lease;
    private string harvested = "";
    private CancellationTokenSource? loopStop;
    private Task loop = Task.CompletedTask;
    private TaskCompletionSource? firstAttempt;
    private string state = McpStates.Idle;
    private string? error;
    private ImmutableArray<McpOfferedTool>? tools;
    private bool started, closed;

    public McpConnection(McpDefinition definition, McpConnectionHost host)
    {
        Definition = definition;
        this.host = host;
    }

    /// <summary>The server this connects to (its config hash names the connection).</summary>
    public McpDefinition Definition { get; }

    public McpServerEntry Entry => Definition.Entry!;

    /// <summary>The state and error.</summary>
    public (string State, string? Error) Status
    {
        get { lock (gate) return (state, error); }
    }

    /// <summary>The tools the server listed, or null before it first connected.</summary>
    public ImmutableArray<McpOfferedTool>? Tools
    {
        get { lock (gate) return tools; }
    }

    /// <summary>Starts connecting unless the connection already started (a failed one waits for a restart).</summary>
    public void EnsureStarted()
    {
        lock (gate)
        {
            if (started || closed) return;
            started = true;
            StartLoop();
        }
    }

    /// <summary>Drops the connection, forgets the attempts and connects again; returns after the first attempt.</summary>
    public async Task RestartAsync(CancellationToken cancellationToken)
    {
        Task previous;
        CancellationTokenSource? stop;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            previous = loop;
            stop = loopStop;
            loopStop = null;
        }
        if (stop is not null) await stop.CancelAsync().ConfigureAwait(false);
        try { await previous.ConfigureAwait(false); } catch (Exception) { /* The old loop's outcome no longer matters. */ }
        stop?.Dispose();
        await DropRuntimeAsync().ConfigureAwait(false);
        Task waiting;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            started = true;
            StartLoop();
            waiting = firstAttempt!.Task;
        }
        await waiting.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void StartLoop()
    {
        var stop = new CancellationTokenSource();
        loopStop = stop;
        firstAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signal = firstAttempt;
        loop = Task.Run(() => RunAsync(signal, stop.Token));
    }

    private async Task RunAsync(TaskCompletionSource first, CancellationToken token)
    {
        var delay = TimeSpan.FromSeconds(1);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                SetState(McpStates.Connecting, attempt == 1 ? null : Status.Error);
                try
                {
                    var current = await RuntimeAsync().ConfigureAwait(false);
                    var snapshot = await current.ConnectAsync(token).ConfigureAwait(false);
                    Write($"connected: {snapshot.Catalog.Tools.Length} tool(s)");
                    SetState(McpStates.Connected, null, snapshot.Catalog.Tools);
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception failure)
                {
                    Harvest();
                    var message = Describe(failure);
                    Write($"connection attempt {attempt} failed: {message}");
                    await DropRuntimeAsync().ConfigureAwait(false);
                    if (NeedsAuth(failure))
                    {
                        SetState(McpStates.NeedsAuth, McpConfigurationReader.UsesOAuth(Entry.Config)
                            ? "This server needs a sign-in. Sign in from Settings › Tools & MCP."
                            : "The server refused the credentials in its Authorization header.");
                        return;
                    }
                    if (attempt >= MaximumAttempts)
                    {
                        SetState(McpStates.Failed, message);
                        return;
                    }
                    SetState(McpStates.Connecting, message);
                    first.TrySetResult();
                    await Task.Delay(delay, token).ConfigureAwait(false);
                    delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(60).Ticks));
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { /* Restarted or closed. */ }
        finally { first.TrySetResult(); }
    }

    private async Task<McpServerRuntime> RuntimeAsync()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (runtime is not null) return runtime;
        }
        McpServerRuntime? created = null;
        var options = new McpRuntimeOptions(Interlocked.Increment(ref generations), DataFolder.Version);
        McpNotificationHandler notification = async (method, parameters, token) =>
        {
            if (method == "notifications/message")
            {
                Write("server: " + MessageText(parameters));
                return;
            }
            if (method != "notifications/tools/list_changed" || Volatile.Read(ref created) is not { } owner) return;
            try
            {
                await owner.HandleNotificationAsync(method, token).ConfigureAwait(false);
                Write("tools changed: " + (owner.Snapshot.Catalog.Tools.Length) + " tool(s)");
            }
            catch (Exception failure) when (!token.IsCancellationRequested) { Write("refreshing the tools failed: " + Describe(failure)); }
        };
        var entry = Entry;
        // Resolving the env and headers values (secrets, $VAR, !command) happens here, so a missing secret fails this attempt.
        var channels = entry.Config.Transport == McpTransportKind.Http
            ? McpChannels.Http(entry, options, host.Http, host.Resolve, notification, host.Authentication)
            : McpChannels.Stdio(entry, host.Cwd, host.Home, McpChannels.ProcessEnvironment(), host.Resolve, notification, leased =>
            {
                Harvest();
                lock (logGate) { lease = leased; harvested = ""; }
            });
        created = new McpServerRuntime(entry, options, channels, (publication, _) =>
        {
            if (publication.Current.Catalog.Connected) SetTools(publication.Current.Catalog.Tools);
            return ValueTask.FromResult(new McpCatalogPublicationReceipt(publication.Current.Generation, publication.Current.Revision, true));
        });
        lock (gate)
        {
            if (closed || runtime is not null)
            {
                var other = runtime;
                _ = created.CloseAsync();
                ObjectDisposedException.ThrowIf(closed, this);
                return other!;
            }
            runtime = created;
        }
        return created;
    }

    private async Task DropRuntimeAsync()
    {
        McpServerRuntime? current;
        lock (gate)
        {
            current = runtime;
            runtime = null;
        }
        if (current is null) return;
        try { await current.CloseAsync().ConfigureAwait(false); }
        catch (Exception failure) { Write("closing the connection failed: " + Describe(failure)); }
        Harvest();
    }

    /// <summary>Calls tool <paramref name="tool"/> (the server's name).</summary>
    public async Task<JsonData> CallAsync(string tool, JsonData arguments, string callId, CancellationToken cancellationToken)
    {
        McpServerRuntime current;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (state != McpStates.Connected || runtime is null)
                throw new InvalidOperationException($"The MCP server \"{Definition.Name}\" is {state}" + (error is null ? "." : ": " + error));
            current = runtime;
        }
        try
        {
            return await current.CallToolAsync(tool, arguments, new InvocationContext(callId, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            Harvest();
            Write($"call {tool} failed: {Describe(failure)}");
            throw;
        }
    }

    /// <summary>The last <paramref name="tail"/> log lines.</summary>
    public IReadOnlyList<string> Lines(int tail)
    {
        Harvest();
        lock (logGate) return [.. ring.Skip(Math.Max(0, ring.Count - tail))];
    }

    /// <summary>Writes a line to the ring and the log file.</summary>
    public void Write(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var stamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
        var file = new StringBuilder();
        lock (logGate)
        {
            foreach (var line in lines)
            {
                if (line.Length == 0) continue;
                var entry = $"{stamp} {line}";
                ring.Enqueue(entry);
                while (ring.Count > RingLines) ring.Dequeue();
                file.Append(entry).Append('\n');
            }
            if (file.Length == 0) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(host.LogFile)!);
                File.AppendAllText(host.LogFile, file.ToString());
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                host.Log.LogDebug(failure, "The MCP log {Path} could not be written.", host.LogFile);
            }
        }
    }

    /// <summary>Moves what the server wrote to stderr since the last look into the log.</summary>
    private void Harvest()
    {
        string fresh;
        lock (logGate)
        {
            if (lease is null) return;
            string text;
            try { text = Encoding.UTF8.GetString(lease.CapturedStderr); }
            catch (Exception failure) when (failure is ObjectDisposedException or InvalidOperationException) { return; }
            fresh = text.StartsWith(harvested, StringComparison.Ordinal) ? text[harvested.Length..] : text;
            harvested = text;
        }
        if (fresh.Length > 0) Write(string.Join('\n', fresh.Split('\n').Select(line => "stderr: " + line.TrimEnd('\r')).Where(line => line.Length > 8)));
    }

    private void SetState(string next, string? message, ImmutableArray<McpOfferedTool>? listed = null)
    {
        lock (gate)
        {
            if (closed) return;
            state = next;
            error = message;
            if (listed is { } offered) tools = offered;
        }
        host.Changed(this);
    }

    private void SetTools(ImmutableArray<McpOfferedTool> offered)
    {
        lock (gate)
        {
            if (closed) return;
            tools = offered;
        }
        host.Changed(this);
    }

    private static bool NeedsAuth(Exception failure)
    {
        for (Exception? current = failure; current is not null; current = current.InnerException)
        {
            if (current is McpOAuthAuthorizationRequiredException or McpHttpStatusException { StatusCode: 401 }) return true;
            if (current is AggregateException aggregate && aggregate.InnerExceptions.Any(NeedsAuth)) return true;
        }
        return false;
    }

    internal static string Describe(Exception failure)
    {
        while (failure is AggregateException { InnerExceptions.Count: 1 } single) failure = single.InnerExceptions[0];
        var message = failure.Message.Split('\n')[0].TrimEnd('\r');
        return message.Length == 0 ? failure.GetType().Name : message;
    }

    private static string MessageText(JsonData? parameters)
    {
        if (parameters is not { } data || data.Value.ValueKind != JsonValueKind.Object) return parameters?.Value.GetRawText() ?? "";
        var value = data.Value;
        var level = value.TryGetProperty("level", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : "info";
        var logger = value.TryGetProperty("logger", out var g) && g.ValueKind == JsonValueKind.String ? g.GetString() + ": " : "";
        var text = value.TryGetProperty("data", out var d) ? d.ValueKind == JsonValueKind.String ? d.GetString() : d.GetRawText() : "";
        return $"{level}: {logger}{text}";
    }

    public async ValueTask DisposeAsync()
    {
        Task previous;
        CancellationTokenSource? stop;
        lock (gate)
        {
            if (closed) return;
            closed = true;
            previous = loop;
            stop = loopStop;
            loopStop = null;
        }
        if (stop is not null) await stop.CancelAsync().ConfigureAwait(false);
        try { await previous.ConfigureAwait(false); } catch (Exception) { /* Closing. */ }
        stop?.Dispose();
        McpServerRuntime? current;
        lock (gate)
        {
            current = runtime;
            runtime = null;
        }
        if (current is not null)
        {
            try { await current.CloseAsync().ConfigureAwait(false); }
            catch (Exception failure) { host.Log.LogDebug(failure, "Closing the MCP server {Name} failed.", Definition.Name); }
        }
        Harvest();
    }

    /// <summary>The invocation a desk tool call gives the runtime: the call's id and cancellation, no nested tools or updates.</summary>
    private sealed class InvocationContext(string callId, CancellationToken token) : IExtensionToolInvocationContext
    {
        public string OwnerId => "pisharp-desktop-mcp";
        public long OwnerGeneration => 1;
        public long SessionGeneration => 1;
        public CancellationToken OperationCancellationToken => token;
        public CancellationToken SessionCancellationToken => CancellationToken.None;
        public CancellationToken ExtensionLifetimeCancellationToken => CancellationToken.None;
        public string ToolCallId => callId;
        public ValueTask ReportUpdateAsync(JsonData partialResult, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
