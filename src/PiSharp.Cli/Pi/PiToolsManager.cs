// Pi 06a466935536f8c9bcacb2d5efc0fc021be1bdff (MIT): packages/coding-agent/src/utils/tools-manager.ts (TOOLS, getToolPath,
// getLatestVersion, downloadTool, ensureTool) and packages/coding-agent/src/utils/management-http.ts (fetchWithRetry).
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;

namespace PiSharp.Cli.Pi;

internal sealed record PiToolStatus(string Type, string Message);

/// <summary>Source tools-manager.ts: fd and ripgrep from <c>&lt;agentDir&gt;/bin</c>, then PATH, else the pinned GitHub release asset
/// for this platform downloaded into the bin directory on first use (never with <c>PI_OFFLINE</c>, and only for x64 and arm64).
/// Security review 2026-12-17 (L14): upstream downloads whatever release is latest and runs it unchecked. PiSharp downloads only the
/// versions in <see cref="PinnedReleases"/> and refuses an archive whose SHA-256 differs from the one recorded there, before
/// anything is extracted.</summary>
internal sealed class PiToolsManager
{
    internal const int NetworkTimeoutMs = 10_000, DownloadTimeoutMs = 120_000;
    private static readonly HashSet<int> RetryableStatusCodes = [408, 425, 429, 500, 502, 503, 504];

    internal sealed record ToolConfig(string Name, string Repo, string BinaryName, string[] SystemBinaryNames, string TagPrefix,
        Func<string, string, string> AssetName);

    /// <summary>A release a tool is downloaded at, and the SHA-256 (lower-case hex) of its archive for one platform.</summary>
    internal sealed record ToolPin(string Version, string Sha256);

    /// <summary>
    /// The fd and ripgrep releases PiSharp downloads, by binary name and <see cref="ReleaseTarget"/>, with the SHA-256 GitHub
    /// records for each asset. fd stays at 10.3.0 on darwin/x64 as upstream pins it there. To move to a new release, read the
    /// digests from GitHub without downloading anything:
    /// <code>gh release view &lt;tag&gt; -R sharkdp/fd --json assets --jq '.assets[] | "\(.name) \(.digest)"'</code>
    /// (tag <c>v10.5.2</c> for fd, <c>16.0.0</c> for <c>BurntSushi/ripgrep</c>, which also publishes a <c>.sha256</c> per asset to
    /// cross-check), replace the version and every hash of that tool below, and run the CliParity <c>tools-manager.*</c> cases.
    /// Never take a hash from the downloaded archive itself.
    /// </summary>
    internal static readonly IReadOnlyDictionary<(string Tool, string Target), ToolPin> PinnedReleases = new Dictionary<(string, string), ToolPin>
    {
        // ripgrep 16.0.0 (2026-11-22)
        [("rg", "aarch64-apple-darwin.tar.gz")] = new("16.0.0", "5a145656d5067144001bfce6648767fd3254599aa736f1ffdb7fb907760b8ca1"),
        [("rg", "x86_64-apple-darwin.tar.gz")] = new("16.0.0", "aa9183b0e0bfac03c5818895ad18b75001c402d230063898abfe5a58cd413caa"),
        [("rg", "aarch64-unknown-linux-musl.tar.gz")] = new("16.0.0", "374f1886be881e8e8683d7107278f7af1b6017fda75eb97de71f5783f42b0110"),
        [("rg", "x86_64-unknown-linux-musl.tar.gz")] = new("16.0.0", "54268ab4643c00a290a29b0086066d64b3f56236dd805ec64629a86f9bd29fd0"),
        [("rg", "aarch64-pc-windows-msvc.zip")] = new("16.0.0", "3302ede09745d33ca2b287bf3c6434c54cb35c3b408a7d3a265939961add5a1a"),
        [("rg", "x86_64-pc-windows-msvc.zip")] = new("16.0.0", "f418ae83e63046a94a7b5f3a44bf3a169f66e689164856ecee02547131c73931"),
        // fd 10.5.2 (2026-11-07); darwin/x64 at 10.3.0 as upstream.
        [("fd", "aarch64-apple-darwin.tar.gz")] = new("10.5.2", "81bf98a16d3d7230e4a9123fcede243d71ea31a577113476ed43f1cdf4773162"),
        [("fd", "x86_64-apple-darwin.tar.gz")] = new("10.3.0", "50d30f13fe3d5914b14c4fff5abcbd4d0cdab4b855970a6956f4f006c17117a3"),
        [("fd", "aarch64-unknown-linux-musl.tar.gz")] = new("10.5.2", "63ea52cb31586e6d98efa2f06d73d542f16c7d0c4af0f07b579aaf9714cf907a"),
        [("fd", "x86_64-unknown-linux-musl.tar.gz")] = new("10.5.2", "7e2d07fa2b8807642aaec67b7e2972a9fbe4db26fcb340a7372392db42b26694"),
        [("fd", "aarch64-pc-windows-msvc.zip")] = new("10.5.2", "0ee570ad513e6e1909642dbd79bf7177cf3457652e912c27726582c0f49df86e"),
        [("fd", "x86_64-pc-windows-msvc.zip")] = new("10.5.2", "7edac75ef96b7e9a01ebb251a21ee86ea365a09adcfb865f1ec3346a906153b6"),
    };

