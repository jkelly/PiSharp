// Pi f9a26365568127461c47a07a37dcb42c140a3ac5 (MIT): packages/coding-agent/src/modes/interactive/session-share.ts (UI-free), with
// src/config.ts (getShareViewerUrl), core/radius.ts and packages/ai/src/providers/radius-config.ts (DEFAULT_RADIUS_GATEWAY),
// cli/auth-command.ts (getAuthCredential) and packages/tui/src/terminal-image.ts (hyperlink).
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace PiSharp.CodingAgent.Export;

/// <summary>A resolved provider auth (AuthResult.auth): an API key or request headers.</summary>
public sealed record ShareProviderAuth(string? ApiKey, IReadOnlyDictionary<string, string?>? Headers = null);

/// <summary>The model runtime's Radius view: whether the provider is registered and its auth with a minimum OAuth validity.</summary>
public interface IRadiusShareAuthentication
{
    /// <summary>modelRuntime.getProvider("radius") is defined.</summary>
    bool HasProvider { get; }
    /// <summary>modelRuntime.getAuth("radius", { minOAuthValidityMs }); null when there is no auth. Failures propagate.</summary>
    ValueTask<ShareProviderAuth?> GetAuthAsync(long minimumOAuthValidityMilliseconds, CancellationToken cancellationToken);
}

/// <summary>A finished child process (spawnSync/spawn): a null exit code means it did not run (e.g. ENOENT).</summary>
public sealed record ShareProcessResult(int? ExitCode, string Stdout, string Stderr);

/// <summary>Runs <c>gh</c>. Cancellation kills the process (loader abort). Exceptions mean the spawn itself threw.</summary>
public interface IShareProcessRunner
{
    Task<ShareProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken);
}

/// <summary>The session being shared (AgentSession): its session manager view, agent state and HTML export.</summary>
public sealed record SessionShareSession(Func<SessionExportSource> Source, Func<SessionExportAgentState> State,
    Func<string, CancellationToken, Task> ExportToHtmlAsync, IRadiusShareAuthentication? Radius = null)
{
    /// <summary>Pi 1.5.0 sessionShareDestination: <c>auto</c> uses Radius when signed in and otherwise a GitHub gist, <c>gist</c> always
    /// uses a gist, and <c>radius</c> fails when Radius is not signed in. Any other value reads as <c>auto</c>.</summary>
    [Experimental("PISHARP_EXTUI001")]
    public string Destination { get; init; } = "auto";
}

/// <summary>
/// The /share command's UI seam (SessionShareContext without TUI): status and error lines, and the bordered loader that
/// <see cref="ShowLoader"/> opens and <see cref="RestoreEditor"/> closes. Aborting the loader is the cancellation token.
/// </summary>
public sealed record SessionShareUi(Action<string> ShowStatus, Action<string> ShowError, Action<string>? ShowLoader = null, Action? RestoreEditor = null);

/// <summary>shareSession: upload the branch to Radius when signed in, otherwise a private GitHub gist of the HTML export.</summary>
public sealed class SessionShare
{
    /// <summary>radius-config.ts DEFAULT_RADIUS_GATEWAY (share uses it directly; PI_RADIUS_GATEWAY is not consulted).</summary>
    public const string DefaultRadiusGateway = "https://radius.pi.dev";
    public const string RadiusProviderId = "radius";
    /// <summary>config.ts DEFAULT_SHARE_VIEWER_URL.</summary>
    public const string DefaultShareViewerUrl = "https://pi.dev/session/";
    public const long RadiusMinimumOAuthValidityMilliseconds = 5 * 60_000;

