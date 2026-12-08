// Decision 0019 (PiSharp Desktop): a client for the host's /v1/desk routes (docs/desktop-host-api.md section 2). Requests go through
// PiSharp.Durable.Client's DurableDeviceClient.SendAsync, so a desk error reads like any other device error (DurableApiException with the
// device's code). /v1/desk/events sends arrays as data (approvals, threads), which the client's SseReader does not yield, so this file
// reads that stream itself and follows it across reconnects with the same backoff (1 s doubling to 15 s, 45 s of silence is dead).
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.Services;

/// <summary>One frame of <c>/v1/desk/events</c>: <c>approvals</c>, <c>threads</c>, <c>status</c> or <c>tasks</c>, or <c>connected</c>
/// / <c>disconnected</c> from the client itself.</summary>
public sealed record DeskEvent(string Type, JsonNode? Data);

/// <summary>The host's <c>/v1/desk</c> API.</summary>
public sealed partial class DeskClient : IDisposable
{
    private readonly DurableDeviceClient device;
    private readonly HttpClient stream;

    /// <summary>A client for the host at <paramref name="baseUrl"/>.</summary>
    public DeskClient(Uri baseUrl, string token, HttpMessageHandler? handler = null)
    {
        device = new DurableDeviceClient(baseUrl, token, handler is null ? null : new NonDisposingHandler(handler));
        stream = new HttpClient(handler is null ? new SocketsHttpHandler() : new NonDisposingHandler(handler), disposeHandler: true)
        {
            BaseAddress = baseUrl,
            Timeout = Timeout.InfiniteTimeSpan,
        };
        stream.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public async Task<DeskStatus> StatusAsync(CancellationToken cancellationToken = default) =>
        DeskJson.Read<DeskStatus>(await device.GetAsync("/v1/desk/status", TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false)) ?? new();

    public Task StopHostAsync(CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Post, "/v1/desk/stop", new JsonObject(), cancellationToken: cancellationToken);

    public async Task<bool> SetAutostartAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        var answer = await device.SendAsync(HttpMethod.Put, "/v1/desk/autostart", new JsonObject { ["enabled"] = enabled },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return answer?["enabled"] is JsonValue value && value.TryGetValue<bool>(out var on) ? on : enabled;
    }

    public async Task<IReadOnlyList<DeskProject>> ProjectsAsync(CancellationToken cancellationToken = default) =>
        DeskJson.Read<List<DeskProject>>(await device.GetAsync("/v1/desk/projects", cancellationToken: cancellationToken).ConfigureAwait(false)) ?? [];

    public async Task<DeskProject> AddProjectAsync(string path, string? name, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject { ["path"] = path };
        if (!string.IsNullOrWhiteSpace(name)) body["name"] = name;
        return DeskJson.Read<DeskProject>(await device.SendAsync(HttpMethod.Post, "/v1/desk/projects", body, cancellationToken: cancellationToken)
            .ConfigureAwait(false)) ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no project.");
    }

    public Task RemoveProjectAsync(string id, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Delete, "/v1/desk/projects/" + Uri.EscapeDataString(id), cancellationToken: cancellationToken);

    public async Task<IReadOnlyList<DeskThread>> ThreadsAsync(CancellationToken cancellationToken = default) =>
        DeskJson.Read<List<DeskThread>>(await device.GetAsync("/v1/desk/threads", cancellationToken: cancellationToken).ConfigureAwait(false)) ?? [];

    public async Task<DeskThread> CreateThreadAsync(NewThreadRequest request, CancellationToken cancellationToken = default) =>
        DeskJson.Read<DeskThread>(await device.SendAsync(HttpMethod.Post, "/v1/desk/threads", DeskJson.Write(request),
            cancellationToken: cancellationToken).ConfigureAwait(false)) ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no thread.");

    /// <summary><c>PATCH /v1/desk/threads/{sessionId}</c> with <c>{ name?, accessMode?, settled?, archived? }</c>.</summary>
    public async Task<DeskThread?> UpdateThreadAsync(string sessionId, string? name = null, string? accessMode = null, bool? settled = null,
        bool? archived = null, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject();
        if (name is not null) body["name"] = name;
        if (accessMode is not null) body["accessMode"] = accessMode;
        if (settled is not null) body["settled"] = settled.Value;
        if (archived is not null) body["archived"] = archived.Value;
        return DeskJson.Read<DeskThread>(await device.SendAsync(HttpMethod.Patch, "/v1/desk/threads/" + Uri.EscapeDataString(sessionId), body,
            cancellationToken: cancellationToken).ConfigureAwait(false));
    }

    public Task DeleteThreadAsync(string sessionId, bool removeWorktree, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Delete, $"/v1/desk/threads/{Uri.EscapeDataString(sessionId)}?removeWorktree={(removeWorktree ? "true" : "false")}",
            cancellationToken: cancellationToken);

    public async Task<IReadOnlyList<DeskApproval>> ApprovalsAsync(CancellationToken cancellationToken = default) =>
        DeskJson.Read<List<DeskApproval>>(await device.GetAsync("/v1/desk/approvals", cancellationToken: cancellationToken).ConfigureAwait(false)) ?? [];

    /// <summary><c>POST /v1/desk/approvals/{id}</c> with <c>{ choice, reason? }</c>; <paramref name="choice"/> is one of
    /// <see cref="ApprovalChoices"/>.</summary>
    public Task DecideAsync(string approvalId, string choice, string? reason = null, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject { ["choice"] = choice };
        if (!string.IsNullOrWhiteSpace(reason)) body["reason"] = reason;
        return device.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + Uri.EscapeDataString(approvalId), body, cancellationToken: cancellationToken);
    }

