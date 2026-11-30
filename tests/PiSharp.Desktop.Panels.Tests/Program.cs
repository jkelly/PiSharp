using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using PiSharp.Desktop.Panels.Git;

// PiSharp Desktop's panels (decision 0019, P7). PiSharp-only, so every case is authored; the runner is PiSharp.Durable.Hosting.Tests'. Every
// static method of Program whose name ends in "Cases" and returns IEnumerable<(string, Func<Task>)> is a case group. Git runs with the
// user's global and system config switched off (GIT_CONFIG_GLOBAL is an empty file), so the machine's settings can't change a result.
internal static partial class Program
{
    private static async Task<int> Main(string[] args)
    {
        // --skip-ui (or PISHARP_PANELS_SKIP_UI=1) leaves out the "ui." cases, which need a desktop session and the WebView2 runtime.
        var skipUi = args.Contains("--skip-ui") || Environment.GetEnvironmentVariable("PISHARP_PANELS_SKIP_UI") == "1";
        args = [.. args.Where(arg => arg != "--skip-ui")];
        if (args.Length != 0 && (args.Length != 2 || args[0] is not ("--report" or "--only")))
            throw new ArgumentException("Use [--skip-ui] and [--report <fresh path>] or [--only <case prefix>].");
        PanelGit.Default = Git;
        var cases = new List<(string Id, Func<Task> Run)>();
        foreach (var method in typeof(Program).GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Where(method => method.Name.EndsWith("Cases", StringComparison.Ordinal) && method.GetParameters().Length == 0 &&
                method.ReturnType == typeof(IEnumerable<(string, Func<Task>)>)).OrderBy(method => method.Name, StringComparer.Ordinal))
            cases.AddRange((IEnumerable<(string, Func<Task>)>)method.Invoke(null, null)!);
        if (cases.GroupBy(test => test.Id, StringComparer.Ordinal).Where(group => group.Count() > 1).Select(group => group.Key).ToList() is { Count: > 0 } duplicates)
            throw new InvalidOperationException("Duplicate case ids: " + string.Join(", ", duplicates));
        if (args is ["--only", var prefix]) cases = [.. cases.Where(test => test.Id.StartsWith(prefix, StringComparison.Ordinal))];
        if (skipUi) cases = [.. cases.Where(test => !test.Id.StartsWith("ui.", StringComparison.Ordinal))];
        var results = new List<object>();
        var failures = 0;
        foreach (var test in cases)
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            Console.Error.WriteLine("start " + test.Id);
            try
            {
                await test.Run().WaitAsync(TimeSpan.FromSeconds(120));
                results.Add(new { test.Id, status = "PASS_AUTHORED_NATIVE_ONLY", ms = started.ElapsedMilliseconds });
            }
            catch (Exception error)
            {
                failures++;
                Console.Error.WriteLine("FAIL " + test.Id + ": " + error.Message);
                results.Add(new { test.Id, status = "FAIL", failure = error.ToString() });
            }
        }
        var report = new { status = "AUTHORED NATIVE; PISHARP-ONLY (decision 0019)", cases = cases.Count, failures, results };
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        if (args is ["--report", var path])
        {
            if (File.Exists(path)) throw new IOException("The report path must be fresh: " + path);
            await File.WriteAllTextAsync(path, json + "\n", new UTF8Encoding(false));
        }
        Console.WriteLine($"{cases.Count - failures}/{cases.Count} passed");
        return failures == 0 ? 0 : 1;
    }

    // Git with the machine's config files switched off and a fixed identity.
    internal static PanelGit Git { get; } = new(environment: new Dictionary<string, string?>
    {
        ["GIT_CONFIG_GLOBAL"] = EmptyConfig(),
        ["GIT_CONFIG_NOSYSTEM"] = "1",
        ["GIT_AUTHOR_NAME"] = "Panel Tests",
        ["GIT_AUTHOR_EMAIL"] = "panels@example.invalid",
        ["GIT_COMMITTER_NAME"] = "Panel Tests",
        ["GIT_COMMITTER_EMAIL"] = "panels@example.invalid",
    });

    internal static (string, Func<Task>) Case(string id, Action run) => (id, () => { run(); return Task.CompletedTask; });
    internal static (string, Func<Task>) Case(string id, Func<Task> run) => (id, run);
    internal static void Check(bool value, string reason) { if (!value) throw new InvalidOperationException(reason); }
    internal static void Equal<T>(T expected, T actual, string what)
    { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"{what}: expected <{expected}>, actual <{actual}>."); }

    internal static string Temp(string name)
    {
        var path = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "pisharp-desktop-panels-tests", name + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }

    // Runs git in the test's isolation; must succeed.
    internal static async Task<string> RunGit(string directory, params string[] arguments) =>
        (await Git.RequireAsync(directory, arguments)).Text;

    // A repository with one commit on main: a.txt (3 lines), src/b.txt (5 lines), docs/c.md.
    internal static async Task<string> NewRepo(string name)
    {
        var root = Temp(name);
        await RunGit(root, "init", "-q", "-b", "main");
        await RunGit(root, "config", "core.autocrlf", "false");
        Write(root, "a.txt", "one\ntwo\nthree\n");
        Write(root, "src/b.txt", "1\n2\n3\n4\n5\n");
        Write(root, "docs/c.md", "# c\n");
        await RunGit(root, "add", "-A");
        await RunGit(root, "commit", "-q", "-m", "first");
        return root;
    }

    internal static void Write(string root, string path, string text)
    {
        var full = Path.Join(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text, new UTF8Encoding(false));
    }

    internal static string Read(string root, string path) => File.ReadAllText(Path.Join(root, path));

    // Runs body on a new STA thread with a running dispatcher (WPF controls need one); the dispatcher shuts down afterwards.
    internal static Task Sta(Func<Task> body)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    await body();
                    done.TrySetResult();
                }
                catch (Exception error)
                {
                    done.TrySetException(error);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return done.Task;
    }

    // Waits on the current (dispatcher) thread until condition holds, letting the dispatcher run.
    internal static async Task Until(Func<bool> condition, string what, int seconds = 30)
    {
        var limit = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > limit) throw new TimeoutException("Timed out waiting for " + what + ".");
            await Task.Delay(50);
        }
    }

    private static string EmptyConfig()
    {
        var path = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "pisharp-desktop-panels-tests", "empty.gitconfig");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path)) File.WriteAllText(path, "");
        return path;
    }
}
