// Decision 0019 (PiSharp Desktop): finds or starts the background host (docs/desktop-host-api.md section 1). 1. Read host.json and token.
// 2. GET /healthz. 3. If that fails, start PiSharp.Desktop.Host.exe from the app's own folder, detached, and poll host.json and /healthz for
// up to 15 s. A connected host gives the app a DurableDeviceClient (threads), a DeskClient (/v1/desk) and a TaskClient (/v1/tasks).
using System.Diagnostics;
using System.Net.Http.Headers;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.Services;

/// <summary>Where the connection to the host stands.</summary>
public enum HostState
{
    /// <summary>Not tried yet.</summary>
    Idle,
    /// <summary>Reading host.json and checking /healthz.</summary>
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
    private readonly HostConnectionOptions options;
    private DeskClient? desk;
    private DurableDeviceClient? device;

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

    /// <summary>Raised on any thread when <see cref="State"/> changes.</summary>
    public event Action<HostState>? StateChanged;

    /// <summary>The durable /v1 API (threads, transcripts, questions, plan mode).</summary>
    public DurableDeviceClient Device => device ?? throw new InvalidOperationException("The host is not connected.");

    /// <summary>The /v1/desk API.</summary>
    public DeskClient Desk => desk ?? throw new InvalidOperationException("The host is not connected.");

    /// <summary>The /v1/tasks API.</summary>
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
        Set(HostState.Unreachable, $"The host did not answer within {options.StartTimeout.TotalSeconds:0} s.");
        return false;
    }

    /// <summary>Marks the host as gone (the event stream broke and a health check failed).</summary>
    public void MarkUnreachable(string message) => Set(HostState.Unreachable, message);

    /// <summary>GET /healthz on the connected host.</summary>
    public Task<bool> CheckHealthAsync(CancellationToken cancellationToken = default) =>
        Info is { } info && device is not null ? HealthyAsync(info.Url, token ?? "", cancellationToken) : Task.FromResult(false);

    /// <summary>Whether host.json now names a healthy host other than the connected one: the host restarted on another port (or with a new
    /// token), and the app should reattach.</summary>
    public async Task<bool> MovedAsync(CancellationToken cancellationToken = default)
    {
        if (HostDiscovery.TryRead(DataDirectory) is not { } found) return false;
        if (Info is { } info && found.Info.Url == info.Url && string.Equals(found.Token, token, StringComparison.Ordinal)) return false;
        return await HealthyAsync(found.Info.Url, found.Token, cancellationToken).ConfigureAwait(false);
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
        if (!await HealthyAsync(found.Info.Url, found.Token, cancellationToken).ConfigureAwait(false)) return false;
        desk?.Dispose();
        device?.Dispose();
        Info = found.Info;
        token = found.Token;
        device = new DurableDeviceClient(found.Info.Url, found.Token, options.Handler is null ? null : new DeskClient.NonDisposingHandler(options.Handler));
        desk = new DeskClient(found.Info.Url, found.Token, options.Handler);
        Set(HostState.Connected, $"Host running · {found.Info.Url.Authority}");
        return true;
    }

    private async Task<bool> HealthyAsync(Uri url, string bearer, CancellationToken cancellationToken)
    {
        using var http = options.Handler is null ? new HttpClient() : new HttpClient(new DeskClient.NonDisposingHandler(options.Handler), true);
        http.Timeout = TimeSpan.FromSeconds(3);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, "healthz"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private static void LaunchDetached(string exe, string dataDirectory)
    {
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
        };
        start.ArgumentList.Add("--data");
        start.ArgumentList.Add(dataDirectory);
        using var process = Process.Start(start);
    }

    private void Set(HostState state, string message)
    {
        State = state;
        Message = message;
        StateChanged?.Invoke(state);
    }

    public void Dispose()
    {
        desk?.Dispose();
        device?.Dispose();
    }
}
