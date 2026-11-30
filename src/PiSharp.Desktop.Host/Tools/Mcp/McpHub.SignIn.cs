// Decision 0020 (docs/desktop-host-api.md, section 5.3, "Sign-in"): OAuth sign-in for HTTP MCP servers, with the CLI's own sign-in
// (PiSharp.ModelRuntime/Mcp/Authentication, moved from PiSharp.Cli): discovery, dynamic client registration or a configured client, PKCE,
// and a loopback callback on 127.0.0.1 that the host listens on. The app opens the authorization URL in the browser; a person whose browser
// can't reach the loopback pastes the redirect URL instead. Tokens are kept in <data>\mcp-auth.dat, protected with DPAPI for the current
// user, under the server's key (user/<name> or <projectId>/<name>) and URL. Connections read them on every request and refresh them with the
// stored refresh token; a sign-in, a sign-out and a removal restart the server.
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using PiSharp.Cli.Mcp.Authentication;
using PiSharp.Cli.Mcp;
using PiSharp.Extensions.Mcp.Authentication;
using PiSharp.Extensions.Mcp.Configuration;
using PiSharp.Extensions.Mcp.Transport;
using PiSharp.Extensions.Runtime.Mcp.Authentication;
using McpSignInOptions = PiSharp.Cli.Mcp.Authentication.McpSignInOptions;

namespace PiSharp.Desktop.Host;

/// <summary>A sign-in as the API shows it: <c>pending</c> (with the authorization URL once it is known), <c>done</c>, <c>failed</c> or
/// <c>cancelled</c>.</summary>
internal sealed record McpSignInView(string Id, string Name, string? ProjectId, string State, string? Url, string? Error);

internal static class McpSignInStates
{
    public const string Pending = "pending";
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
}

internal sealed partial class McpHub
{
    /// <summary>How long a sign-in waits for the browser.</summary>
    internal static TimeSpan SignInLifetime { get; set; } = TimeSpan.FromMinutes(10);
    /// <summary>How long a finished sign-in can still be read.</summary>
    private static readonly TimeSpan FinishedLifetime = TimeSpan.FromMinutes(10);
    private const string ClientName = "PiSharp Desktop";

    private readonly Dictionary<string, SignInFlow> signIns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, McpOAuthChallenge> challenges = new(StringComparer.Ordinal);
    private McpOAuthCredentialStore? credentials;

    /// <summary>The OAuth tokens of every server.</summary>
    internal McpOAuthCredentialStore Credentials =>
        LazyInitializer.EnsureInitialized(ref credentials, () => new(new McpProtectedCredentialBackend(Path.Join(desk.Folder.Root, "mcp-auth.dat"))));

    /// <summary>Whether a server signs in with OAuth: an HTTP server without its own Authorization header or <c>auth: false</c>.</summary>
    internal static bool UsesOAuth(McpDefinition definition) => definition.Entry is { } entry && McpConfigurationReader.UsesOAuth(entry.Config);

    /// <summary>The server's URL as its channel uses it.</summary>
    private Uri ServerUrl(McpDefinition definition) => McpChannels.HttpBinding(definition.Entry!, (value, description) => ResolveValue(value, description)).Endpoint;

    /// <summary>Whether tokens are stored for the server.</summary>
    private bool SignedIn(McpDefinition definition)
    {
        try { return Credentials.Tokens(definition.Key, ServerUrl(definition))?.AccessToken is { Length: > 0 }; }
        catch (Exception error) when (error is not OutOfMemoryException) { return false; }
    }

    /// <summary>The token authentication of a connection: the stored access token on every request, refreshed when it expired.</summary>
    private McpAdmittedHttpAuthentication Authentication(McpDefinition definition, Uri url)
    {
        var store = Credentials.ForServer(definition.Key, url);
        var provider = new McpOAuthAuthProvider(store, () => McpSignInClient.Create(SignInOptions(definition, url, store, Silent)),
            challenge => challenges[definition.Key] = challenge);
        return provider.Authentication;
    }

    private static readonly McpSignInPrompt Silent = new(_ => { }, _ => Task.FromResult<string?>(null));

    private McpSignInOptions SignInOptions(McpDefinition definition, Uri url, IMcpAdmittedOAuthStateStore store, McpSignInPrompt prompt) =>
        new(url, store, McpOAuthSettings.From(definition.Entry!, (value, description) => ResolveValue(value, description)), prompt,
            AdmittedHttpClientRequestFactory.Create(http))
        {
            RefreshLock = McpOAuthRefreshLock.For(desk.Folder.Root, definition.Key, url),
            Challenge = challenges.GetValueOrDefault(definition.Key),
            ClientName = ClientName,
        };

