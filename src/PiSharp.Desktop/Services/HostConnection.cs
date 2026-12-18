// Decision 0019 (PiSharp Desktop): finds or starts the background host (docs/desktop-host-api.md section 1). 1. Read host.json and token.
// 2. Have the host prove it holds the token. 3. If that fails, start PiSharp.Desktop.Host.exe from the app's own folder, detached, and poll
// host.json and the proof for up to 15 s. A connected host gives the app a DurableDeviceClient (threads), a DeskClient (/v1/desk) and a
// TaskClient (/v1/tasks).
//
// Security review 2026-12-17 (M5): the token goes only to a host that proved it holds it. Whatever answers at host.json's address gets a
// random nonce (POST /v1/desk/host-proof, no token) and must answer HMAC-SHA256(token, "pisharp-desktop-host-proof/v1\n" + nonce + "\n" +
// port); /healthz never gets the token. (M2) The app also makes an app session key, kept only in memory: it hands it to a host it starts on
// standard input (--app-key-stdin) and claims a session with it on a host it finds running (POST /v1/desk/app-session), then sends it in
// X-PiSharp-App-Key with every request. The host answers approvals and access-mode changes only with that key (the host's HostSecurity.cs).
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.Services;

/// <summary>Where the connection to the host stands.</summary>
public enum HostState
{
    /// <summary>Not tried yet.</summary>
    Idle,
    /// <summary>Reading host.json and checking that the host proves it holds the token.</summary>
    Connecting,
    /// <summary>The host was started and the app waits for it.</summary>
    Starting,
    /// <summary>Connected.</summary>
    Connected,
    /// <summary>No host answered.</summary>
    Unreachable,
}

/// <summary>How the app reaches its host.</summary>
public sealed record HostConnectionOptions
{
    /// <summary>The data folder; null is <see cref="HostDiscovery.DataDirectory"/>.</summary>
    public string? DataDirectory { get; init; }
    /// <summary>The host executable; null looks beside the app.</summary>
    public string? HostExecutable { get; init; }
    /// <summary>How long to wait for a started host.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>How often to poll while waiting.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(300);
    /// <summary>The HTTP handler for every client (tests); null uses sockets.</summary>
    public HttpMessageHandler? Handler { get; init; }
    /// <summary>Starts the host (tests replace it): the executable and the data folder.</summary>
    public Action<string, string>? Launch { get; init; }
}

/// <summary>The app's connection to its host.</summary>
public sealed class HostConnection : IDisposable
{
    /// <summary>The header that carries the app session key.</summary>
    public const string AppKeyHeader = "X-PiSharp-App-Key";

    private readonly HostConnectionOptions options;
    // The app session key (M2): random per app run, in memory only.
    private readonly string appKey = Base64Url(RandomNumberGenerator.GetBytes(32));
    private string? attachProblem;
    private HttpMessageHandler? localHandler;
    private DeskClient? localDesk;
    private DurableDeviceClient? localDevice;
    private DeskClient? remoteDesk;
    private DurableDeviceClient? remoteDevice;
    private HttpMessageHandler? remoteHandler;

    public HostConnection(HostConnectionOptions? options = null)
    {
        this.options = options ?? new HostConnectionOptions();
        DataDirectory = HostDiscovery.DataDirectory(this.options.DataDirectory);
    }

    /// <summary>The data folder the host uses.</summary>
    public string DataDirectory { get; }

    public HostState State { get; private set; }

    /// <summary>What the state means, for the banner and the welcome screen.</summary>
    public string Message { get; private set; } = "";

    /// <summary>The connected host's discovery file.</summary>
    public HostInfo? Info { get; private set; }

    /// <summary>The currently selected remote peer ID, or null when viewing this PC's local host.</summary>
    public string? ActivePeerId { get; private set; }

    /// <summary>Display name of the active host ("This PC" when local).</summary>
    public string ActiveHostName { get; private set; } = "This PC";

    /// <summary><c>local</c>, <c>desktop-host</c>, or <c>durable-device</c>.</summary>
    public string ActiveHostKind { get; private set; } = "local";

    /// <summary>True when viewing a paired remote peer through the local host proxy.</summary>
    public bool IsRemote => ActivePeerId is not null;

    /// <summary>Raised on any thread when <see cref="State"/> changes.</summary>
    public event Action<HostState>? StateChanged;

    /// <summary>The durable /v1 API of the active host (local or proxied remote peer).</summary>
    public DurableDeviceClient Device => (remoteDevice ?? localDevice) ?? throw new InvalidOperationException("The host is not connected.");

    /// <summary>The /v1/desk API of the active host (local or proxied remote peer).</summary>
    public DeskClient Desk => (remoteDesk ?? localDesk) ?? throw new InvalidOperationException("The host is not connected.");

    /// <summary>Always the local host's /v1/desk API (for Settings › Network, Settings › Host, and Host Switcher).</summary>
    public DeskClient LocalDesk => localDesk ?? throw new InvalidOperationException("The host is not connected.");

    /// <summary>The /v1/tasks API of the active host.</summary>
    public TaskClient Tasks => Device.Tasks;