    /// <summary>Source getReleaseTarget: the release asset suffix fd and ripgrep share. Only x64 and arm64 are mapped; other
    /// architectures (32-bit ARM, ia32, ...) have no download rather than an x86-64 binary that cannot run. Null when unsupported.</summary>
    internal static string? ReleaseTarget(string platform, string architecture)
    {
        var arch = architecture switch { "arm64" => "aarch64", "x64" => "x86_64", _ => null };
        if (arch is null) return null;
        return platform switch
        {
            "darwin" => $"{arch}-apple-darwin.tar.gz", "linux" => $"{arch}-unknown-linux-musl.tar.gz", "win32" => $"{arch}-pc-windows-msvc.zip",
            _ => null
        };
    }

    internal static readonly IReadOnlyDictionary<string, ToolConfig> Tools = new Dictionary<string, ToolConfig>(StringComparer.Ordinal)
    {
        ["fd"] = new("fd", "sharkdp/fd", "fd", ["fd", "fdfind"], "v", (version, target) => $"fd-v{version}-{target}"),
        ["rg"] = new("ripgrep", "BurntSushi/ripgrep", "rg", ["rg"], "", (version, target) => $"ripgrep-{version}-{target}")
    };

    private readonly string binDirectory;
    private readonly Func<string, string?> environment;
    private readonly Func<HttpMessageHandler> createHandler;
    private readonly string githubBase;
    private readonly SemaphoreSlim gate = new(1, 1);
    internal string Platform { get; init; } = OperatingSystem.IsWindows() ? "win32" : OperatingSystem.IsMacOS() ? "darwin" : OperatingSystem.IsLinux() ? "linux" : "unknown";
    /// <summary>The releases downloads are pinned to (<see cref="PinnedReleases"/>; a fake release server's archives in tests).</summary>
    internal IReadOnlyDictionary<(string Tool, string Target), ToolPin> Pins { get; init; }
    /// <summary>Node <c>arch()</c> names (<c>x64</c>, <c>arm64</c>, <c>ia32</c>, <c>arm</c>, ...) for the OS architecture.</summary>
    internal string Architecture { get; init; } = RuntimeInformation.OSArchitecture switch
    {
        System.Runtime.InteropServices.Architecture.Arm64 => "arm64", System.Runtime.InteropServices.Architecture.X64 => "x64",
        System.Runtime.InteropServices.Architecture.X86 => "ia32",
        System.Runtime.InteropServices.Architecture.Arm or System.Runtime.InteropServices.Architecture.Armv6 => "arm",
        System.Runtime.InteropServices.Architecture.LoongArch64 => "loong64", System.Runtime.InteropServices.Architecture.Ppc64le => "ppc64",
        var other => other.ToString().ToLowerInvariant()
    };