    /// <summary>Starts signing in to server <paramref name="name"/> (a sign-in already running for it is cancelled). Returns once the
    /// authorization URL is known, or the sign-in ended (a stored refresh token can sign in without the browser).</summary>
    public async Task<McpSignInView> StartSignInAsync(string name, string? projectId, CancellationToken cancellationToken)
    {
        var definition = Find(name, projectId);
        if (definition.Entry is null) throw new DeskException("invalid", definition.Error ?? "The server's config is not valid.");
        if (!UsesOAuth(definition))
            throw new DeskException("invalid", $"The MCP server \"{name}\" doesn't sign in with OAuth (it isn't an HTTP server, it sends its own Authorization header, or it has an auth setting).");
        if (!definition.Enabled) throw new DeskException("conflict", $"The MCP server \"{name}\" is disabled.");
        if (!Trusted(definition)) throw new DeskException("conflict", $"The MCP server \"{name}\" is not trusted.");
        Uri url;
        try { url = ServerUrl(definition); }
        catch (Exception error) when (error is InvalidOperationException or UriFormatException) { throw new DeskException("invalid", error.Message); }
        SignInFlow flow;
        SignInFlow? previous;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            Prune();
            previous = signIns.Values.FirstOrDefault(other => other.Key == definition.Key && other.State == McpSignInStates.Pending);
            flow = new SignInFlow("si_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)), definition.Key, name, projectId);
            signIns[flow.Id] = flow;
        }
        if (previous is not null) await previous.Cancel.CancelAsync().ConfigureAwait(false);
        flow.Run = RunSignInAsync(flow, definition, url);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(TimeSpan.FromSeconds(30));
        try { await Task.WhenAny(flow.UrlKnown.Task, flow.Run).WaitAsync(wait.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { /* Still discovering: the app polls. */ }
        return flow.View();
    }

    private async Task RunSignInAsync(SignInFlow flow, McpDefinition definition, Uri url)
    {
        await Task.Yield();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, flow.Cancel.Token);
        lifetime.CancelAfter(SignInLifetime);
        var prompt = new McpSignInPrompt(
            authorization => { flow.SetUrl(authorization.AbsoluteUri); Signal(flow.Name, flow.ProjectId); },
            async token => await flow.Pasted.Task.WaitAsync(token).ConfigureAwait(false));
        string state;
        string? error = null;
        try
        {
            await McpSignIn.SignInAsync(SignInOptions(definition, url, Credentials.ForServer(definition.Key, url), prompt), lifetime.Token).ConfigureAwait(false);
            challenges.TryRemove(definition.Key, out _);
            state = McpSignInStates.Done;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            (state, error) = flow.Cancel.IsCancellationRequested || stop.IsCancellationRequested
                ? (McpSignInStates.Cancelled, null) : (McpSignInStates.Failed, "The sign-in timed out.");
        }
        catch (Exception failure)
        {
            (state, error) = (McpSignInStates.Failed, McpConnection.Describe(failure));
            desk.Log.LogInformation("Signing in to the MCP server {Name} failed: {Error}", flow.Name, error);
        }
        if (state == McpSignInStates.Done) await ReconnectAsync(flow.Name, flow.ProjectId).ConfigureAwait(false);
        flow.Finish(state, error);
        if (!stop.IsCancellationRequested) Signal(flow.Name, flow.ProjectId);
    }

    /// <summary>Restarts a server after its credentials changed; a server that doesn't connect reports why in its state.</summary>
    private async Task ReconnectAsync(string name, string? projectId)
    {
        try { await RestartAsync(name, projectId, stop.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is DeskException or OperationCanceledException or ObjectDisposedException)
        { desk.Log.LogDebug(error, "Reconnecting the MCP server {Name} failed.", name); }
    }

    /// <summary>A sign-in by its id.</summary>
    public McpSignInView SignInView(string id)
    {
        lock (gate) return Flow(id).View();
    }

    /// <summary>Answers a sign-in with the redirect URL from the browser's address bar.</summary>
    public async Task<McpSignInView> CompleteSignInAsync(string id, string? redirectUrl, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(redirectUrl)) throw new DeskException("invalid", "url is required: the full redirect URL from the browser's address bar.");
        SignInFlow flow;
        lock (gate) flow = Flow(id);
        if (flow.State != McpSignInStates.Pending) throw new DeskException("conflict", "The sign-in has ended.");
        flow.Pasted.TrySetResult(redirectUrl.Trim());
        try { await flow.Run.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is not OperationCanceledException) { /* The flow records it. */ }
        return flow.View();
    }

    /// <summary>Cancels a sign-in.</summary>
    public async Task CancelSignInAsync(string id)
    {
        SignInFlow flow;
        lock (gate) flow = Flow(id);
        await flow.Cancel.CancelAsync().ConfigureAwait(false);
        try { await flow.Run.ConfigureAwait(false); } catch (Exception) { /* The flow records it. */ }
    }

    /// <summary>Forgets server <paramref name="name"/>'s tokens and client registration and restarts it.</summary>
    public async Task<McpServerView> SignOutAsync(string name, string? projectId)
    {
        var definition = Find(name, projectId);
        if (!UsesOAuth(definition)) throw new DeskException("invalid", $"The MCP server \"{name}\" doesn't sign in with OAuth.");
        ForgetSignIn(definition);
        if (definition.Enabled && Trusted(definition)) await ReconnectAsync(name, projectId).ConfigureAwait(false);
        Signal(name, projectId);
        return View(Find(name, projectId));
    }

    /// <summary>Removes the stored credentials of a server and cancels its sign-ins.</summary>
    private void ForgetSignIn(McpDefinition definition)
    {
        challenges.TryRemove(definition.Key, out _);
        SignInFlow[] running;
        lock (gate) running = [.. signIns.Values.Where(flow => flow.Key == definition.Key && flow.State == McpSignInStates.Pending)];
        foreach (var flow in running) flow.Cancel.Cancel();
        if (!UsesOAuth(definition)) return;
        try { Credentials.Remove(definition.Key, ServerUrl(definition)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or UriFormatException)
        { desk.Log.LogWarning(error, "Removing the MCP sign-in of {Name} failed.", definition.Name); }
    }

    /// <summary>Waits for the sign-ins (the hub's stop token cancelled them).</summary>
    private async Task CloseSignInsAsync()
    {
        Task[] running;
        lock (gate) running = [.. signIns.Values.Select(flow => flow.Run)];
        try { await Task.WhenAll(running).ConfigureAwait(false); } catch (Exception) { /* Each flow records its outcome. */ }
    }

    private SignInFlow Flow(string id) =>
        signIns.TryGetValue(id, out var flow) ? flow : throw new DeskException("not_found", $"No sign-in \"{id}\".");

    private void Prune()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, flow) in signIns.ToList())
            if (flow.Finished is { } at && now - at > FinishedLifetime) signIns.Remove(id);
    }

    private sealed class SignInFlow(string id, string key, string name, string? projectId)
    {
        private readonly Lock gate = new();
        private string state = McpSignInStates.Pending;
        private string? url, error;

        public string Id { get; } = id;
        public string Key { get; } = key;
        public string Name { get; } = name;
        public string? ProjectId { get; } = projectId;
        public CancellationTokenSource Cancel { get; } = new();
        public TaskCompletionSource UrlKnown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string?> Pasted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Run { get; set; } = Task.CompletedTask;
        public DateTimeOffset? Finished { get; private set; }

        public string State
        {
            get { lock (gate) return state; }
        }

        public void SetUrl(string value)
        {
            lock (gate) url = value;
            UrlKnown.TrySetResult();
        }

        public void Finish(string finalState, string? finalError)
        {
            lock (gate)
            {
                state = finalState;
                error = finalError;
                Finished = DateTimeOffset.UtcNow;
            }
            UrlKnown.TrySetResult();
        }

        public McpSignInView View()
        {
            lock (gate) return new(Id, Name, ProjectId, state, state == McpSignInStates.Pending ? url : null, error);
        }
    }
}

