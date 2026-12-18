// Decision 0020 (docs/desktop-host-api.md, section 5.4): one script tool call. The command starts with no window and no shell, gets the
// arguments as JSON on stdin and in PISHARP_TOOL_ARGS, plus PISHARP_SESSION_CWD (and PISHARP_TOOL_DIR, the folder of its .tool.json). stdout
// is the result, trimmed to 64 KB; a non-zero exit is an error carrying the last 4 KB of stderr; a timeout kills the whole process tree.
using System.Diagnostics;
using System.Text;

namespace PiSharp.Desktop.Host;

/// <summary>What one run gave.</summary>
internal sealed record ScriptOutcome(bool IsError, string Text);

/// <summary>Runs script tools.</summary>
internal static class ScriptRunner
{
    public const int MaxOutputChars = 64 * 1024;
    public const int MaxErrorChars = 4 * 1024;

    public static async Task<ScriptOutcome> RunAsync(ScriptToolInfo tool, string argumentsJson, string sessionCwd, CancellationToken cancellationToken)
    {
        var spec = tool.Spec ?? throw new InvalidOperationException(tool.Error ?? "The script tool is not valid.");
        var toolDir = Path.GetDirectoryName(tool.Path)!;
        var command = spec.Command;
        // A relative path (./x.exe, bin\x.exe) is the tool folder's; a bare name is found on PATH.
        if (!Path.IsPathRooted(command) && (command.Contains('/', StringComparison.Ordinal) || command.Contains('\\', StringComparison.Ordinal)))
            command = Path.GetFullPath(Path.Join(toolDir, command));
        var cwd = spec.Cwd == "tool" ? toolDir : sessionCwd;
        if (!Directory.Exists(cwd)) return new ScriptOutcome(true, $"The working directory {cwd} does not exist.");
        var info = new ProcessStartInfo(command)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = cwd,
        };
        foreach (var arg in spec.Args) info.ArgumentList.Add(arg);
        info.Environment["PISHARP_TOOL_ARGS"] = argumentsJson;
        info.Environment["PISHARP_SESSION_CWD"] = sessionCwd;
        info.Environment["PISHARP_TOOL_DIR"] = toolDir;
        // Security review 2026-12-17 (M7): trust covers every file in the tool's folder, so Python must not write __pycache__ there (that
        // would untrust the tool after its first run).
        info.Environment["PYTHONDONTWRITEBYTECODE"] = "1";

        Process process;
        try { process = Process.Start(info) ?? throw new InvalidOperationException("The process did not start."); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new ScriptOutcome(true, $"{spec.Command} could not start: {error.Message}");
        }
        using (process)
        {
            var stdout = new Capture(MaxOutputChars, keepTail: false);
            var stderr = new Capture(MaxErrorChars, keepTail: true);
            var reading = Task.WhenAll(stdout.ReadAsync(process.StandardOutput), stderr.ReadAsync(process.StandardError));
            try
            {
                await process.StandardInput.WriteAsync(argumentsJson.AsMemory(), cancellationToken).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (IOException) { /* The command does not read stdin. */ }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(spec.TimeoutSeconds));
            var timedOut = false;
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                timedOut = !cancellationToken.IsCancellationRequested;
                Kill(process);
                if (!timedOut)
                {
                    await DrainAsync(reading).ConfigureAwait(false);
                    throw;
                }
            }
            await DrainAsync(reading).ConfigureAwait(false);
            if (timedOut)
                return new ScriptOutcome(true, $"{tool.Name} timed out after {spec.TimeoutSeconds} s; its process tree was killed." + Tail(stderr));
            var output = stdout.Text.Trim();
            if (stdout.Truncated) output += "\n[output trimmed to 64 KB]";
            if (process.ExitCode != 0)
                return new ScriptOutcome(true, $"{tool.Name} exited with code {process.ExitCode}." + Tail(stderr) + (output.Length > 0 ? "\nstdout:\n" + output : ""));
            return new ScriptOutcome(false, output.Length > 0 ? output : "(no output)");
        }
    }

    private static string Tail(Capture stderr)
    {
        var text = stderr.Text.Trim();
        return text.Length == 0 ? "" : (stderr.Truncated ? "\nstderr (last 4 KB):\n…" : "\nstderr:\n") + text;
    }

    private static void Kill(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { /* Exited. */ }
    }

    /// <summary>Waits for the readers, at most 5 s: a process the kill missed may hold the pipes open.</summary>
    private static async Task DrainAsync(Task reading)
    {
        try { await reading.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (Exception error) when (error is TimeoutException or IOException or ObjectDisposedException) { /* Given up. */ }
    }

    /// <summary>Reads a stream to its end, keeping its first (or last) <c>limit</c> characters.</summary>
    private sealed class Capture(int limit, bool keepTail)
    {
        private readonly StringBuilder text = new();
        private readonly Lock gate = new();

        public bool Truncated { get; private set; }

        public string Text { get { lock (gate) return text.ToString(); } }

        public async Task ReadAsync(StreamReader reader)
        {
            var buffer = new char[8192];
            int read;
            while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                lock (gate)
                {
                    if (keepTail)
                    {
                        text.Append(buffer, 0, read);
                        if (text.Length > limit)
                        {
                            text.Remove(0, text.Length - limit);
                            Truncated = true;
                        }
                    }
                    else if (text.Length < limit)
                    {
                        var take = Math.Min(read, limit - text.Length);
                        text.Append(buffer, 0, take);
                        if (take < read) Truncated = true;
                    }
                    else
                    {
                        Truncated = true;
                    }
                }
            }
        }
    }
}
