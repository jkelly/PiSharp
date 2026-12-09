// Decision 0019 (docs/desktop-host-api.md, section 2): GET /v1/desk/events. Every stream gets one snapshot of approvals, threads, status and
// tasks ({}) on connect; afterwards a change signals the kinds it touched, and each stream sends a fresh snapshot of each signalled kind once
// per 100 ms (bursts coalesce). A tasks event carries its own data ({taskId?, runId?}) and is sent as raised. An idle stream sends ": ping"
// every 15 s. A stream whose viewer is too slow (over 256 queued signals) drops the oldest signals; the snapshots it sends are always fresh.
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace PiSharp.Desktop.Host;

/// <summary>The kinds of desk events.</summary>
internal static class DeskEventKinds
{
    public const string Approvals = "approvals";
    public const string Threads = "threads";
    public const string Status = "status";
    public const string Tasks = "tasks";
    /// <summary>Decision 0020: an MCP server changed (data <c>{ name?, projectId? }</c>); the app reads <c>/v1/desk/mcp/servers</c> again.</summary>
    public const string Mcp = "mcp";
    /// <summary>Decision 0020: skills or script tools changed (data <c>{}</c>).</summary>
    public const string Tools = "tools";
    /// <summary>Decision 0021: computer use started, ended or changed (data <c>{}</c>); the app reads <c>/v1/desk/computer/status</c>.</summary>
    public const string Computer = "computer";
    /// <summary>Accounts or custom providers (<c>models.json</c>) changed (data <c>{}</c>); the app reads <c>/v1/desk/models</c> again.</summary>
    public const string Models = "models";
    /// <summary>Local llama.cpp GGUF models, settings, or GPU allocations changed (data <c>{}</c>); the app reads <c>/v1/desk/local-models</c> again.</summary>
    public const string LocalLlama = "local-llama";
    /// <summary>Network settings, pairing state, LAN discovery, or remote peers changed (data <c>{}</c>); the app reads <c>/v1/desk/network</c> again.</summary>
    public const string Network = "network";
    /// <summary>Decision 0022: external harness settings or probe status changed (data <c>{}</c>).</summary>
    public const string Harnesses = "harnesses";
}

/// <summary>One signal: a kind, and for <c>tasks</c> its data.</summary>
internal sealed record DeskSignal(string Kind, JsonNode? Data = null);

/// <summary>The desk event fan-out.</summary>
internal sealed class DeskEvents
{
    private readonly Lock gate = new();
    private readonly List<Channel<DeskSignal>> subscribers = [];

    /// <summary>Signals <paramref name="kinds"/> to every stream.</summary>
    public void Signal(params string[] kinds)
    {
        foreach (var kind in kinds) Publish(new DeskSignal(kind));
    }

    /// <summary>Sends one signal to every stream.</summary>
    public void Publish(DeskSignal signal)
    {
        Channel<DeskSignal>[] all;
        lock (gate) all = [.. subscribers];
        foreach (var channel in all) channel.Writer.TryWrite(signal);
    }

    /// <summary>Streams events to <paramref name="http"/> until the request ends or <paramref name="stopping"/> fires.</summary>
    public async Task StreamAsync(HttpContextLike http, Func<string, CancellationToken, Task<JsonNode>> snapshot, CancellationToken stopping)
    {
        var channel = Channel.CreateBounded<DeskSignal>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
        lock (gate) subscribers.Add(channel);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(http.Aborted, stopping);
        var token = linked.Token;
        try
        {
            foreach (var kind in new[] { DeskEventKinds.Approvals, DeskEventKinds.Threads, DeskEventKinds.Status })
                await WriteAsync(http, kind, await snapshot(kind, token).ConfigureAwait(false), token).ConfigureAwait(false);
            await WriteAsync(http, DeskEventKinds.Tasks, new JsonObject(), token).ConfigureAwait(false);
            while (!token.IsCancellationRequested)
            {
                using var ping = CancellationTokenSource.CreateLinkedTokenSource(token);
                ping.CancelAfter(TimeSpan.FromSeconds(15));
                bool ready;
                try { ready = await channel.Reader.WaitToReadAsync(ping.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    await http.WriteAsync(": ping\n\n", token).ConfigureAwait(false);
                    continue;
                }
                if (!ready) break;
                await Task.Delay(100, token).ConfigureAwait(false);
                var kinds = new List<string>();
                while (channel.Reader.TryRead(out var signal))
                {
                    // tasks, and mcp/tools signals that carry data, are sent as they are; the others coalesce into one snapshot each.
                    if (signal.Kind == DeskEventKinds.Tasks || signal.Data is not null && signal.Kind is DeskEventKinds.Mcp or DeskEventKinds.Tools)
                        await WriteAsync(http, signal.Kind, signal.Data ?? new JsonObject(), token).ConfigureAwait(false);
                    else if (!kinds.Contains(signal.Kind)) kinds.Add(signal.Kind);
                }
                foreach (var kind in kinds) await WriteAsync(http, kind, await snapshot(kind, token).ConfigureAwait(false), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { /* The viewer left, or the host is stopping. */ }
        catch (IOException) { /* The viewer left. */ }
        finally
        {
            lock (gate) subscribers.Remove(channel);
        }
    }

    private static Task WriteAsync(HttpContextLike http, string kind, JsonNode data, CancellationToken token) =>
        http.WriteAsync($"event: {kind}\ndata: {data.ToJsonString(DeskJson.Options)}\n\n", token);
}

/// <summary>What a stream writes to: the response, abstracted so the fan-out has no ASP.NET dependency in its logic.</summary>
internal sealed class HttpContextLike(Microsoft.AspNetCore.Http.HttpContext http)
{
    public CancellationToken Aborted => http.RequestAborted;

    public async Task WriteAsync(string text, CancellationToken token)
    {
        await http.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(text), token).ConfigureAwait(false);
        await http.Response.Body.FlushAsync(token).ConfigureAwait(false);
    }
}