    public async Task<DeskModelCatalog> ModelsAsync(CancellationToken cancellationToken = default) =>
        DeskJson.Read<DeskModelCatalog>(await device.GetAsync("/v1/desk/models", cancellationToken: cancellationToken).ConfigureAwait(false)) ?? new();

    public async Task<ToolsSettings> ToolsAsync(CancellationToken cancellationToken = default) =>
        DeskJson.Read<ToolsSettings>(await device.GetAsync("/v1/desk/settings/tools", cancellationToken: cancellationToken).ConfigureAwait(false)) ?? new();

    public async Task<ToolsSettings> SaveToolsAsync(ToolsSettings settings, CancellationToken cancellationToken = default) =>
        DeskJson.Read<ToolsSettings>(await device.SendAsync(HttpMethod.Put, "/v1/desk/settings/tools", DeskJson.Write(settings),
            cancellationToken: cancellationToken).ConfigureAwait(false)) ?? settings;

    public async Task<IReadOnlyList<DeskAccount>> AccountsAsync(CancellationToken cancellationToken = default) =>
        DeskJson.Read<List<DeskAccount>>(await device.GetAsync("/v1/desk/accounts", cancellationToken: cancellationToken).ConfigureAwait(false)) ?? [];

    /// <summary>Adds an API key (with optional provider settings such as Azure endpoint configuration). The key is sent once and never kept by the app.</summary>
    public async Task<DeskAccount?> AddApiKeyAsync(string provider, string key, string? label, IReadOnlyDictionary<string, string>? settings = null,
        CancellationToken cancellationToken = default)
    {
        var body = new JsonObject { ["provider"] = provider, ["key"] = key };
        if (!string.IsNullOrWhiteSpace(label)) body["label"] = label;
        if (settings is { Count: > 0 })
        {
            var map = new JsonObject();
            foreach (var (k, v) in settings)
                if (!string.IsNullOrWhiteSpace(v)) map[k] = v.Trim();
            if (map.Count > 0) body["settings"] = map;
        }
        return DeskJson.Read<DeskAccount>(await device.SendAsync(HttpMethod.Post, "/v1/desk/accounts/api-key", body, cancellationToken: cancellationToken)
            .ConfigureAwait(false));
    }

    public Task RemoveAccountAsync(string id, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Delete, "/v1/desk/accounts/" + Uri.EscapeDataString(id), cancellationToken: cancellationToken);

    /// <summary><paramref name="provider"/> is <c>openai-codex</c> or <c>github-copilot</c>; <paramref name="method"/> <c>browser</c> or
    /// <c>deviceCode</c>.</summary>
    public async Task<SignInStart> StartSignInAsync(string provider, string method, CancellationToken cancellationToken = default) =>
        DeskJson.Read<SignInStart>(await device.SendAsync(HttpMethod.Post, "/v1/desk/accounts/sign-in",
            new JsonObject { ["provider"] = provider, ["method"] = method }, cancellationToken: cancellationToken).ConfigureAwait(false))
            ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host started no sign-in.");

