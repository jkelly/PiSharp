using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;

// Decision 0019: HostApp starts the built host as a child process with --faux, --port 0, --no-autostart, --exit-when-parent-exits <this
// process> and a temporary data folder, with provider keys, the data variable and URL settings removed from its environment and the
// autostart key moved to a test key under HKCU. It finds the host the way the app does (contract section 1): host.json, token, /healthz.
internal static partial class Program
{
    /// <summary>The test autostart key under HKCU (never the user's Run key).</summary>
    internal static readonly string AutostartKey = @"Software\PiSharpDesktopTests\Run-" + Environment.ProcessId;

    internal sealed class HostApp : IAsyncDisposable
    {
        private readonly Process process;
        private readonly StringBuilder log;
        private readonly bool ownsRoot;

        private HostApp(Process process, StringBuilder log, string root, string data, bool ownsRoot)
        {
            this.process = process;
            this.log = log;
            this.ownsRoot = ownsRoot;
            Root = root;
            Data = data;
        }

        public string Root { get; }
        public string Data { get; }
        public Uri Base { get; private set; } = null!;
        public string Token { get; private set; } = "";
        /// <summary>The app session key the tests play the app with (security review 2026-12-17, M2): given on the host's standard input and
        /// sent by <see cref="Http"/> in X-PiSharp-App-Key. A call with <c>auth: false, token: Token</c> plays a script that only has the token.</summary>
        public string AppKey { get; } = "test-app-key-" + Guid.NewGuid().ToString("N");
        public JsonObject Discovery { get; private set; } = [];
        public Process Process => process;
        public HttpClient Http { get; } = new() { Timeout = TimeSpan.FromSeconds(60) };
        public string Log { get { lock (log) return log.ToString(); } }

        /// <summary>A host on <c>&lt;temp&gt;/data</c>; the folder goes when it is disposed.</summary>
        public static Task<HostApp> StartAsync(string name, IReadOnlyList<string>? extra = null, IReadOnlyDictionary<string, string>? environment = null)
        {
            var root = Temp(name);
            return LaunchAsync(root, Path.Join(root, "data"), extra ?? [], ownsRoot: true, environment);
        }

