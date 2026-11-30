using System.Text;
using System.Text.RegularExpressions;
using PiSharp.Desktop.Panels.Terminal;

// ConPTY sessions: start a shell in a folder, type a command and read its output, resize (the shell sees the new width), exit with a code,
// and dispose a running shell.
internal static partial class Program
{
    // Collects a session's output as text with VT sequences removed.
    private sealed class Capture
    {
        private readonly StringBuilder text = new();
        private readonly Decoder decoder = Encoding.UTF8.GetDecoder();

        public void Add(ReadOnlyMemory<byte> bytes)
        {
            lock (text)
            {
                var chars = new char[decoder.GetCharCount(bytes.Span, false)];
                decoder.GetChars(bytes.Span, chars, false);
                text.Append(chars);
            }
        }

        public string Plain
        {
            get
            {
                lock (text) return Regex.Replace(text.ToString(), @"\x1b\[[0-9;?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(\x07|\x1b\\)|\x1b[()][0-9A-Za-z]|\x1b[=>78DEHMc]", "");
            }
        }

        public async Task WaitFor(Func<string, bool> condition, string what, int seconds = 30)
        {
            var limit = DateTime.UtcNow.AddSeconds(seconds);
            while (!condition(Plain))
            {
                if (DateTime.UtcNow > limit) throw new TimeoutException($"Timed out waiting for {what}. Output so far:\n{Plain}");
                await Task.Delay(50);
            }
        }
    }

    private static (PseudoConsoleSession Session, Capture Output) StartShell(string commandLine, string directory, int columns = 100, int rows = 30)
    {
        var session = new PseudoConsoleSession(new PseudoConsoleStartInfo { CommandLine = commandLine, WorkingDirectory = directory, Columns = columns, Rows = rows });
        var capture = new Capture();
        session.Output += (_, bytes) => capture.Add(bytes);
        session.Start();
        return (session, capture);
    }

    private static string Cmd => PseudoConsoleSession.Quote(Path.Join(Environment.SystemDirectory, "cmd.exe"));

    private static int Count(string text, string word) => Regex.Matches(text, Regex.Escape(word)).Count;

    private static IEnumerable<(string, Func<Task>)> TerminalCases() =>
    [
        Case("terminal.cmd.echo-resize-exit", async () =>
        {
            var folder = Temp("term-cmd");
            var (session, output) = StartShell(Cmd + " /Q /K prompt $P$G", folder);
            using (session)
            {
                Check(session.ProcessId > 0, "a process id");
                await output.WaitFor(text => text.Contains(Path.GetFileName(folder), StringComparison.OrdinalIgnoreCase), "the prompt in the folder");
                session.Write("echo hello\r");
                await output.WaitFor(text => Count(text, "hello") >= 2, "hello (the typed line and its output)");
                session.Resize(83, 27);
                Equal((83, 27), (session.Columns, session.Rows), "the new size");
                session.Write("mode con\r");
                await output.WaitFor(text => Regex.IsMatch(text, @"Columns:\s+83"), "mode con reporting 83 columns");
                Check(Regex.IsMatch(output.Plain, @"Lines:\s+27"), "and 27 lines");
                session.Write("exit 7\r");
                var code = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
                Equal(7, code, "the exit code");
                Check(session.HasExited, "exited");
            }
        }),
        Case("terminal.default-shell.echo", async () =>
        {
            var (commandLine, name) = PseudoConsoleSession.DefaultShell();
            Check(name is "pwsh" or "powershell" or "cmd", "a known shell: " + name);
            var folder = Temp("term-default");
            var (session, output) = StartShell(commandLine, folder);
            using (session)
            {
                var exited = 0;
                session.Exited += (_, _) => Interlocked.Increment(ref exited);
                session.Write("echo hello\r");
                await output.WaitFor(text => Count(text, "hello") >= 2, name + " echoing hello", 45);
                session.Write("exit\r");
                Equal(0, await session.Completion.WaitAsync(TimeSpan.FromSeconds(30)), name + " exits with 0");
                await Task.Delay(200);
                Equal(1, Volatile.Read(ref exited), "Exited is raised once");
            }
        }),
        Case("terminal.utf8-output", async () =>
        {
            var folder = Temp("term-utf8");
            var (session, output) = StartShell(Cmd + " /Q /K chcp 65001>nul", folder);
            using (session)
            {
                session.Write("echo grüße ✓ 日本\r");
                await output.WaitFor(text => Count(text, "grüße ✓ 日本") >= 2, "UTF-8 text round trip");
            }
        }),
        Case("terminal.dispose-ends-shell", async () =>
        {
            var (session, _) = StartShell(Cmd, Temp("term-dispose"));
            var id = session.ProcessId;
            session.Dispose();
            await Until(() =>
            {
                try { return System.Diagnostics.Process.GetProcessById(id).HasExited; }
                catch (ArgumentException) { return true; }
            }, "the shell to end after Dispose", 15);
            session.Write("ignored\r"); // no throw after dispose
            session.Dispose();          // twice is fine
        }),
        Case("terminal.start-info-checks", () =>
        {
            var error = false;
            try { _ = new PseudoConsoleSession(new PseudoConsoleStartInfo { CommandLine = " " }); }
            catch (ArgumentException) { error = true; }
            Check(error, "an empty command line is refused");
            Equal("\"C:\\Program Files\\x.exe\"", PseudoConsoleSession.Quote("C:\\Program Files\\x.exe"), "a path with a space is quoted");
            Equal("C:\\x.exe", PseudoConsoleSession.Quote("C:\\x.exe"), "no space, no quotes");
        }),
    ];
}
