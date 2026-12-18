using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using PiSharp.Cli.Pi;

// utils/tools-manager.ts (getToolPath, ensureTool, getLatestVersion, downloadTool, fetchWithRetry) against a fake GitHub release server,
// and core/tools/grep.ts / core/tools/find.ts through the Pi entry (the binary is ensured on first use).
internal static partial class Program
{
    /// <summary>A fake github.com: routes by absolute URL (each route answers in turn, the last one repeats), 404 otherwise.</summary>
    private sealed class Releases : HttpMessageHandler
    {
        public List<string> Seen { get; } = [];
        public Dictionary<string, Queue<Func<HttpResponseMessage>>> Routes { get; } = new(StringComparer.Ordinal);
        public Releases Route(string url, params Func<HttpResponseMessage>[] answers) { Routes[url] = new(answers); return this; }
        public Releases Latest(string repo, string tag) => Route($"https://gh.test/{repo}/releases/latest",
            () => Redirect($"https://gh.test/{repo}/releases/tag/{tag}"));
        public Releases Asset(string repo, string tag, string asset, byte[] archive) =>
            Route($"https://gh.test/{repo}/releases/download/{tag}/{asset}", () => Redirect($"https://objects.test/{asset}"))
            .Route($"https://objects.test/{asset}", () => new(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) });
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            lock (Seen) Seen.Add(url);
            if (!Routes.TryGetValue(url, out var answers)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(answers.Count > 1 ? answers.Dequeue()() : answers.Peek()());
        }
        public static HttpResponseMessage Redirect(string location)
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri(location);
            return response;
        }
    }

    private static byte[] Zip(string entry, byte[] content)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var stream = zip.CreateEntry(entry).Open();
            stream.Write(content);
        }
        return buffer.ToArray();
    }

    private static byte[] TarGz(string entry, byte[] content)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, entry[..entry.LastIndexOf('/')] + "/"));
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, entry)
            { DataStream = new MemoryStream(content), Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
        }
        return buffer.ToArray();
    }

    private static string ExecutableSuffix => OperatingSystem.IsWindows() ? ".exe" : "";

    /// <summary>The first executable called <paramref name="name"/> on this process's PATH.</summary>
    private static string? OnProcessPath(string name) => (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(directory => Path.Combine(directory.Trim('"'), name + ExecutableSuffix))
        .FirstOrDefault(File.Exists);

    private static void MakeExecutable(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Pins for a fake release server: each archive pinned at its version with its own SHA-256.</summary>
    private static Dictionary<(string Tool, string Target), PiToolsManager.ToolPin> Pins(params (string Tool, string Target, string Version, byte[] Archive)[] pins) =>
        pins.ToDictionary(pin => (pin.Tool, pin.Target), pin => new PiToolsManager.ToolPin(pin.Version, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(pin.Archive))));

    private static IEnumerable<(string, Func<Task>)> ToolsManagerCases() =>
    [
        // Security review 2026-12-17 (L14): the version is the pinned one (no releases/latest lookup) and the archive matches its SHA-256.
        ("tools-manager.download-resolves-latest-follows-redirects-retries-and-extracts-into-bin", async () =>
        {
            using var sandbox = new Sandbox("tools-download");
            var bin = Path.Combine(sandbox.AgentDir, "bin");
            var statuses = new List<string>();
            void Status(PiToolStatus status) => statuses.Add(status.Type + ":" + status.Message);
            // ripgrep on linux/x64: the tag has no prefix; the first asset attempt is a retryable 503.
            var rgArchive = TarGz("ripgrep-14.1.1-x86_64-unknown-linux-musl/rg", "RG-LINUX"u8.ToArray());
            var releases = new Releases()
                .Route("https://gh.test/BurntSushi/ripgrep/releases/download/14.1.1/ripgrep-14.1.1-x86_64-unknown-linux-musl.tar.gz",
                    () => new(HttpStatusCode.ServiceUnavailable), () => Releases.Redirect("https://objects.test/rg.tar.gz"))
                .Route("https://objects.test/rg.tar.gz", () => new(HttpStatusCode.OK) { Content = new ByteArrayContent(rgArchive) });
            var linux = new PiToolsManager(bin, _ => null, () => releases, "https://gh.test", Pins(("rg", "x86_64-unknown-linux-musl.tar.gz", "14.1.1", rgArchive)))
            { Platform = "linux", Architecture = "x64" };
            var rg = await linux.EnsureToolAsync("rg", Status, CancellationToken.None);
            Equal(Path.Join(bin, "rg"), rg, "binary path");
            Equal("RG-LINUX", File.ReadAllText(rg!), "extracted binary");
            Names(["https://gh.test/BurntSushi/ripgrep/releases/download/14.1.1/ripgrep-14.1.1-x86_64-unknown-linux-musl.tar.gz",
                "https://gh.test/BurntSushi/ripgrep/releases/download/14.1.1/ripgrep-14.1.1-x86_64-unknown-linux-musl.tar.gz",
                "https://objects.test/rg.tar.gz"], releases.Seen, "requests");
            Names(["info:ripgrep not found. Downloading...", "info:ripgrep installed to " + Path.Join(bin, "rg")], statuses, "status messages");
            Names(["rg"], Directory.EnumerateFileSystemEntries(bin).Select(Path.GetFileName)!, "archive and extraction directory removed");
            if (!OperatingSystem.IsWindows()) Check(File.GetUnixFileMode(rg!).HasFlag(UnixFileMode.UserExecute), "chmod 755");
            releases.Seen.Clear();
            Equal(rg, await linux.EnsureToolAsync("rg", Status, CancellationToken.None), "the bin copy is reused");
            Equal(0, releases.Seen.Count, "no request once installed");

            // fd on darwin/x64 (a .tar.gz) and on win32/arm64 (a .zip, the tag with its v).
            var fdBin = Path.Combine(sandbox.Root, "bin-fd");
            var darwinArchive = TarGz("fd-v10.3.0-x86_64-apple-darwin/fd", "FD-DARWIN"u8.ToArray());
            releases = new Releases().Asset("sharkdp/fd", "v10.3.0", "fd-v10.3.0-x86_64-apple-darwin.tar.gz", darwinArchive);
            var darwin = new PiToolsManager(fdBin, _ => null, () => releases, "https://gh.test", Pins(("fd", "x86_64-apple-darwin.tar.gz", "10.3.0", darwinArchive)))
            { Platform = "darwin", Architecture = "x64" };
            Equal("FD-DARWIN", File.ReadAllText((await darwin.EnsureToolAsync("fd", null, CancellationToken.None))!), "darwin fd");
            var winBin = Path.Combine(sandbox.Root, "bin-win");
            var windowsArchive = Zip("fd-v10.2.0-aarch64-pc-windows-msvc/fd.exe", "FD-WIN"u8.ToArray());
            releases = new Releases().Asset("sharkdp/fd", "v10.2.0", "fd-v10.2.0-aarch64-pc-windows-msvc.zip", windowsArchive);
            var windows = new PiToolsManager(winBin, _ => null, () => releases, "https://gh.test", Pins(("fd", "aarch64-pc-windows-msvc.zip", "10.2.0", windowsArchive)))
            { Platform = "win32", Architecture = "arm64" };
            var fd = await windows.EnsureToolAsync("fd", null, CancellationToken.None);
            Equal(Path.Join(winBin, "fd.exe"), fd, "win32 binary name");
            Equal("FD-WIN", File.ReadAllText(fd!), "win32 fd");
        }),
        // Security review 2026-12-17 (L14): every supported target has a pinned release, fd stays at 10.3.0 on darwin/x64 as upstream.
        ("tools-manager.pinned-releases-cover-every-target", () =>
        {
            foreach (var tool in new[] { "fd", "rg" })
                foreach (var platform in new[] { "darwin", "linux", "win32" })
                    foreach (var architecture in new[] { "x64", "arm64" })
                    {
                        var target = PiToolsManager.ReleaseTarget(platform, architecture)!;
                        Check(PiToolsManager.PinnedReleases.TryGetValue((tool, target), out var pin), $"{tool} {target} is pinned");
                        Check(pin!.Sha256.Length == 64 && pin.Sha256.All(char.IsAsciiHexDigitLower), $"{tool} {target} SHA-256: {pin.Sha256}");
                    }
            Equal(12, PiToolsManager.PinnedReleases.Count, "no other pins");
            Equal("10.3.0", PiToolsManager.PinnedReleases[("fd", "x86_64-apple-darwin.tar.gz")].Version, "fd darwin/x64");
            Equal(12, PiToolsManager.PinnedReleases.Values.Select(pin => pin.Sha256).Distinct().Count(), "a hash per asset");
            return Task.CompletedTask;
        }),
        // Security review 2026-12-17 (L14): an archive that is not the pinned one (a replaced release asset, a tampering mirror) is
        // refused before it is opened, and nothing is left in the bin directory.
        ("tools-manager.archive-with-another-sha256-is-discarded-before-extraction", async () =>
        {
            using var sandbox = new Sandbox("tools-tampered");
            var bin = Path.Combine(sandbox.AgentDir, "bin");
            var statuses = new List<string>();
            var pin = PiToolsManager.PinnedReleases[("rg", "x86_64-unknown-linux-musl.tar.gz")];
            var asset = PiToolsManager.Tools["rg"].AssetName(pin.Version, "x86_64-unknown-linux-musl.tar.gz");
            var tampered = TarGz(asset[..^7] + "/rg", "NOT RIPGREP"u8.ToArray());
            var releases = new Releases().Asset("BurntSushi/ripgrep", pin.Version, asset, tampered);
            var linux = new PiToolsManager(bin, _ => null, () => releases, "https://gh.test") { Platform = "linux", Architecture = "x64" };
            Equal(null, await linux.EnsureToolAsync("rg", status => statuses.Add(status.Type + ":" + status.Message), CancellationToken.None), "refused");
            var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(tampered));
            Equal($"warning:Failed to download ripgrep: {asset} has SHA-256 {actual}, not the pinned {pin.Sha256}; the download was discarded", statuses[^1], "status");
            Equal($"https://gh.test/BurntSushi/ripgrep/releases/download/{pin.Version}/{asset}", releases.Seen[0], "the pinned asset, no latest lookup");
            Check(!Directory.EnumerateFileSystemEntries(bin).Any(), "no binary, archive or extraction directory: " + string.Join(", ", Directory.EnumerateFileSystemEntries(bin)));
            Equal(null, linux.GetToolPath("rg"), "nothing installed");
        }),
        ("tools-manager.offline-path-and-bin-precedence-and-download-failures", async () =>
        {
            using var sandbox = new Sandbox("tools-lookup");
            var bin = Path.Combine(sandbox.AgentDir, "bin");
            var path = Path.Combine(sandbox.Root, "path-dir");
            var env = new Dictionary<string, string?>(StringComparer.Ordinal) { ["PI_OFFLINE"] = "1" };
            var releases = new Releases();
            var manager = new PiToolsManager(bin, name => env.GetValueOrDefault(name), () => releases, "https://gh.test");
            var statuses = new List<string>();
            Equal(null, await manager.EnsureToolAsync("fd", status => statuses.Add(status.Type + ":" + status.Message), CancellationToken.None), "offline");
            Names(["warning:fd not found. Offline mode enabled, skipping download."], statuses, "offline status");
            Equal(0, releases.Seen.Count, "offline sends nothing");
            // PATH: the system names in order (fd, then fdfind as Debian names it).
            var fdfind = sandbox.Write(Path.Combine(path, "fdfind" + ExecutableSuffix), "system fd"); MakeExecutable(fdfind);
            env["PATH"] = path;
            Equal(fdfind, await manager.EnsureToolAsync("fd", null, CancellationToken.None), "fdfind on PATH");
            var local = sandbox.Write(Path.Combine(bin, "fd" + ExecutableSuffix), "managed fd"); MakeExecutable(local);
            Equal(local, manager.GetToolPath("fd"), "the managed bin copy wins over PATH");
            // An asset that answers 404 fails with upstream's message and leaves nothing behind.
            statuses.Clear();
            var linux = new PiToolsManager(Path.Combine(sandbox.Root, "bin-404"), _ => null, () => releases, "https://gh.test",
                new Dictionary<(string, string), PiToolsManager.ToolPin> { [("rg", "aarch64-unknown-linux-musl.tar.gz")] = new("15.0.0", new string('0', 64)) })
            { Platform = "linux", Architecture = "arm64" };
            Equal(null, await linux.EnsureToolAsync("rg", status => statuses.Add(status.Type + ":" + status.Message), CancellationToken.None), "missing asset");
            Names(["info:ripgrep not found. Downloading...",
                "warning:Failed to download ripgrep: Download failed with HTTP 404: https://gh.test/BurntSushi/ripgrep/releases/download/15.0.0/ripgrep-15.0.0-aarch64-unknown-linux-musl.tar.gz"],
                statuses, "asset failure");
            Check(!releases.Seen.Any(url => url.EndsWith("/releases/latest", StringComparison.Ordinal)), "no latest lookup");
            Check(!Directory.Exists(Path.Combine(sandbox.Root, "bin-404")) || !Directory.EnumerateFileSystemEntries(Path.Combine(sandbox.Root, "bin-404")).Any(), "nothing left behind");
        }),
        ("tools.grep-and-find-registered-in-the-pi-entry-report-missing-binaries-offline", async () =>
        {
            using var sandbox = new Sandbox("search-offline");
            sandbox.Vars["PI_OFFLINE"] = "1";
            sandbox.Respond = (_, index) => index switch
            {
                0 => AnthropicToolCall("grep", new { pattern = "needle" }, "toolu_g"),
                1 => AnthropicToolCall("find", new { pattern = "*.txt" }, "toolu_f"),
                _ => AnthropicText("done")
            };
            var (code, _, stderr) = await sandbox.Run("-p", "--tools", "grep,find", "--provider", "anthropic", "--model", "claude-haiku-4-5", "search");
            Equal(0, code, "exit; " + stderr);
            Names(["grep", "find"], sandbox.Requests[0].Json.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString()!), "tools offered");
            Check(ToolResultText(sandbox.Requests[1]).Contains("ripgrep (rg) is not available and could not be downloaded", StringComparison.Ordinal), "grep error: " + ToolResultText(sandbox.Requests[1]));
            Check(ToolResultText(sandbox.Requests[2]).Contains("fd is not available and could not be downloaded", StringComparison.Ordinal), "find error: " + ToolResultText(sandbox.Requests[2]));
        }),
        ("tools.grep-and-find-download-missing-binaries-on-first-use-and-search", async () =>
        {
            // The release server hands out this machine's own rg and fd, packed as the platform's release assets.
            if (OnProcessPath("rg") is not { } realRg || (OnProcessPath("fd") ?? OnProcessPath("fdfind")) is not { } realFd)
                throw new SkipException("rg and fd are not on this machine's PATH.");
            using var sandbox = new Sandbox("search-download");
            var probe = new PiToolsManager(sandbox.Root, _ => null);
            byte[] Pack(string tool, string version, string binary)
            {
                var asset = PiToolsManager.Tools[tool].AssetName(version, PiToolsManager.ReleaseTarget(probe.Platform, probe.Architecture)!);
                var folder = asset.EndsWith(".zip", StringComparison.Ordinal) ? asset[..^4] : asset[..^7];
                var entry = folder + "/" + PiToolsManager.Tools[tool].BinaryName + ExecutableSuffix;
                return asset.EndsWith(".zip", StringComparison.Ordinal) ? Zip(entry, File.ReadAllBytes(binary)) : TarGz(entry, File.ReadAllBytes(binary));
            }
            var fdVersion = probe.Platform == "darwin" && probe.Architecture == "x64" ? "10.3.0" : "10.2.0";
            var target = PiToolsManager.ReleaseTarget(probe.Platform, probe.Architecture)!;
            var rgArchive = Pack("rg", "14.1.1", realRg); var fdArchive = Pack("fd", fdVersion, realFd);
            var releases = new Releases()
                .Asset("BurntSushi/ripgrep", "14.1.1", PiToolsManager.Tools["rg"].AssetName("14.1.1", target), rgArchive)
                .Asset("sharkdp/fd", "v" + fdVersion, PiToolsManager.Tools["fd"].AssetName(fdVersion, target), fdArchive);
            var pins = Pins(("rg", target, "14.1.1", rgArchive), ("fd", target, fdVersion, fdArchive));
            sandbox.Write(Path.Combine(sandbox.Cwd, "notes.txt"), "first line\nthe needle is here\n");
            sandbox.Write(Path.Combine(sandbox.Cwd, "src", "other.md"), "nothing to see\n");
            sandbox.Respond = (_, index) => index switch
            {
                0 => AnthropicToolCall("grep", new { pattern = "needle" }, "toolu_g"),
                1 => AnthropicToolCall("find", new { pattern = "*.txt" }, "toolu_f"),
                _ => AnthropicText("done")
            };
            using var stdout = new StringWriter(); using var stderr = new StringWriter();
            var host = sandbox.Host(stdout, stderr, null) with { ToolsHttp = () => releases, ToolsReleaseBase = "https://gh.test", ToolsPins = pins };
            var code = await PiCommand.RunAsync(["-p", "--tools", "grep,find", "--provider", "anthropic", "--model", "claude-haiku-4-5", "search"], host, CancellationToken.None);
            Equal(0, code, "exit; " + stderr);
            var grep = ToolResultText(sandbox.Requests[1]); var find = ToolResultText(sandbox.Requests[2]);
            Check(grep.Contains("notes.txt:2: the needle is here", StringComparison.Ordinal), "grep result: " + grep);
            Check(find.Contains("notes.txt", StringComparison.Ordinal) && !find.Contains("other.md", StringComparison.Ordinal), "find result: " + find);
            var bin = Path.Combine(sandbox.AgentDir, "bin");
            Names(["fd" + ExecutableSuffix, "rg" + ExecutableSuffix], Directory.EnumerateFiles(bin).Select(Path.GetFileName).Order(StringComparer.Ordinal)!, "installed into <agentDir>/bin");
            Check(!Directory.Exists(Path.Combine(sandbox.Cwd, ".pisharp-search")), "per-search spill root removed");
            Equal("", stderr.ToString(), "print mode stays silent about downloads");
        }),
        // grep.ts, find.ts and ls.ts have no workspace bounds: under the pi tool policy they search any path, read context lines from
        // any file, list linked entries wherever they point, and grep stops ripgrep at the match limit.
        ("tools.pi-policy-grep-find-and-ls-reach-outside-the-cwd", async () =>
        {
            if (OnProcessPath("rg") is not { } realRg || (OnProcessPath("fd") ?? OnProcessPath("fdfind")) is not { } realFd)
                throw new SkipException("rg and fd are not on this machine's PATH.");
            using var sandbox = new Sandbox("search-outside");
            var bin = Path.Combine(sandbox.AgentDir, "bin"); Directory.CreateDirectory(bin);
            File.Copy(realRg, Path.Combine(bin, "rg" + ExecutableSuffix)); File.Copy(realFd, Path.Combine(bin, "fd" + ExecutableSuffix));
            MakeExecutable(Path.Combine(bin, "rg" + ExecutableSuffix)); MakeExecutable(Path.Combine(bin, "fd" + ExecutableSuffix));
            sandbox.Write(Path.Combine(sandbox.Root, "outside", "far.txt"), "alpha\nneedle far\nomega\n");
            sandbox.Write(Path.Combine(sandbox.Cwd, "many.txt"), string.Concat(Enumerable.Repeat("hit\n", 50)));
            var linked = false;
            try { Directory.CreateSymbolicLink(Path.Combine(sandbox.Cwd, "link"), Path.Combine(sandbox.Root, "outside")); linked = true; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            sandbox.Respond = (_, index) => index switch
            {
                0 => AnthropicToolCall("grep", new { pattern = "needle", path = "../outside", context = 1 }, "toolu_g"),
                1 => AnthropicToolCall("find", new { pattern = "*.txt", path = "../outside" }, "toolu_f"),
                2 => AnthropicToolCall("ls", new { path = "." }, "toolu_l"),
                3 => AnthropicToolCall("grep", new { pattern = "hit", limit = 3 }, "toolu_m"),
                _ => AnthropicText("done")
            };
            var (code, _, stderr) = await sandbox.Run("-p", "--tools", "grep,find,ls", "--provider", "anthropic", "--model", "claude-haiku-4-5", "search");
            Equal(0, code, "exit; " + stderr);
            static string Content(Seen request)
            {
                var messages = request.Json.GetProperty("messages");
                return messages[messages.GetArrayLength() - 1].GetProperty("content")[0].GetProperty("content").GetString()!;
            }
            Equal("far.txt-1- alpha\nfar.txt:2: needle far\nfar.txt-3- omega", Content(sandbox.Requests[1]), "grep outside the cwd with context");
            Equal("far.txt", Content(sandbox.Requests[2]), "find outside the cwd");
            var ls = Content(sandbox.Requests[3]);
            Check(ls.Contains("many.txt", StringComparison.Ordinal) && (!linked || ls.Contains("link/", StringComparison.Ordinal)), "ls lists the outside link: " + ls);
            var limited = Content(sandbox.Requests[4]);
            Check(limited == "many.txt:1: hit\nmany.txt:2: hit\nmany.txt:3: hit\n\n[3 matches limit reached. Use limit=6 for more, or refine pattern]", "grep limit: " + limited);
        }),
        ("tools.pi-policy-powershell-tool-selects-and-runs-when-enabled", async () =>
        {
            try { _ = PiSharp.Tools.Processes.PowerShellDiscovery.Resolve(); }
            catch (PiSharp.Tools.Processes.ShellDiscoveryException) { throw new SkipException("No PowerShell executable on this machine."); }
            using var sandbox = new Sandbox("powershell-tool");
            sandbox.Respond = (_, index) => index switch
            {
                0 => AnthropicToolCall("powershell", new { command = "Write-Output 'cli-ps-ok'" }, "toolu_ps"),
                _ => AnthropicText("done")
            };
            var (code, stdout, stderr) = await sandbox.Run("-p", "--tools", "+powershell", "--provider", "anthropic", "--model", "claude-haiku-4-5", "run ps");
            Equal(0, code, "exit; " + stderr);
            var offered = sandbox.Requests[0].Json.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString()!).ToArray();
            Check(offered.Contains("powershell", StringComparer.Ordinal), "powershell missing from offered tools: " + string.Join(",", offered));
            Check(offered.Contains("bash", StringComparer.Ordinal), "bash should stay in defaults alongside +powershell");
            var messages = sandbox.Requests[1].Json.GetProperty("messages");
            var resultText = messages[messages.GetArrayLength() - 1].GetProperty("content")[0].GetProperty("content").GetString()!;
            Check(resultText.Contains("cli-ps-ok", StringComparison.Ordinal), "powershell output: " + resultText);
            Check(stdout.Contains("done", StringComparison.Ordinal), "stdout: " + stdout);
        }),
    ];
}