    public IShareProcessRunner Processes { get; init; } = new SystemShareProcessRunner();
    public HttpMessageInvoker? Http { get; init; }
    public Func<string, string?> Environment { get; init; } = System.Environment.GetEnvironmentVariable;
    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;
    /// <summary>os.tmpdir().</summary>
    public string TempRoot { get; init; } = Path.GetTempPath();
    /// <summary>crypto.randomUUID().</summary>
    public Func<string> RandomUuid { get; init; } = () => Guid.NewGuid().ToString("D");
    /// <summary>pi-tui hyperlink(text, url): an OSC 8 link.</summary>
    public Func<string, string, string> Hyperlink { get; init; } = (text, url) => $"\x1b]8;;{url}\x1b\\{text}\x1b]8;;\x1b\\";
    /// <summary>The temp directory of the last share, for diagnostics; removed when the share settles.</summary>
    public string? LastTempDirectory { get; private set; }

    /// <summary>getShareViewerUrl(gistId).</summary>
    public string GetShareViewerUrl(string gistId)
    {
        var configured = Environment("PI_SHARE_VIEWER_URL");
        return (string.IsNullOrEmpty(configured) ? DefaultShareViewerUrl : configured) + "#" + gistId;
    }

    /// <summary>createShareTrailingEntries: a <c>pi.share</c> custom entry with the system prompt and tool schemas.</summary>
    public IReadOnlyList<object?> CreateShareTrailingEntries(SessionExportAgentState state, string? parentId, string timestamp)
    {
        ArgumentNullException.ThrowIfNull(state);
        var data = new JsObject().Set("systemPrompt", state.SystemPrompt ?? (object)Js.Undefined)
            .Set("tools", (state.Tools ?? []).Select(tool => (object?)new JsObject().Set("name", tool.Name).Set("description", tool.Description)
                .Set("parameters", tool.Parameters)).ToList());
        return [new JsObject().Set("type", "custom").Set("customType", "pi.share").Set("id", RandomUuid()[..8]).Set("parentId", parentId)
            .Set("timestamp", timestamp).Set("data", data)];
    }

    /// <summary>exportSessionForShare: the branch plus the pi.share entry as JSONL.</summary>
    public void ExportSessionForShare(string filePath, SessionShareSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var state = session.State();
        SessionJsonlExport.ExportSessionToJsonl(session.Source(), filePath, (parentId, timestamp) => CreateShareTrailingEntries(state, parentId, timestamp), Clock);
    }

    /// <summary>getAuthCredential: the API key, else the token of an <c>Authorization: Bearer</c> header.</summary>
    public static string? GetAuthCredential(ShareProviderAuth? auth)
    {
        if (!string.IsNullOrEmpty(auth?.ApiKey)) return auth.ApiKey;
        var authorization = auth?.Headers?.FirstOrDefault(pair => pair.Key.ToLowerInvariant() == "authorization").Value;
        if (authorization is null) return null;
        var match = Regex.Match(authorization, @"^Bearer\s+(.+)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success && !match.Groups[1].Value.Contains('\n') && !match.Groups[1].Value.Contains('\r') ? match.Groups[1].Value : null;
    }

    /// <summary>mkdtempSync(pi-share-). Security review 2026-12-17 (L11): on Unix the folder is created 0700, and a name that already
    /// exists (a folder or link someone else made in a shared temp folder) is never reused, so other local users cannot read the
    /// export before it is uploaded. On Windows the per-user temp folder's ACL applies.</summary>
    private string MakeTempDirectory()
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        for (var attempt = 0; ; attempt++)
        {
            var suffix = string.Concat(Enumerable.Range(0, 6).Select(_ => alphabet[System.Security.Cryptography.RandomNumberGenerator.GetInt32(alphabet.Length)]));
            var path = Path.Combine(TempRoot, "pi-share-" + suffix);
            if (Path.Exists(path) || new FileInfo(path).LinkTarget is not null)
            {
                if (attempt < 100) continue;
                throw new IOException("Could not create a private temporary folder for the share.");
            }
            if (OperatingSystem.IsWindows()) { Directory.CreateDirectory(path); return path; }
            Directory.CreateDirectory(path, owner);
            // A folder or link that appeared between the check and the creation is refused; chmod fails on a folder of another user.
            if (new DirectoryInfo(path).LinkTarget is not null) throw new IOException("The share's temporary folder is a link.");
            File.SetUnixFileMode(path, owner);
            return path;
        }
    }