        /// <param name="hostDll">Another copy of the host to run (the app session claim test puts a stand-in app beside it).</param>
        public static async Task<HostApp> LaunchAsync(string root, string data, IReadOnlyList<string> extra, bool ownsRoot,
            IReadOnlyDictionary<string, string>? environment = null, string? hostDll = null)
        {
            var log = new StringBuilder();
            var info = StartInfo(data, [.. extra, "--app-key-stdin"], environment);
            if (hostDll is not null) info.ArgumentList[0] = hostDll;
            info.RedirectStandardInput = true;
            var process = Process.Start(info)!;
            process.OutputDataReceived += (_, e) => { lock (log) log.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { lock (log) log.AppendLine(e.Data); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            var app = new HostApp(process, log, root, data, ownsRoot);
            process.StandardInput.WriteLine(app.AppKey);
            process.StandardInput.Close();
            app.Http.DefaultRequestHeaders.TryAddWithoutValidation("X-PiSharp-App-Key", app.AppKey);
            try
            {
                var hostFile = Path.Join(data, "host.json");
                await WaitUntilAsync(async () =>
                {
                    if (process.HasExited) throw new InvalidOperationException($"The host exited ({process.ExitCode}): " + app.Log);
                    if (!File.Exists(hostFile)) return false;
                    JsonObject discovery;
                    try { discovery = JsonNode.Parse(await File.ReadAllTextAsync(hostFile))!.AsObject(); }
                    catch (Exception error) when (error is IOException or System.Text.Json.JsonException) { return false; }
                    if ((int?)discovery["pid"] != process.Id) return false;
                    app.Discovery = discovery;
                    app.Base = new Uri((string)discovery["url"]! + "/");
                    try { return (await app.Http.GetAsync(new Uri(app.Base, "/healthz"))).IsSuccessStatusCode; }
                    catch (HttpRequestException) { return false; }
                }, "the host writes host.json and answers /healthz", TimeSpan.FromSeconds(60));
                app.Token = (await File.ReadAllTextAsync(Path.Join(data, "token"))).Trim();
                app.Http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", app.Token);
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }
            return app;
        }

        public static ProcessStartInfo StartInfo(string data, IReadOnlyList<string> extra, IReadOnlyDictionary<string, string>? environment = null)
        {
            var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            info.ArgumentList.Add(HostDll());
            foreach (var argument in new[] { "--faux", "--port", "0", "--no-autostart", "--data", data, "--exit-when-parent-exits", Environment.ProcessId.ToString() })
                info.ArgumentList.Add(argument);
            foreach (var argument in extra) info.ArgumentList.Add(argument);
            foreach (var name in info.Environment.Keys.ToList())
                if (name.EndsWith("_API_KEY", StringComparison.OrdinalIgnoreCase) || name.EndsWith("_TOKEN", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith("_SECRET", StringComparison.OrdinalIgnoreCase) || name.EndsWith("_URLS", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith("HTTP_PORTS", StringComparison.OrdinalIgnoreCase) || name.EndsWith("HTTPS_PORTS", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("PISHARP_DESKTOP_DATA", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("ASPNETCORE_ENVIRONMENT", StringComparison.OrdinalIgnoreCase) || name.Equals("DOTNET_ENVIRONMENT", StringComparison.OrdinalIgnoreCase))
                    info.Environment.Remove(name);
            info.Environment["PISHARP_DESKTOP_AUTOSTART_KEY"] = AutostartKey;
            foreach (var (name, value) in environment ?? new Dictionary<string, string>()) info.Environment[name] = value;
            return info;
        }

        /// <summary>The built host: <c>src/PiSharp.Desktop.Host/bin/&lt;configuration&gt;/net10.0/PiSharp.Desktop.Host.dll</c>, or
        /// <c>PISHARP_DESKTOP_HOST_TESTS_HOST</c> when set (a host built elsewhere while a running host holds the bin folder).</summary>
        public static string HostDll()
        {
            if (Environment.GetEnvironmentVariable("PISHARP_DESKTOP_HOST_TESTS_HOST") is { Length: > 0 } overridden) return Path.GetFullPath(overridden);
            var metadata = typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToDictionary(a => a.Key, a => a.Value);
            return Path.GetFullPath(Path.Join(metadata["HostProject"]!, "bin", metadata["Configuration"]!, "net10.0", "PiSharp.Desktop.Host.dll"));
        }

        public async Task<(int Status, JsonNode? Body, string Text)> SendAsync(HttpMethod method, string path, JsonNode? body = null, bool auth = true,
            string? token = null, IReadOnlyDictionary<string, string>? headers = null)
        {
            using var request = new HttpRequestMessage(method, new Uri(Base, path));
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            foreach (var (name, value) in headers ?? new Dictionary<string, string>()) request.Headers.TryAddWithoutValidation(name, value);
            // Without auth the call goes through a client of its own, which sends no token (or only the given one).
            if (!auth && token is not null) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using var client = auth ? null : new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var response = await (client ?? Http).SendAsync(request);
            var content = await response.Content.ReadAsStringAsync();
            JsonNode? json = null;
            try { json = content.Length > 0 && content[0] is '{' or '[' ? JsonNode.Parse(content) : null; } catch (System.Text.Json.JsonException) { /* Not JSON. */ }
            return ((int)response.StatusCode, json, content);
        }

        public Task<(int Status, JsonNode? Body, string Text)> Get(string path) => SendAsync(HttpMethod.Get, path);
        public Task<(int Status, JsonNode? Body, string Text)> Post(string path, JsonNode? body = null) => SendAsync(HttpMethod.Post, path, body ?? new JsonObject());

        /// <summary>The body of a call that must answer <paramref name="status"/>.</summary>
        public async Task<JsonNode> Expect(int status, HttpMethod method, string path, JsonNode? body = null)
        {
            var (code, json, text) = await SendAsync(method, path, body);
            if (code != status) throw new InvalidOperationException($"{method} {path}: expected {status}, got {code}: {text}");
            return json ?? new JsonObject();
        }

        /// <summary>A project on a new folder under this case's root.</summary>
        public async Task<JsonObject> ProjectAsync(string? folder = null)
        {
            folder ??= Path.Join(Root, "project-" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(folder);
            return (await Expect(200, HttpMethod.Post, "/v1/desk/projects", new JsonObject { ["path"] = folder })).AsObject();
        }

        /// <summary>Waits until the host exits by itself.</summary>
        public async Task<int> WaitForExitAsync(TimeSpan limit)
        {
            using var timeout = new CancellationTokenSource(limit);
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode;
        }

        public async ValueTask DisposeAsync()
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            process.Dispose();
            Http.Dispose();
            if (ownsRoot) DeleteTemp(Root);
        }
    }

    /// <summary>Runs the host until it exits by itself and returns its exit code and output.</summary>
    internal static async Task<(int ExitCode, string Output)> RunToExitAsync(string data, IReadOnlyList<string>? extra = null)
    {
        var output = new StringBuilder();
        using var process = Process.Start(HostApp.StartInfo(data, extra ?? []))!;
        process.OutputDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("The host did not exit: " + output);
        }
        process.WaitForExit();
        lock (output) return (process.ExitCode, output.ToString());
    }

    internal static void DeleteTemp(string path)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!Directory.Exists(path)) return;
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(200);
            }
        }
    }

    internal static async Task WaitUntilAsync(Func<Task<bool>> condition, string what, TimeSpan? limit = null)
    {
        var deadline = DateTime.UtcNow + (limit ?? TimeSpan.FromSeconds(20));
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting until " + what);
            await Task.Delay(50);
        }
    }

    /// <summary>Runs git in <paramref name="folder"/>; null when git is not installed.</summary>
    internal static async Task<int?> GitAsync(string folder, params string[] arguments)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        try
        {
            using var process = Process.Start(info)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            await Task.WhenAll(stdout, stderr);
            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>A git repository with one commit in a new folder under <paramref name="root"/>; skips the case without git.</summary>
    internal static async Task<string> GitRepositoryAsync(string root)
    {
        var repo = Path.Join(root, "repo");
        Directory.CreateDirectory(repo);
        if (await GitAsync(repo, "init", "-q", "-b", "main") is not 0) throw new SkipException("git is not installed.");
        await File.WriteAllTextAsync(Path.Join(repo, "README.md"), "hello\n");
        Equal(0, await GitAsync(repo, "add", "README.md"), "git add");
        Equal(0, await GitAsync(repo, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "first"),
            "git commit");
        return repo;
    }
}
