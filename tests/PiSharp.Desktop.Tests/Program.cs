using System.Reflection;
using System.Text;
using System.Text.Json;

// PiSharp Desktop's app (decision 0019). PiSharp-only, so every case is authored; the runner is PiSharp.Durable.Server.Tests'. Every static
// method of Program whose name ends in "Cases" and returns IEnumerable<(string, Func<Task>)> is a case group.
internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args) => MainAsync(args).GetAwaiter().GetResult();

    private static async Task<int> MainAsync(string[] args)
    {
        if (args.Length != 0 && (args.Length != 2 || args[0] is not ("--report" or "--only")))
            throw new ArgumentException("Use [--report <fresh path>] or [--only <case prefix>].");
        var cases = new List<(string Id, Func<Task> Run)>();
        foreach (var method in typeof(Program).GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Where(method => method.Name.EndsWith("Cases", StringComparison.Ordinal) && method.GetParameters().Length == 0 &&
                method.ReturnType == typeof(IEnumerable<(string, Func<Task>)>)).OrderBy(method => method.Name, StringComparer.Ordinal))
            cases.AddRange((IEnumerable<(string, Func<Task>)>)method.Invoke(null, null)!);
        if (cases.GroupBy(test => test.Id, StringComparer.Ordinal).Where(group => group.Count() > 1).Select(group => group.Key).ToList() is { Count: > 0 } duplicates)
            throw new InvalidOperationException("Duplicate case ids: " + string.Join(", ", duplicates));
        if (args is ["--only", var prefix]) cases = [.. cases.Where(test => test.Id.StartsWith(prefix, StringComparison.Ordinal))];
        var results = new List<object>();
        var failures = 0;
        foreach (var test in cases)
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            Console.Error.WriteLine("start " + test.Id);
            try
            {
                await test.Run().WaitAsync(TimeSpan.FromSeconds(60));
                results.Add(new { test.Id, status = "PASS_AUTHORED_NATIVE_ONLY", ms = started.ElapsedMilliseconds });
            }
            catch (Exception error)
            {
                failures++;
                results.Add(new { test.Id, status = "FAIL", failure = error.ToString() });
            }
        }
        var report = new { status = "AUTHORED NATIVE; PISHARP-ONLY (decision 0019, PiSharp Desktop app)", cases = cases.Count, failures, results };
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        if (args is ["--report", var path])
        {
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            await file.WriteAsync(Encoding.UTF8.GetBytes(json));
        }
        Console.WriteLine(json);
        return failures == 0 ? 0 : 1;
    }

    internal static (string, Func<Task>) Case(string id, Func<Task> run) => (id, run);

    internal static (string, Func<Task>) Case(string id, Action run) => (id, () => { run(); return Task.CompletedTask; });

    internal static void Check(bool value, string reason) { if (!value) throw new InvalidOperationException(reason); }

    internal static void Equal<T>(T expected, T actual, string what)
    { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"{what}: expected <{expected}>, actual <{actual}>."); }

    internal static async Task WaitUntilAsync(Func<Task<bool>> condition, string what, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            if (await condition()) return;
            await Task.Delay(100);
        }
        throw new InvalidOperationException($"timed out: {what}.");
    }

    internal static string Temp(string name)
    {
        var path = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "pisharp-desktop-app", name + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }
}