/// <summary><c>mcp-auth.dat</c>: the CLI's credential document (<c>mcp-auth.json</c>'s shape), protected with DPAPI for the current
/// user. The host is the only writer (its data folder lock), so an in-process lock is enough.</summary>
internal sealed class McpProtectedCredentialBackend(string path) : IMcpOAuthCredentialBackend
{
    private static readonly byte[] Entropy = "PiSharp.Desktop.Mcp.OAuth.v1"u8.ToArray();
    private readonly Lock gate = new();

    public string FilePath => path;

    public T WithLock<T>(Func<string?, (T Result, string? Next)> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (!OperatingSystem.IsWindows()) throw new DeskException("unavailable", "MCP sign-ins need Windows (DPAPI).");
        lock (gate)
        {
            string? current = null;
            if (File.Exists(path))
            {
                try { current = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser)); }
                // Saved by another Windows user, or damaged: the servers sign in again.
                catch (CryptographicException) { current = null; }
            }
            var (result, next) = update(current);
            if (next is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temporary = path + ".tmp";
                File.WriteAllBytes(temporary, ProtectedData.Protect(Encoding.UTF8.GetBytes(next), Entropy, DataProtectionScope.CurrentUser));
                File.Move(temporary, path, overwrite: true);
            }
            return result;
        }
    }
}
