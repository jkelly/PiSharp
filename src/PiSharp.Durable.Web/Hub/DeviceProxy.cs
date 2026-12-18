// PiSharp-only (decision 0008). The browser's device requests, after durable-pi's hub proxy (apps/dpi-playground/apps/dpi-playground-hub/
// src/proxy.ts, MIT): `/api/devices/{id}/v1/{path}` goes to the device with its token added, so the browser never holds one. Streams are
// refused here (the per-tab stream carries them), requests time out after 330 s (a send may wait up to 300 s), and `Idempotency-Key` goes
// up while `Idempotent-Replay` comes back. An unreachable device answers 502 with the `offline` code. Since the security review of
// 2026-12-17 (M9) only JSON and plain text come back, with nosniff and a sandboxing policy, and an export always downloads (see below).
using System.Net.Http.Headers;
using PiSharp.Durable.Client;

namespace PiSharp.Durable.Web.Hub;

/// <summary>Forwards REST calls to devices.</summary>
public sealed class DeviceProxy(DeviceRegistry registry, DeviceMonitor monitor, HubOptions options, IHttpClientFactory clients)
{
    /// <summary>The name of the proxy's HTTP client.</summary>
    public const string ClientName = "device-proxy";

    public async Task HandleAsync(HttpContext http, string id, string path)
    {
        if (path.StartsWith("trigger-credentials", StringComparison.Ordinal)) http.Response.Headers.CacheControl = "no-store";
        var device = registry.Get(id);
        if (device is null)
        {
            await WriteErrorAsync(http, 404, DurableErrorCodes.NotFound, $"No device {id}.").ConfigureAwait(false);
            return;
        }
        if (path.EndsWith("/events", StringComparison.Ordinal) || path == "events")
        {
            await WriteErrorAsync(http, 400, DurableErrorCodes.Invalid, "Streams go through /api/stream.").ConfigureAwait(false);
            return;
        }
        var token = registry.Token(id);
        if (token is null)
        {
            await WriteErrorAsync(http, 401, DurableErrorCodes.Unauthorized, $"No token for {id}. Enter it on the Devices page.").ConfigureAwait(false);
            return;
        }
        var target = new Uri(new Uri(device.Url), "/v1/" + path + http.Request.QueryString.Value);
        using var request = new HttpRequestMessage(new HttpMethod(http.Request.Method), target);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (http.Request.Headers.TryGetValue("Idempotency-Key", out var key)) request.Headers.TryAddWithoutValidation("Idempotency-Key", key.ToString());
        if (http.Request.ContentLength > 0 || http.Request.Headers.TransferEncoding.Count > 0)
        {
            var body = new MemoryStream();
            await http.Request.Body.CopyToAsync(body, http.RequestAborted).ConfigureAwait(false);
            body.Position = 0;
            request.Content = new StreamContent(body);
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(http.Request.ContentType ?? "application/json");
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        limit.CancelAfter(options.ProxyTimeout);
        HttpResponseMessage response;
        try
        {
            response = await clients.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is HttpRequestException or OperationCanceledException && !http.RequestAborted.IsCancellationRequested)
        {
            if (failure is HttpRequestException) monitor.Check(id);
            await WriteErrorAsync(http, 502, DurableErrorCodes.Offline, failure is OperationCanceledException
                ? $"{id} did not answer within {options.ProxyTimeout.TotalSeconds:0} s." : $"{id} is unreachable: {failure.Message}").ConfigureAwait(false);
            return;
        }
        using (response)
        {
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized) monitor.Check(id);
            var type = PassedType(response.Content.Headers.ContentType?.MediaType);
            if (type is null)
            {
                await WriteErrorAsync(http, 502, DurableErrorCodes.Unsupported,
                    $"{id} answered with {response.Content.Headers.ContentType?.MediaType}, which the hub does not pass on: it passes JSON and plain text only.")
                    .ConfigureAwait(false);
                return;
            }
            http.Response.StatusCode = (int)response.StatusCode;
            Harden(http.Response.Headers);
            http.Response.ContentType = type;
            if (response.Headers.TryGetValues("Idempotent-Replay", out var replay)) http.Response.Headers["Idempotent-Replay"] = replay.First();
            if (IsExport(path) || response.Content.Headers.ContentDisposition is not null)
                http.Response.Headers.ContentDisposition = Attachment(response.Content.Headers.ContentDisposition, type);
            await response.Content.CopyToAsync(http.Response.Body, http.RequestAborted).ConfigureAwait(false);
        }
    }

    // Security review 2026-12-17 (M9): a device's answer is data for the hub's scripts, never a page or a script of the hub's origin. A device
    // (malicious, or reached over plain HTTP and intercepted) could answer with HTML that loads a script from its own proxied path; that would
    // run as the hub and drive every other device, local included. So the proxy passes JSON and plain text only, under a fixed type the
    // browser must not second-guess (nosniff), with a policy that sandboxes anything opened directly, and an export (or any answer that names
    // a file) always downloads under a plain file name. The hub's own policy names only its script folders (Program.cs), not /api/.

    /// <summary>The policy every proxied answer carries instead of the hub's: nothing runs, nothing loads, and no page frames it.</summary>
    public const string ProxiedContentSecurityPolicy = "sandbox; default-src 'none'; frame-ancestors 'none'";

    /// <summary>The type the proxy sends for a device's media type: JSON (or none) as <c>application/json</c>, <c>text/plain</c> as it is,
    /// anything else null (refused).</summary>
    public static string? PassedType(string? mediaType) => mediaType switch
    {
        null or "" => "application/json; charset=utf-8",
        _ when mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase) =>
            "application/json; charset=utf-8",
        _ when mediaType.Equals("text/plain", StringComparison.OrdinalIgnoreCase) => "text/plain; charset=utf-8",
        _ => null,
    };

    /// <summary>Whether <paramref name="path"/> (after <c>v1/</c>) is an export, which always downloads.</summary>
    public static bool IsExport(string path) => path == "export" || path.EndsWith("/export", StringComparison.Ordinal);

    /// <summary><c>attachment</c> with the device's file name cut to letters, digits, <c>.</c>, <c>-</c> and <c>_</c>, or <c>export.json</c> /
    /// <c>export.txt</c>.</summary>
    public static string Attachment(ContentDispositionHeaderValue? device, string type)
    {
        var given = (device?.FileNameStar ?? device?.FileName ?? "").Trim('"');
        var name = string.Concat(Path.GetFileName(given.Replace('\\', '/')).Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')).TrimStart('.');
        if (name.Length > 100) name = name[^100..];
        if (name.Length == 0) name = type.StartsWith("text/plain", StringComparison.Ordinal) ? "export.txt" : "export.json";
        return new ContentDispositionHeaderValue("attachment") { FileName = name }.ToString();
    }

    private static void Harden(IHeaderDictionary headers)
    {
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = ProxiedContentSecurityPolicy;
    }

    public static Task WriteErrorAsync(HttpContext http, int status, string code, string message)
    {
        http.Response.StatusCode = status;
        Harden(http.Response.Headers);
        http.Response.ContentType = "application/json; charset=utf-8";
        return http.Response.WriteAsync(DurableWire.Serialize(new ApiErrorBody(new ApiError(code, message))), http.RequestAborted);
    }
}
