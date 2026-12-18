// Security review 2026-12-17 (M1): the hub and the Web Agent bind loopback, but on Windows loopback is shared by every account signed in to
// the computer (and by service identities), and HostGuard lets a request with no Origin header through, so any local account could drive
// either app: add a provider, set approvals to auto and run commands as this user, or send a device's stored token wherever it likes. Every
// request now carries this start's secret. LocalAccess makes a random token per start (32 bytes, compared by SHA-256 hash in constant time)
// and writes it with the app's address to the access file in the app's data folder, created readable by the current user only. Scripts and
// tests send it as "Authorization: Bearer <token>". A browser gets it as an HttpOnly, SameSite=Strict cookie through a launch link, as
// Jupyter does: once it listens, the app prints (and with --open opens) /?launch=<code>; the code works once and for a few minutes, and the
// app swaps it for the cookie and redirects to the same address without it. Whoever holds the token can ask for a new link
// (POST /api/access/launch-link with the bearer header; a cookie is not enough), so an expired link needs no restart. The token is never
// accepted in a URL, and a launch code is not the token: it is useless once used or expired.
using System.Buffers.Text;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace PiSharp.Web.Common;

/// <summary>This start's access token and its one-time launch codes (see the file's header). Registered by
/// <see cref="WebCommonExtensions.AddLocalAccess"/>; <see cref="LocalAccessMiddleware"/> checks requests with it.</summary>
public sealed class LocalAccess
{
    /// <summary>The query parameter of a launch link.</summary>
    public const string LaunchParameter = "launch";

    /// <summary>Where a holder of the token asks for a new launch link (POST, with the bearer header).</summary>
    public const string LaunchLinkPath = "/api/access/launch-link";

    /// <summary>The most launch codes waiting at once; the oldest goes first.</summary>
    public const int MaxLaunchCodes = 32;

    private readonly byte[] tokenHash;
    private readonly Dictionary<string, (DateTimeOffset Expires, long Order)> codes = new(StringComparer.Ordinal);
    private long issued;
    private readonly Lock gate = new();
    private readonly TimeProvider time;

    /// <summary>A new token for this start, with <paramref name="options"/>.</summary>
    public LocalAccess(IOptions<LocalAccessOptions> options, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options.Value;
        if (string.IsNullOrWhiteSpace(Options.AccessFile)) throw new ArgumentException("LocalAccessOptions.AccessFile must name the access file.", nameof(options));
        this.time = time ?? TimeProvider.System;
        Token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        tokenHash = Hash(Token);
    }

    /// <summary>The options.</summary>
    public LocalAccessOptions Options { get; }

    /// <summary>This start's token: the bearer value, and the value of the sign-in cookie.</summary>
    public string Token { get; }

    /// <summary>The address the launch links use (the first one the server bound), once the app listens.</summary>
    public string? Address { get; private set; }

    /// <summary>Whether the app stopped at start because it was bound beyond loopback (<see cref="LocalAccessOptions.LoopbackOnly"/>).
    /// An app's entry point turns this into exit code 2.</summary>
    public bool BindingRefused { get; internal set; }

    /// <summary>Whether <paramref name="candidate"/> is this start's token, compared in constant time.</summary>
    public bool IsToken(string? candidate) =>
        candidate is { Length: > 0 and <= 512 } && CryptographicOperations.FixedTimeEquals(Hash(candidate), tokenHash);

    /// <summary>The sign-in cookie's name for an app on <paramref name="port"/>.</summary>
    public string CookieName(int port) => $"{Options.CookiePrefix}-{port}";

    /// <summary>A new launch code, which works once until <c>ExpiresAt</c>.</summary>
    public (string Code, DateTimeOffset ExpiresAt) IssueLaunchCode()
    {
        var code = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var now = time.GetUtcNow();
        var expires = now + Options.LaunchLifetime;
        lock (gate)
        {
            Prune(now);
            while (codes.Count >= MaxLaunchCodes) codes.Remove(codes.MinBy(pair => pair.Value.Order).Key);
            codes[Convert.ToHexString(Hash(code))] = (expires, ++issued);
        }
        return (code, expires);
    }