    public bool IsConnected => State == HostState.Connected;

    /// <summary>Connects to the running host, or starts one when <paramref name="startIfMissing"/>. True when connected.</summary>
    public async Task<bool> ConnectAsync(bool startIfMissing = true, CancellationToken cancellationToken = default)
    {
        Set(HostState.Connecting, "Looking for the PiSharp host…");
        if (await TryAttachAsync(cancellationToken).ConfigureAwait(false)) return true;
        if (!startIfMissing)
        {
            Set(HostState.Unreachable, $"No host answered for {DataDirectory}.");
            return false;
        }
        var exe = options.HostExecutable ?? HostDiscovery.FindHostExecutable();
        if (exe is null)
        {
            Set(HostState.Unreachable, $"{HostDiscovery.HostExecutable} is not next to the app, and no host is running for {DataDirectory}.");
            return false;
        }
        Set(HostState.Starting, "Starting the PiSharp host…");
        try { (options.Launch ?? LaunchDetached)(exe, DataDirectory); }
        catch (Exception failure) when (failure is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            Set(HostState.Unreachable, "The host could not start: " + failure.Message);
            return false;
        }
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < options.StartTimeout)
        {
            await Task.Delay(options.PollInterval, cancellationToken).ConfigureAwait(false);
            if (await TryAttachAsync(cancellationToken).ConfigureAwait(false)) return true;
        }
        Set(HostState.Unreachable, $"The host did not answer within {options.StartTimeout.TotalSeconds:0} s." + (attachProblem is null ? "" : " " + attachProblem));
        return false;
    }

    /// <summary>Marks the host as gone (the event stream broke and a health check failed).</summary>
    public void MarkUnreachable(string message) => Set(HostState.Unreachable, message);

    /// <summary>Whether the connected local host still answers and still proves it holds the token (M5).</summary>
    public Task<bool> CheckHealthAsync(CancellationToken cancellationToken = default) =>
        Info is { } info && localDevice is not null ? ProvenAsync(info.Url, token ?? "", cancellationToken) : Task.FromResult(false);

    /// <summary>Switches the active workspace target to a paired peer (proxied via LocalDesk) or back to the local PC (peerId = null).</summary>
    public void SwitchTarget(string? peerId, string? name = null, string? kind = null)
    {
        DisposeRemote();
        if (string.IsNullOrWhiteSpace(peerId))
        {
            ActivePeerId = null;
            ActiveHostName = "This PC";
            ActiveHostKind = "local";
            if (Info is { } info && IsConnected) Set(HostState.Connected, $"Host running · {info.Url.Authority}");
            return;
        }
        if (Info is null || token is null) throw new InvalidOperationException("The local host is not connected.");
        var prefix = $"/v1/desk/network/peers/{Uri.EscapeDataString(peerId)}/proxy";
        var inner = options.Handler is null
            ? (HttpMessageHandler)new SocketsHttpHandler { PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30) }
            : new DeskClient.NonDisposingHandler(options.Handler);
        // The local host lets the app write through the proxy only with the app key (M2); it never forwards the key to the peer.
        remoteHandler = new PeerProxyPrefixHandler(prefix, new AppKeyHandler(appKey, inner));
        remoteDevice = new DurableDeviceClient(Info.Url, token, new DeskClient.NonDisposingHandler(remoteHandler));
        remoteDesk = new DeskClient(Info.Url, token, remoteHandler);
        ActivePeerId = peerId;
        ActiveHostName = string.IsNullOrWhiteSpace(name) ? peerId : name.Trim();
        ActiveHostKind = string.IsNullOrWhiteSpace(kind) ? "desktop-host" : kind.Trim();
        Set(HostState.Connected, $"Remote host · {ActiveHostName}");
    }

    /// <summary>Whether host.json now names a healthy host other than the connected one: the host restarted on another port (or with a new
    /// token), and the app should reattach.</summary>
    public async Task<bool> MovedAsync(CancellationToken cancellationToken = default)
    {
        if (HostDiscovery.TryRead(DataDirectory) is not { } found) return false;
        if (Info is { } info && found.Info.Url == info.Url && string.Equals(found.Token, token, StringComparison.Ordinal)) return false;
        return await ProvenAsync(found.Info.Url, found.Token, cancellationToken).ConfigureAwait(false);
    }

    private string? token;

    /// <summary><paramref name="text"/> with the host's token, and any <c>Bearer …</c> value, shown as dots (the connect snippets).</summary>
    public string MaskToken(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (token is { Length: > 0 } secret) text = text.Replace(secret, "••••••••", StringComparison.Ordinal);
        return System.Text.RegularExpressions.Regex.Replace(text, @"Bearer\s+(?!••••••••)[^\s""'\\]+", "Bearer ••••••••");
    }

    private async Task<bool> TryAttachAsync(CancellationToken cancellationToken)
    {
        if (HostDiscovery.TryRead(DataDirectory) is not { } found) return false;
        if (!await ProvenAsync(found.Info.Url, found.Token, cancellationToken).ConfigureAwait(false)) return false;
        await ClaimSessionAsync(found.Info.Url, found.Token, cancellationToken).ConfigureAwait(false);
        DisposeRemote();
        localDesk?.Dispose();
        localDevice?.Dispose();
        localHandler?.Dispose();
        Info = found.Info;
        token = found.Token;
        localHandler = new AppKeyHandler(appKey, Inner());
        localDevice = new DurableDeviceClient(found.Info.Url, found.Token, localHandler);
        localDesk = new DeskClient(found.Info.Url, found.Token, localHandler);
        var priorPeer = ActivePeerId;
        var priorName = ActiveHostName;
        var priorKind = ActiveHostKind;
        ActivePeerId = null;
        ActiveHostName = "This PC";
        ActiveHostKind = "local";
        if (priorPeer is not null)
        {
            SwitchTarget(priorPeer, priorName, priorKind);
            return true;
        }
        Set(HostState.Connected, $"Host running · {found.Info.Url.Authority}");
        return true;
    }

    // M5: POST /v1/desk/host-proof with a fresh nonce and no token; true when the answer is the HMAC only a holder of the token can make.
    private async Task<bool> ProvenAsync(Uri url, string bearer, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(bearer)) return false;
        using var http = options.Handler is null ? new HttpClient() : new HttpClient(new DeskClient.NonDisposingHandler(options.Handler), true);
        http.Timeout = TimeSpan.FromSeconds(3);
        var nonce = Base64Url(RandomNumberGenerator.GetBytes(32));
        try
        {
            using var response = await http.PostAsJsonAsync(new Uri(url, "v1/desk/host-proof"), new { nonce }, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                attachProblem = response.StatusCode == System.Net.HttpStatusCode.NotFound
                    ? "The host running for this data folder is an older version; stop PiSharp.Desktop.Host.exe (Task Manager) and open the app again."
                    : null;
                return false;
            }
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)) as JsonObject;
            var proof = body?["proof"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
            var expected = HostProof(bearer, nonce, url.Port);
            var ok = proof is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(proof), Encoding.UTF8.GetBytes(expected));
            attachProblem = ok ? null : $"Whatever answers at {url.Authority} could not prove it is this data folder's host, so the app did not send it the token.";
            return ok;
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>The proof a host holding <paramref name="secret"/> gives for <paramref name="nonce"/> on <paramref name="port"/> (M5).</summary>
    public static string HostProof(string secret, string nonce, int port) =>
        Base64Url(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes($"pisharp-desktop-host-proof/v1\n{nonce}\n{port.ToString(CultureInfo.InvariantCulture)}")));

    // M2: tells a proven host the app session key. A host the app started has it from standard input already; one that was running (autostart)
    // accepts the claim only from PiSharp.Desktop.exe beside it. A refusal is not an error: approvals then say to restart the host.
    private async Task ClaimSessionAsync(Uri url, string bearer, CancellationToken cancellationToken)
    {
        using var http = options.Handler is null ? new HttpClient() : new HttpClient(new DeskClient.NonDisposingHandler(options.Handler), true);
        http.Timeout = TimeSpan.FromSeconds(3);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(url, "v1/desk/app-session")) { Content = JsonContent.Create(new { key = appKey }) };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested) { }
    }

    private HttpMessageHandler Inner() => options.Handler is null
        ? new SocketsHttpHandler { PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30) }
        : new DeskClient.NonDisposingHandler(options.Handler);

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private void LaunchDetached(string exe, string dataDirectory)
    {
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            RedirectStandardInput = true,
        };
        start.ArgumentList.Add("--data");
        start.ArgumentList.Add(dataDirectory);
        // M2: the app session key on standard input, never on the command line or in a file.
        start.ArgumentList.Add("--app-key-stdin");
        using var process = Process.Start(start);
        if (process is null) return;
        process.StandardInput.WriteLine(appKey);
        process.StandardInput.Close();
    }
    private void Set(HostState state, string message)
    {
        State = state;
        Message = message;
        StateChanged?.Invoke(state);
    }

    private void DisposeRemote()
    {
        remoteDesk?.Dispose();
        remoteDesk = null;
        remoteDevice?.Dispose();
        remoteDevice = null;
        remoteHandler?.Dispose();
        remoteHandler = null;
    }

    public void Dispose()
    {
        DisposeRemote();
        localDesk?.Dispose();
        localDevice?.Dispose();
        localHandler?.Dispose();
    }

    /// <summary>Adds the app session key to every request (M2).</summary>
    private sealed class AppKeyHandler(string key, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Remove(AppKeyHeader);
            request.Headers.TryAddWithoutValidation(AppKeyHeader, key);
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>Rewrites root-relative /v1/... requests onto /v1/desk/network/peers/{id}/proxy/v1/... so every existing client works unchanged.</summary>
    private sealed class PeerProxyPrefixHandler(string prefixPath, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly string prefix = prefixPath.TrimEnd('/');

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is { } uri && !uri.AbsolutePath.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
            {
                var builder = new UriBuilder(uri) { Path = prefix + "/" + uri.AbsolutePath.TrimStart('/') };
                request.RequestUri = builder.Uri;
            }
            return base.SendAsync(request, cancellationToken);
        }
    }
}
