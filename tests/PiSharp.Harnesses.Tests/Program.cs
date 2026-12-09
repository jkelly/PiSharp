// Decision 0022: PiSharp.Harnesses test runner (same pattern as PiSharp.Desktop.Computer.Tests).
// Supports `--mock-server <kind>` so the test binary itself acts as a cross-platform mock stdio harness process
// (ACP v1, ACP v2, Codex app-server, Claude stream-json) without needing Python or Node installed!
using System.Reflection;
using System.Text;
using System.Text.Json;

internal static partial class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--mock-server")
            return await RunMockServerAsync(args[1], args.Skip(2).ToArray()).ConfigureAwait(false);

        if (args is ["--live-acp"])
            return await RunLiveAcpSmokeAsync().ConfigureAwait(false);

        if (args.Length != 0 && (args.Length != 2 || args[0] is not ("--report" or "--only")))
            throw new ArgumentException("Use [--report <fresh path>] or [--only <case prefix>].");

        var cases = new List<(string Id, Func<Task> Run)>();
        foreach (var method in typeof(Program).GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Where(method => method.Name.EndsWith("Cases", StringComparison.Ordinal) && method.GetParameters().Length == 0 &&
                method.ReturnType == typeof(IEnumerable<(string, Func<Task>)>)).OrderBy(method => method.Name, StringComparer.Ordinal))
            cases.AddRange((IEnumerable<(string, Func<Task>)>)method.Invoke(null, null)!);

        if (cases.GroupBy(test => test.Id, StringComparer.Ordinal).Where(group => group.Count() > 1).Select(group => group.Key).ToList() is { Count: > 0 } duplicates)
            throw new InvalidOperationException("Duplicate case ids: " + string.Join(", ", duplicates));

        if (args is ["--only", var prefix])
            cases = [.. cases.Where(test => test.Id.StartsWith(prefix, StringComparison.Ordinal))];

        var results = new List<object>();
        var failures = 0;
        foreach (var test in cases)
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            Console.Error.WriteLine("start " + test.Id);
            try
            {
                await test.Run().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                results.Add(new { test.Id, status = "PASS_AUTHORED_NATIVE_ONLY", ms = started.ElapsedMilliseconds });
            }
            catch (Exception error)
            {
                failures++;
                Console.Error.WriteLine("FAIL " + test.Id + ": " + error.Message);
                results.Add(new { test.Id, status = "FAIL", failure = error.ToString() });
            }
        }
        var report = new { status = "AUTHORED NATIVE; PISHARP-ONLY (decision 0022)", cases = cases.Count, failures, results };
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        if (args is ["--report", var path])
        {
            if (File.Exists(path)) throw new IOException("The report path must be fresh: " + path);
            await File.WriteAllTextAsync(path, json + "\n", new UTF8Encoding(false)).ConfigureAwait(false);
        }
        Console.WriteLine($"{cases.Count - failures}/{cases.Count} passed");
        return failures == 0 ? 0 : 1;
    }

    internal static (string, Func<Task>) Case(string id, Func<Task> run) => (id, run);
    internal static (string, Func<Task>) Case(string id, Action run) => (id, () => { run(); return Task.CompletedTask; });
    internal static void Check(bool value, string reason) { if (!value) throw new InvalidOperationException(reason); }
    internal static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{what}: expected <{expected}>, actual <{actual}>.");
    }

    /// <summary>Returns the dotnet executable + dll arguments to launch this test assembly in <c>--mock-server</c> mode.</summary>
    internal static (string Executable, string[] PrefixArgs) SelfMock(string kind)
    {
        var dll = typeof(Program).Assembly.Location;
        var exe = Environment.ProcessPath ?? "dotnet";
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return (exe, [dll, "--mock-server", kind]);
        return (exe, ["--mock-server", kind]);
    }
}
