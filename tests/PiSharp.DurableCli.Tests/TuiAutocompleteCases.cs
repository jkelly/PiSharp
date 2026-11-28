// PiSharp-only: the durable TUI editor's '/' and '@' autocomplete popup (DurableAutocomplete), as pi's interactive mode editor shows it.
using PiSharp.Cli.Durable;
using static TuiTests;

internal static partial class Program
{
    private const string Tab = "\t";

    private static IEnumerable<(string, Func<Task>)> TuiAutocompleteCases() =>
    [
        Case("tui.autocomplete.slash-lists-commands", async () =>
        {
            await using var run = await TuiRun.Start(View([]));
            run.Send("/");
            // pi's autocompleteMaxVisible (5) rows: the first five commands.
            var screen = await run.WaitFor("Select model (opens selector UI)");
            foreach (var expected in new[] { "model", "agents", "tasks", "tier", "plan", "Switch the shown conversation", "[tier|none]" })
                Check(screen.Contains(expected, StringComparison.Ordinal), $"popup lacks {expected}:\n{screen}");
            // Only commands the durable TUI handles.
            Check(!screen.Contains("/login", StringComparison.Ordinal) && !screen.Contains("Resume a different session", StringComparison.Ordinal),
                "no interactive-only commands:\n" + screen);
            // Typing narrows the list; Tab completes the command.
            run.Send("co");
            await run.WaitFor("Compact the conversation");
            run.Send("\u007f\u007f");
            await run.WaitFor("Select model (opens selector UI)");
            run.Send("pl");
            await run.WaitUntil(text => !text.Contains("Select model (opens selector UI)", StringComparison.Ordinal), "the list narrowed");
            run.Send(Tab);
            await run.WaitUntil(text => text.Contains("/plan ", StringComparison.Ordinal) && !text.Contains("Toggle plan mode", StringComparison.Ordinal),
                "/plan completed");
            Equal(0, run.Controller.Calls.Count, "no call yet: " + string.Join("; ", run.Controller.Calls));
        }),

        Case("tui.autocomplete.model-arguments", async () =>
        {
            await using var run = await TuiRun.Start(View([]));
            run.Send("/model gp");
            var screen = await run.WaitFor("gpt-5");
            Check(screen.Contains("openai", StringComparison.Ordinal), "the provider shows:\n" + screen);
            run.Send(Tab);
            await run.WaitFor("/model openai/gpt-5");
            run.Send("\r");
            await run.Controller.WaitFor("setModel openai/gpt-5");
            await run.WaitUntil(text => !text.Contains("/model openai/gpt-5", StringComparison.Ordinal), "the editor cleared");
            // An unknown model sets nothing.
            await run.Submit("/model nope/missing");
            await Task.Delay(200);
            Equal("setModel openai/gpt-5", string.Join("; ", run.Controller.Calls), "no other call");
        }),

        Case("tui.autocomplete.at-file", async () =>
        {
            // pi's '@' search runs fd; without one on PATH there is nothing to show.
            var fd = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(dir => Path.Combine(dir, OperatingSystem.IsWindows() ? "fd.exe" : "fd")).FirstOrDefault(File.Exists);
            if (fd is null) { Console.Error.WriteLine("skip tui.autocomplete.at-file: no fd on PATH"); return; }
            var cwd = Temp("durable-tui-cwd");
            try
            {
                File.WriteAllText(Path.Combine(cwd, "zebra-notes.md"), "x");
                Directory.CreateDirectory(Path.Combine(cwd, "zeta-dir"));
                var view = View([]) with { Session = new DurableSessionInfo("session-1", "/sessions/session-1", cwd) };
                await using var run = await TuiRun.Start(view, fdPath: fd);
                // The provider with fd replaces the first one after startup.
                await Task.Delay(300);
                run.Send("read @ze");
                var screen = await run.WaitFor("zebra-notes.md");
                Check(screen.Contains("zeta-dir/", StringComparison.Ordinal), "the directory shows:\n" + screen);
                run.Send("b");
                await run.WaitUntil(text => !text.Contains("zeta-dir/", StringComparison.Ordinal), "the list narrowed");
                run.Send(Tab);
                await run.WaitFor("read @zebra-notes.md");
            }
            finally { try { Directory.Delete(cwd, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }),

        Case("tui.autocomplete.escape-closes-popup", async () =>
        {
            await using var run = await TuiRun.Start(View([]));
            run.Send("/");
            await run.WaitFor("Select model (opens selector UI)");
            run.Send(Escape);
            await run.WaitUntil(text => !text.Contains("Select model (opens selector UI)", StringComparison.Ordinal), "the popup closed");
            await Task.Delay(200);
            Equal(0, run.Controller.Calls.Count, "Escape closed the popup without aborting: " + string.Join("; ", run.Controller.Calls));
        }),
    ];
}