    /// <summary>Uses <paramref name="code"/>: true once for a code this start issued that has not expired, false otherwise.</summary>
    public bool RedeemLaunchCode(string? code)
    {
        if (code is not { Length: > 0 and <= 128 }) return false;
        var key = Convert.ToHexString(Hash(code));
        var now = time.GetUtcNow();
        lock (gate)
        {
            var found = codes.Remove(key, out var entry);
            Prune(now);
            return found && entry.Expires > now;
        }
    }

    /// <summary>The launch link for <paramref name="code"/> at <paramref name="address"/> (default <see cref="Address"/>).</summary>
    public string LaunchUrl(string code, string? address = null) =>
        (address ?? Address ?? throw new InvalidOperationException("The app is not listening yet.")).TrimEnd('/') + "/?" + LaunchParameter + "=" + code;

    /// <summary>Writes the access file: <c>{app, url, urls, token, pid}</c>, readable by the current user only.</summary>
    public void Publish(IReadOnlyList<string> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        Address = addresses.FirstOrDefault();
        var json = new JsonObject
        {
            ["app"] = Options.AppName,
            ["url"] = Address,
            ["urls"] = new JsonArray([.. addresses.Select(address => (JsonNode?)JsonValue.Create(address))]),
            ["token"] = Token,
            ["pid"] = Environment.ProcessId,
        };
        UserOnlyFile.Write(Options.AccessFile, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Removes the access file if it still holds this start's token.</summary>
    public void Unpublish()
    {
        try
        {
            if (ReadToken(Options.AccessFile) is { } stored && IsToken(stored)) File.Delete(Options.AccessFile);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Best effort; the next start replaces it. */ }
    }

    /// <summary>The token in an access file, or null when there is none (or, with <paramref name="processId"/>, when another process wrote it).
    /// For clients on this computer: scripts and tests.</summary>
    public static string? ReadToken(string accessFile, int? processId = null)
    {
        try
        {
            if (!File.Exists(accessFile)) return null;
            string text;
            // Shared for delete too, so reading never blocks a new start from replacing the file.
            using (var stream = new FileStream(accessFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
                text = reader.ReadToEnd();
            if (JsonNode.Parse(text) is not JsonObject json) return null;
            if (processId is { } expected && !((json["pid"] as JsonValue)?.TryGetValue<int>(out var pid) == true && pid == expected)) return null;
            return (json["token"] as JsonValue)?.TryGetValue<string>(out var token) == true ? token : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>Opens <paramref name="url"/> (an http or https address) in the default browser: the shell on Windows, <c>open</c> on macOS,
    /// <c>xdg-open</c> elsewhere.</summary>
    /// <exception cref="ArgumentException"><paramref name="url"/> is not http or https.</exception>
    public static void OpenInBrowser(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
            throw new ArgumentException("Only an http or https address is opened.", nameof(url));
        ProcessStartInfo info;
        if (OperatingSystem.IsWindows()) info = new ProcessStartInfo(parsed.AbsoluteUri) { UseShellExecute = true };
        else
        {
            info = new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { UseShellExecute = false };
            info.ArgumentList.Add(parsed.AbsoluteUri);
        }
        using var process = Process.Start(info);
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var expired in codes.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToList()) codes.Remove(expired);
    }

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));
}

/// <summary>Writes a file only the current user can read: owner-only ACL on Windows, mode 0600 elsewhere, through a temporary file and a
/// rename so a reader never sees half of it.</summary>
internal static class UserOnlyFile
{
    public static void Write(string path, string text)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temporary = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = Create(temporary))
            {
                stream.Write(Encoding.UTF8.GetBytes(text));
                stream.Flush(flushToDisk: true);
            }
            // A reader that opened the old file without FileShare.Delete blocks the replace for a moment (Windows answers access denied),
            // so the rename is tried for up to two seconds before the start fails.
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temporary, full, overwrite: true);
                    break;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException && attempt < 40) { Thread.Sleep(50); }
            }
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Owner-only like the file itself; the next start tries again. */ }
        }
    }

    private static FileStream Create(string path)
    {
        if (OperatingSystem.IsWindows())
            return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, OwnerOnly());
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
    }

    /// <summary>Full control for the current user, nothing inherited, nobody else.</summary>
    [SupportedOSPlatform("windows")]
    internal static FileSecurity OwnerOnly()
    {
        var user = WindowsIdentity.GetCurrent().User!;
        var security = new FileSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }
}