    public async Task<SignInState> SignInStateAsync(string flowId, CancellationToken cancellationToken = default) =>
        DeskJson.Read<SignInState>(await device.GetAsync("/v1/desk/accounts/sign-in/" + Uri.EscapeDataString(flowId), cancellationToken: cancellationToken)
            .ConfigureAwait(false)) ?? new();

    /// <summary>
    /// Follows <c>/v1/desk/events</c> until <paramref name="cancellationToken"/> ends it. Each connection yields <c>connected</c> and then the
    /// host's snapshots; a broken connection yields <c>disconnected</c> (data: the reason) and reconnects after 1 s doubling to 15 s.
    /// </summary>
    public async IAsyncEnumerable<DeskEvent> EventsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!cancellationToken.IsCancellationRequested)
        {
            var reason = "The event stream ended.";
            using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            silence.CancelAfter(TimeSpan.FromSeconds(45));
            var connected = false;
            HttpResponseMessage? response = null;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/desk/events");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                response = await stream.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, silence.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) connected = true;
                else reason = $"The host answered {(int)response.StatusCode}.";
            }
            catch (Exception failure) when (failure is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                reason = failure is OperationCanceledException ? "The host did not answer." : failure.Message;
            }
            if (connected && response is not null)
            {
                yield return new DeskEvent("connected", null);
                backoff = TimeSpan.FromSeconds(1);
                var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using (body.ConfigureAwait(false))
                {
                    var frames = ReadAsync(body, () => silence.CancelAfter(TimeSpan.FromSeconds(45)), silence.Token).GetAsyncEnumerator(silence.Token);
                    await using (frames.ConfigureAwait(false))
                    {
                        while (true)
                        {
                            bool more;
                            try { more = await frames.MoveNextAsync().ConfigureAwait(false); }
                            catch (Exception failure) when (failure is IOException or HttpRequestException or OperationCanceledException &&
                                !cancellationToken.IsCancellationRequested)
                            {
                                reason = failure is OperationCanceledException ? "No data for 45 s." : failure.Message;
                                break;
                            }
                            if (!more) break;
                            yield return frames.Current;
                        }
                    }
                }
            }
            response?.Dispose();
            if (cancellationToken.IsCancellationRequested) yield break;
            yield return new DeskEvent("disconnected", JsonValue.Create(reason));
            try { await Task.Delay(backoff, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { yield break; }
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, TimeSpan.FromSeconds(15).Ticks));
        }
    }

    /// <summary>Reads Server-Sent Events whose data may be any JSON value. A frame with no <c>event:</c> takes its type from the data's
    /// <c>type</c>, if it is an object.</summary>
    public static async IAsyncEnumerable<DeskEvent> ReadAsync(Stream body, Action? onActivity = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var reader = new StreamReader(body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 16384, leaveOpen: true);
        string? name = null;
        var data = new StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null) yield break;
            onActivity?.Invoke();
            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    JsonNode? node;
                    try { node = JsonNode.Parse(data.ToString()); }
                    catch (System.Text.Json.JsonException) { node = null; }
                    var type = name ?? (node is JsonObject json && json["type"] is JsonValue value && value.TryGetValue<string>(out var t) ? t : "message");
                    yield return new DeskEvent(type, node);
                }
                name = null;
                data.Clear();
                continue;
            }
            if (line[0] == ':') continue;
            var colon = line.IndexOf(':');
            var field = colon < 0 ? line : line[..colon];
            var text = colon < 0 ? "" : line[(colon + 1)..];
            if (text.StartsWith(' ')) text = text[1..];
            if (field == "data")
            {
                if (data.Length > 0) data.Append('\n');
                data.Append(text);
            }
            else if (field == "event") name = text;
        }
    }

    public void Dispose()
    {
        device.Dispose();
        stream.Dispose();
    }

    /// <summary>Lets several clients share one handler (a test server's) without the first to be disposed closing it.</summary>
    internal sealed class NonDisposingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override void Dispose(bool disposing)
        {
            // The inner handler belongs to the caller.
        }
    }
}