    /// <param name="createHandler">The HTTP handler downloads use (a fake release server in tests); redirects are handled here.</param>
    internal PiToolsManager(string binDirectory, Func<string, string?> environment, Func<HttpMessageHandler>? createHandler = null, string githubBase = "https://github.com",
        IReadOnlyDictionary<(string Tool, string Target), ToolPin>? pins = null)
    {
        this.binDirectory = binDirectory; this.environment = environment;
        this.createHandler = createHandler ?? (() => new SocketsHttpHandler { AllowAutoRedirect = false });
        this.githubBase = githubBase.TrimEnd('/');
        Pins = pins ?? PinnedReleases;
    }

    private HttpClient? client;
    /// <summary>One client per manager (redirects are followed by <see cref="SendAsync"/>, which also owns the timeouts).</summary>
    private HttpClient Client => client ??= new HttpClient(createHandler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };

    private string Extension => Platform == "win32" ? ".exe" : "";

    /// <summary>Source getToolPath: the bin directory's copy, else the first system name found on PATH (absolute here, since
    /// PiSharp launches executables by path), else null.</summary>
    internal string? GetToolPath(string tool)
    {
        if (!Tools.TryGetValue(tool, out var config)) return null;
        var local = Path.Join(binDirectory, config.BinaryName + Extension);
        if (File.Exists(local)) return local;
        var host = PiSharp.Tools.Processes.ShellHost.Current with { GetEnvironmentVariable = environment };
        foreach (var name in config.SystemBinaryNames)
            if (PiSharp.Tools.Processes.ShellDiscovery.FindExecutableOnPath(name + Extension, host) is { } onPath) return onPath;
        return null;
    }