    // Security review 2026-12-17 (L11): the key shapes of AiTelemetry's KeyShape (PiSharp.AI, private there) plus PEM private keys.
    // NonBacktracking keeps the scan linear over large sessions.
    private static readonly Regex KeyShape = new(@"\b(?:sk-[A-Za-z0-9_\-]{16,}|AIza[0-9A-Za-z_\-]{30,}|(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|xox[abprs]-[A-Za-z0-9\-]{10,}|(?:AKIA|ASIA)[0-9A-Z]{16}|ya29\.[0-9A-Za-z_\-]{10,}|eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}|(?:hf|gsk)_[A-Za-z0-9]{20,}|(?:xai|pplx)-[A-Za-z0-9]{20,}|glpat-[A-Za-z0-9_\-]{20,}|npm_[A-Za-z0-9]{36}|(?:sk|rk)_live_[A-Za-z0-9]{16,})|-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>The text with every key-shaped string replaced by <c>[REDACTED]</c> (security review 2026-12-17, L11).</summary>
    internal static string RedactKeyShapes(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return KeyShape.IsMatch(text) ? KeyShape.Replace(text, "[REDACTED]") : text;
    }

    /// <summary>A parsed JSON value with <see cref="RedactKeyShapes"/> applied to every string; <paramref name="changed"/> says whether
    /// any string was redacted. Object keys are kept.</summary>
    private static object? RedactJson(object? value, ref bool changed)
    {
        switch (value)
        {
            case string text:
                var redacted = RedactKeyShapes(text);
                if (!ReferenceEquals(redacted, text)) changed = true;
                return redacted;
            case JsObject obj:
                foreach (var key in obj.Keys.ToList()) obj[key] = RedactJson(obj[key], ref changed);
                return obj;
            case List<object?> list:
                for (var index = 0; index < list.Count; index++) list[index] = RedactJson(list[index], ref changed);
                return list;
            default: return value;
        }
    }

    /// <summary>One JSON text redacted; text that does not parse is redacted as text.</summary>
    private static string RedactJsonText(string json)
    {
        object? parsed;
        try { parsed = Js.ParseJson(json); }
        catch (FormatException) { return RedactKeyShapes(json); }
        var changed = false;
        var redacted = RedactJson(parsed, ref changed);
        return changed ? Js.Stringify(redacted) : json;
    }

    /// <summary>Redacts the share JSONL in place, line by line, before it is uploaded.</summary>
    internal static void RedactJsonlFile(string path)
    {
        var original = File.ReadAllText(path);
        var lines = original.Split('\n');
        for (var index = 0; index < lines.Length; index++) if (lines[index].Length > 0) lines[index] = RedactJsonText(lines[index]);
        var text = string.Join('\n', lines);
        if (!string.Equals(text, original, StringComparison.Ordinal)) File.WriteAllText(path, text, new UTF8Encoding(false));
    }

    /// <summary>Redacts the share HTML in place before it is uploaded. The export template carries the session only as base64 JSON in
    /// its <c>session-data</c> script, so that is decoded, redacted and encoded again and the template around it is kept; a page
    /// without that script is redacted as text. Session data that does not decode stops the share.</summary>
    internal static void RedactHtmlFile(string path)
    {
        const string marker = "<script id=\"session-data\" type=\"application/json\">";
        var original = File.ReadAllText(path);
        var start = original.IndexOf(marker, StringComparison.Ordinal);
        var end = start < 0 ? -1 : original.IndexOf("</script>", start + marker.Length, StringComparison.Ordinal);
        string html;
        if (end < 0) html = RedactKeyShapes(original);
        else
        {
            var encoded = original[(start + marker.Length)..end];
            string json;
            try { json = Encoding.UTF8.GetString(Convert.FromBase64String(encoded)); }
            catch (FormatException) { throw new InvalidDataException("The exported session data could not be checked for secrets."); }
            var redacted = RedactJsonText(json);
            html = ReferenceEquals(redacted, json) ? original
                : original[..(start + marker.Length)] + Convert.ToBase64String(Encoding.UTF8.GetBytes(redacted)) + original[end..];
        }
        if (!ReferenceEquals(html, original)) File.WriteAllText(path, html, new UTF8Encoding(false));
    }

    /// <summary>shareSession. Cancelling <paramref name="abort"/> while a loader is open is the loader's abort (Esc).</summary>
    public async Task ShareSessionAsync(SessionShareSession session, SessionShareUi ui, CancellationToken abort = default)
    {
        ArgumentNullException.ThrowIfNull(session); ArgumentNullException.ThrowIfNull(ui);
        string tempDir;
        try { tempDir = MakeTempDirectory(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { ui.ShowError("Failed to export session: " + error.Message); return; }
        LastTempDirectory = tempDir;
        var jsonlFile = Path.Combine(tempDir, "session.jsonl"); var htmlFile = Path.Combine(tempDir, "session.html");
        try
        {
            // Security review 2026-12-17 (L11): key-shaped strings (API keys, tokens, private keys) are redacted before any upload.
            try { ExportSessionForShare(jsonlFile, session); RedactJsonlFile(jsonlFile); }
            catch (Exception error) { ui.ShowError("Failed to export session: " + error.Message); return; }
            var destination = session.Destination is "gist" or "radius" ? session.Destination : "auto";
            if (destination != "gist")
            {
                if (await TryShareViaRadiusAsync(jsonlFile, session, ui, abort).ConfigureAwait(false)) return;
                if (destination == "radius") { ui.ShowError("Radius authentication is not configured. Run '/login radius' first."); return; }
            }
            try
            {
                var auth = await Processes.RunAsync("gh", ["auth", "status"], CancellationToken.None).ConfigureAwait(false);
                if (auth.ExitCode != 0) { ui.ShowError("GitHub CLI is not logged in. Run 'gh auth login' first."); return; }
            }
            catch { ui.ShowError("GitHub CLI (gh) is not installed. Install it from https://cli.github.com/"); return; }
            try { await session.ExportToHtmlAsync(htmlFile, CancellationToken.None).ConfigureAwait(false); RedactHtmlFile(htmlFile); }
            catch (Exception error) { ui.ShowError("Failed to export session: " + error.Message); return; }
            await ShareViaGistAsync(htmlFile, ui, abort).ConfigureAwait(false);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    /// <summary>A loader whose abort restores the editor and reports "Share cancelled" once, until it is restored normally.</summary>
    private sealed class Loader : IDisposable
    {
        private readonly SessionShareUi ui; private readonly CancellationToken abort; private CancellationTokenRegistration registration; private int restored;
        public Loader(SessionShareUi ui, string message, CancellationToken abort)
        {
            this.ui = ui; this.abort = abort; ui.ShowLoader?.Invoke(message);
            registration = abort.Register(Aborted);
        }
        private void Aborted() { if (Restore()) ui.ShowStatus("Share cancelled"); }
        public bool Restore() { if (Interlocked.Exchange(ref restored, 1) != 0) return false; ui.RestoreEditor?.Invoke(); return true; }
        // The abort handler runs exactly once even when the aborted operation settles before the token callback is reached.
        public void Dispose() { registration.Dispose(); if (abort.IsCancellationRequested) Aborted(); }
    }

    private async Task<bool> TryShareViaRadiusAsync(string tmpFile, SessionShareSession session, SessionShareUi ui, CancellationToken abort)
    {
        if (session.Radius is not { HasProvider: true } radius) return false;
        var token = GetAuthCredential(await radius.GetAuthAsync(RadiusMinimumOAuthValidityMilliseconds, CancellationToken.None).ConfigureAwait(false));
        if (string.IsNullOrEmpty(token)) return false;
        using var loader = new Loader(ui, "Uploading to Radius...", abort);
        try
        {
            var body = await File.ReadAllBytesAsync(tmpFile, CancellationToken.None).ConfigureAwait(false);
            var url = new Uri(new Uri(DefaultRadiusGateway), "/v1/artifacts?visibility=organization&title=Pi+session");
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/x-ndjson");
            request.Content.Headers.ContentLength = body.Length;
            using var owned = Http is null ? new HttpClient() : null;
            using var response = await (Http ?? owned!).SendAsync(request, abort).ConfigureAwait(false);
            if (abort.IsCancellationRequested) return true;
            object? json;
            try
            {
                var text = await response.Content.ReadAsStringAsync(abort).ConfigureAwait(false);
                json = Js.ParseJson(text.StartsWith((char)0xFEFF) ? text[1..] : text);
            }
            catch (Exception) when (!abort.IsCancellationRequested) { json = null; }
            if (abort.IsCancellationRequested) return true;
            loader.Restore();
            var obj = json as JsObject;
            var artifact = obj is null ? Js.Undefined : obj["artifact"];
            if (!response.IsSuccessStatusCode || !Js.Truthy(artifact))
            {
                var error = obj is null ? Js.Undefined : obj["error"];
                var statusText = response.ReasonPhrase ?? "";
                ui.ShowError("Failed to upload Radius artifact: " + (Js.Truthy(error) ? Js.ToJsString(error) :
                    statusText.Length > 0 ? statusText : ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture)));
                return true;
            }
            var shareUrl = Js.ToJsString(artifact is JsObject value ? value["canonical_url"] : Js.Undefined);
            ui.ShowStatus("Share URL: " + Hyperlink(shareUrl, shareUrl));
            return true;
        }
        catch (Exception error)
        {
            if (!abort.IsCancellationRequested)
            {
                loader.Restore();
                ui.ShowError("Failed to upload Radius artifact: " + error.Message);
            }
            return true;
        }
    }

    private async Task ShareViaGistAsync(string tmpFile, SessionShareUi ui, CancellationToken abort)
    {
        using var loader = new Loader(ui, "Creating gist...", abort);
        try
        {
            var result = await Processes.RunAsync("gh", ["gist", "create", "--public=false", tmpFile], abort).ConfigureAwait(false);
            if (abort.IsCancellationRequested) return;
            loader.Restore();
            if (result.ExitCode != 0)
            {
                var stderr = Js.Trim(result.Stderr);
                ui.ShowError("Failed to create gist: " + (stderr.Length > 0 ? stderr : "Unknown error"));
                return;
            }
            var gistUrl = Js.Trim(result.Stdout);
            var gistId = gistUrl.Split('/')[^1];
            if (gistId.Length == 0) { ui.ShowError("Failed to parse gist ID from gh output"); return; }
            var previewUrl = GetShareViewerUrl(gistId);
            ui.ShowStatus($"Share URL: {Hyperlink(previewUrl, previewUrl)}\nGist: {Hyperlink(gistUrl, gistUrl)}");
        }
        catch (Exception error)
        {
            if (!abort.IsCancellationRequested)
            {
                loader.Restore();
                ui.ShowError("Failed to create gist: " + error.Message);
            }
        }
    }

}

/// <summary>spawn/spawnSync of a program on PATH without a shell. A program that cannot start yields a null exit code, as spawnSync's
/// status does for ENOENT, with the start error as its stderr; cancellation kills the process tree.</summary>
public sealed class SystemShareProcessRunner : IShareProcessRunner
{
    public async Task<ShareProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        Process process;
        // Security review 2026-12-17 (H2): gh from PATH (as Node's spawn finds it), never a gh.exe in the current (project) folder.
        try { start.FileName = PiSharp.Internal.ExecutablePath.Require(fileName); process = Process.Start(start) ?? throw new Win32Exception(2); }
        // Pi faac585884ae2c013a6b1400f3e9e77f10b34bac session-share.ts shareViaGist: a failed spawn reports its error as the output
        // (stderr || error.message) with a null exit code; it never escapes as an unhandled error.
        catch (Win32Exception error) { return new(null, "", error.Message); }
        using (process)
        {
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using (cancellationToken.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } }))
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            return new(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
        }
    }
}
