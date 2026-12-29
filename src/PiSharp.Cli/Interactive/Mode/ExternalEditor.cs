// Pi f9a26365568127461c47a07a37dcb42c140a3ac5 (MIT): coding-agent/src/modes/interactive/external-editor.ts.
using System.Diagnostics;
using System.Text;

namespace PiSharp.Cli.Interactive.Mode;

/// <summary>Source ExternalEditorOptions: the editor command (split on spaces, as upstream does) and the text to edit.</summary>
internal sealed record ExternalEditorOptions(string Command, string Content);

/// <summary>Source ExternalEditorResult: <c>{ status: "complete", content }</c> or <c>{ status: "failed", message }</c>, the message
/// telling the user why the prompt is unchanged.</summary>
internal sealed record ExternalEditorResult(string Status, string? Content = null, string? Message = null)
{
    public static ExternalEditorResult Complete(string content) => new("complete", content);
    public static ExternalEditorResult Failed(string message) => new("failed", Message: message);
}

/// <summary>Runs the editor with the terminal handed over (stdio inherited) and returns its exit code, or null when it could not
/// be started (Node's <c>"error"</c> event). <paramref name="useShell"/> mirrors <c>spawn(..., { shell: process.platform === "win32" })</c>.
/// .NET has no signal for a killed child (it reports 128 + the signal number on Unix), so where upstream reports the signal's name
/// PiSharp reports that code.</summary>
internal delegate Task<int?> ExternalEditorProcessRunner(string editor, IReadOnlyList<string> arguments, bool useShell);

internal static class ExternalEditor
{
    /// <summary>Leaves the transcript in terminal scrollback while the external editor owns the terminal.</summary>
    public static void StopForExternalEditor(PiSharp.Tui.Pi.ITui tui)
    {
        if (tui.Mode == PiSharp.Tui.Pi.TuiMode.Regular)
        {
            tui.Stop();
            return;
        }
        tui.Stop(preserveScreen: true);
        var transcript = new PiSharp.Tui.Pi.TuiMainScreen(tui.Terminal, tui.Loop, tui.ShowHardwareCursor);
        if (tui is PiSharp.Tui.Pi.Container root)
            foreach (var child in root.Children) transcript.AddChild(child);
        transcript.RenderNow(force: true);
        transcript.Stop();
    }

    /// <summary>editInExternalEditor({ command, content }).</summary>
    public static Task<ExternalEditorResult> EditInExternalEditorAsync(string command, string content,
        ExternalEditorProcessRunner? processRunner = null, TextWriter? output = null) =>
        EditInExternalEditorAsync(new ExternalEditorOptions(command, content), processRunner, output);

    /// <summary>Source editInExternalEditor: writes the content to <c>prompt.md</c> in a private <c>pi-editor-*</c> temporary
    /// directory, runs the editor on it, and reads it back (BOM stripped, one trailing newline removed) when the editor exits 0.
    /// An editor that cannot be launched or exits otherwise fails with a message for the user. The directory is always removed.
    /// <paramref name="output"/> receives the launch notice (default: standard output).</summary>
    public static async Task<ExternalEditorResult> EditInExternalEditorAsync(ExternalEditorOptions options,
        ExternalEditorProcessRunner? processRunner = null, TextWriter? output = null)
    {
        // mkdtempSync(join(tmpdir(), "pi-editor-")): CreateTempSubdirectory creates it with mode 0700 on Unix.
        string? directory = null;
        try
        {
            directory = Directory.CreateTempSubdirectory("pi-editor-").FullName;
            var filePath = Path.Join(directory, "prompt.md");
            await File.WriteAllTextAsync(filePath, options.Content, new UTF8Encoding(false)).ConfigureAwait(false);
            var parts = options.Command.Split(' ');
            var editor = parts[0];
            var editorArgs = parts.Skip(1).ToList();
            var writer = output ?? Console.Out;
            writer.Write($"Launching external editor: {options.Command}\nPi will resume when the editor exits.\n");
            writer.Flush();

            // Upstream avoids spawnSync on Windows so libuv's console read does not race the editor for console input; the
            // default runner waits for the child asynchronously the same way. The editor inherits pi's cwd so project-relative paths
            // and editor features keep working; a cwd Windows rejects (over MAX_PATH, or WSL's \\wsl.localhost\... path for a Windows
            // editor) is not worked around: the failure is reported instead (#11592).
            int? exitCode;
            try { exitCode = await (processRunner ?? RunProcess)(editor, [.. editorArgs, filePath], OperatingSystem.IsWindows()).ConfigureAwait(false); }
            catch (Exception) { exitCode = null; }

            if (exitCode is not { } code) return ExternalEditorResult.Failed($"Failed to launch external editor: {options.Command}");
            if (code != 0) return ExternalEditorResult.Failed($"External editor exited with code {code}; prompt unchanged");

            var content = StripBom(await File.ReadAllTextAsync(filePath, new UTF8Encoding(false)).ConfigureAwait(false));
            return ExternalEditorResult.Complete(content.EndsWith('\n') ? content[..^1] : content);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return ExternalEditorResult.Failed($"External editor failed: {error.Message}; prompt unchanged");
        }
        finally
        {
            try { if (directory is not null) Directory.Delete(directory, recursive: true); }
            catch (Exception)
            {
                // Cleanup is best effort.
            }
        }
    }

    private static string StripBom(string text) => text.Length > 0 && text[0] == '﻿' ? text[1..] : text;

    /// <summary>The default runner: Node's <c>spawn</c> with <c>stdio: "inherit"</c>. With <paramref name="useShell"/> the command
    /// line is joined with spaces and run through <c>%ComSpec% /d /s /c "..."</c>, as Node does for <c>shell: true</c> on Windows;
    /// otherwise the editor is started directly with the arguments.</summary>
    public static async Task<int?> RunProcess(string editor, IReadOnlyList<string> arguments, bool useShell)
    {
        var startInfo = new ProcessStartInfo { UseShellExecute = false };
        if (useShell)
        {
            var commandLine = string.Join(' ', [editor, .. arguments]);
            // Security review 2026-12-17 (H2): an absolute cmd.exe, never a bare name Windows would look for in the current folder.
            startInfo.FileName = PiSharp.Cli.Mcp.WindowsCommand.CommandShell(Environment.GetEnvironmentVariable("ComSpec"));
            startInfo.Arguments = $"/d /s /c \"{commandLine}\"";
            // ...and cmd.exe looks the editor up on PATH, not in the project folder first.
            startInfo.Environment[PiSharp.Cli.Mcp.WindowsCommand.NoCurrentDirectoryVariable] = "1";
        }
        else foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        Process process;
        try
        {
            // Node's spawn finds a bare editor name on PATH (execvp); .NET would try the current folder first (security review
            // 2026-12-17, H2).
            if (!useShell) startInfo.FileName = PiSharp.Cli.Pi.ProgramPath.Require(editor);
            process = Process.Start(startInfo) ?? throw new InvalidOperationException("Process did not start.");
        }
        catch (Exception)
        {
            return null;
        }
        using (process)
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            // A child killed by a signal has no exit code in Node (its signal is reported); .NET reports 128 + signal on Unix.
            return process.ExitCode;
        }
    }
}
