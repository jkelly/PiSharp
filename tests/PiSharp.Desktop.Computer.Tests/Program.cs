using System.Reflection;
using System.Text;
using System.Text.Json;

// PiSharp Desktop's computer-use target (decision 0021). PiSharp-only, so every case is authored; the runner is PiSharp.Desktop.Panels.Tests'.
// Every static method of Program whose name ends in "Cases" and returns IEnumerable<(string, Func<Task>)> is a case group. Only pure logic is
// exercised: no case creates a LocalDesktopTarget, sends input, focuses a window or captures the screen.
internal static partial class Program
{
    private static async Task<int> Main(string[] args)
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
                Console.Error.WriteLine("FAIL " + test.Id + ": " + error.Message);
                results.Add(new { test.Id, status = "FAIL", failure = error.ToString() });
            }
        }
        var report = new { status = "AUTHORED NATIVE; PISHARP-ONLY (decision 0021)", cases = cases.Count, failures, results };
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        if (args is ["--report", var path])
        {
            if (File.Exists(path)) throw new IOException("The report path must be fresh: " + path);
            await File.WriteAllTextAsync(path, json + "\n", new UTF8Encoding(false));
        }
        Console.WriteLine($"{cases.Count - failures}/{cases.Count} passed");
        return failures == 0 ? 0 : 1;
    }

    internal static (string, Func<Task>) Case(string id, Action run) => (id, () => { run(); return Task.CompletedTask; });
    internal static void Check(bool value, string reason) { if (!value) throw new InvalidOperationException(reason); }
    internal static void Equal<T>(T expected, T actual, string what)
    { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"{what}: expected <{expected}>, actual <{actual}>."); }

    internal static void Sequence<T>(IReadOnlyList<T> expected, IReadOnlyList<T> actual, string what)
    {
        if (expected.Count != actual.Count || !expected.SequenceEqual(actual))
            throw new InvalidOperationException($"{what}: expected [{string.Join(", ", expected)}], actual [{string.Join(", ", actual)}].");
    }

    // Runs body, which must throw a ComputerException with code.
    internal static void Throws(string code, Action body, string what)
    {
        try { body(); }
        catch (PiSharp.Desktop.Computer.ComputerException error)
        {
            Equal(code, error.Code, what + " code");
            return;
        }
        throw new InvalidOperationException(what + ": expected a ComputerException " + code + ", but nothing was thrown.");
    }
}