    /// <summary>Source ensureTool: an existing path, else (unless offline) the downloaded one; status messages as upstream.</summary>
    internal async Task<string?> EnsureToolAsync(string tool, Action<PiToolStatus>? onStatus, CancellationToken cancellationToken)
    {
        if (GetToolPath(tool) is { } existing) return existing;
        if (!Tools.TryGetValue(tool, out var config)) return null;
        if (PiCommand.IsTruthyEnvFlag(environment("PI_OFFLINE")))
        {
            onStatus?.Invoke(new("warning", $"{config.Name} not found. Offline mode enabled, skipping download."));
            return null;
        }
        // Prebuilt downloads exist only for the targets ReleaseTarget maps.
        if (ReleaseTarget(Platform, Architecture) is null)
        {
            onStatus?.Invoke(new("warning", $"{config.Name} not found. Automatic download is not supported on {Platform}/{Architecture}. " +
                $"Install {config.Name} with your system package manager."));
            return null;
        }
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (GetToolPath(tool) is { } raced) return raced;
            onStatus?.Invoke(new("info", $"{config.Name} not found. Downloading..."));
            try
            {
                var path = await DownloadToolAsync(config, cancellationToken).ConfigureAwait(false);
                onStatus?.Invoke(new("info", $"{config.Name} installed to {path}"));
                return path;
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                var messages = new List<string>();
                for (Exception? current = error; current is not null && messages.Count < 5; current = current.InnerException)
                    if (!messages.Contains(current.Message)) messages.Add(current.Message);
                onStatus?.Invoke(new("warning", $"Failed to download {config.Name}: {string.Join(": ", messages)}"));
                return null;
            }
        }
        finally { gate.Release(); }
    }

    /// <summary>Source downloadTool: the platform asset into the bin directory, extracted in a unique temporary directory, the binary
    /// moved into place (made executable off Windows), the archive and extraction directory removed. The version is the pinned one
    /// (not upstream's getLatestVersion), and the archive must hash to the pinned SHA-256 before it is opened (L14).</summary>
    private async Task<string> DownloadToolAsync(ToolConfig config, CancellationToken cancellationToken)
    {
        var target = ReleaseTarget(Platform, Architecture) ?? throw new IOException($"Unsupported platform: {Platform}/{Architecture}");
        if (!Pins.TryGetValue((config.BinaryName, target), out var pin)) throw new IOException($"No pinned {config.Name} release for {target}");
        var version = pin.Version;
        var assetName = config.AssetName(version, target);
        Directory.CreateDirectory(binDirectory);
        var url = $"{githubBase}/{config.Repo}/releases/download/{config.TagPrefix}{version}/{assetName}";
        var archive = Path.Join(binDirectory, assetName);
        var binaryPath = Path.Join(binDirectory, config.BinaryName + Extension);
        string? extractDir = null;
        try
        {
            using (var response = await SendAsync(url, DownloadTimeoutMs, followRedirects: true, cancellationToken).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) throw new IOException($"Download failed with HTTP {(int)response.StatusCode}: {url}");
                await using var file = new FileStream(archive, FileMode.Create, FileAccess.Write, FileShare.None);
                await response.Content.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
            }
            string actual;
            await using (var downloaded = File.OpenRead(archive))
                actual = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(downloaded, cancellationToken).ConfigureAwait(false));
            if (!string.Equals(actual, pin.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"{assetName} has SHA-256 {actual}, not the pinned {pin.Sha256.ToLowerInvariant()}; the download was discarded");
            extractDir = Path.Join(binDirectory, $"extract_tmp_{config.BinaryName}_{Environment.ProcessId}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Guid.NewGuid().ToString("N")[..8]}");
            Directory.CreateDirectory(extractDir);
            if (assetName.EndsWith(".tar.gz", StringComparison.Ordinal))
            {
                try
                {
                    await using var source = File.OpenRead(archive);
                    await using var gzip = new GZipStream(source, CompressionMode.Decompress);
                    await TarFile.ExtractToDirectoryAsync(gzip, extractDir, overwriteFiles: true, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
                { throw new IOException($"Failed to extract {assetName}: {error.Message}", error); }
            }
            else if (assetName.EndsWith(".zip", StringComparison.Ordinal))
            {
                try { ZipFile.ExtractToDirectory(archive, extractDir, overwriteFiles: true); }
                catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
                { throw new IOException($"Failed to extract {assetName}: {error.Message}", error); }
            }
            else throw new IOException($"Unsupported archive format: {assetName}");
            var binaryFileName = config.BinaryName + Extension;
            var nested = Path.Join(extractDir, assetName.EndsWith(".tar.gz", StringComparison.Ordinal) ? assetName[..^7] : assetName[..^4]);
            var extracted = new[] { Path.Join(nested, binaryFileName), Path.Join(extractDir, binaryFileName) }.FirstOrDefault(File.Exists) ??
                Directory.EnumerateFiles(extractDir, binaryFileName, SearchOption.AllDirectories).FirstOrDefault() ??
                throw new IOException($"Binary not found in archive: expected {binaryFileName} under {extractDir}");
            File.Move(extracted, binaryPath, overwrite: true);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(binaryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        finally
        {
            try { File.Delete(archive); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (extractDir is not null)
                try { Directory.Delete(extractDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return binaryPath;
    }

    /// <summary>Source fetchWithRetry with its defaults: two retries after the first attempt for transport failures and the
    /// retryable statuses, within one overall timeout. Redirects are followed here when asked (GitHub asset downloads redirect).</summary>
    /// <summary>Pi 1.12.0 tools-manager.ts: GitHub downloads get pi's version and platform, not the client token only pi.dev requests carry.</summary>
    internal static string ToolsUserAgent { get; } = PiSharp.AI.ClientIdentities.FormatUserAgent(new()
    {
        UserAgent = PiSharp.AI.ClientUserAgent.Detailed,
        Version = PiSharp.AI.ClientIdentities.PiVersion,
        Client = "",
    });

    private async Task<HttpResponseMessage> SendAsync(string url, int timeoutMs, bool followRedirects, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutMs);
        var client = Client;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var target = new Uri(url);
                for (var hops = 0; ; hops++)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, target);
                    request.Headers.TryAddWithoutValidation("User-Agent", ToolsUserAgent);
                    var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    var status = (int)response.StatusCode;
                    if (followRedirects && status is >= 300 and < 400 && response.Headers.Location is { } next && hops < 10)
                    { target = new Uri(target, next); response.Dispose(); continue; }
                    if (RetryableStatusCodes.Contains(status) && attempt < 2) { response.Dispose(); break; }
                    return response;
                }
            }
            catch (Exception error) when (error is HttpRequestException or IOException && attempt < 2 && !timeout.IsCancellationRequested) { }
        }
    }
}
