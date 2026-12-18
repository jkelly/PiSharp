// Decision 0022: local binary discovery and safe cross-platform process start (including Windows .cmd/.bat CLI shims).
using System.Diagnostics;
using System.Text;

namespace PiSharp.Harnesses;

/// <summary>Finds locally installed harness CLIs on PATH or at an explicit override path.</summary>
public static class BinaryDiscovery
{
    private static readonly string[] WindowsExtensions = [".exe", ".cmd", ".bat", ".com"];

    /// <summary>Resolves <paramref name="overridePath"/> when given, else searches <c>PATH</c> for any name in <paramref name="names"/>.</summary>
    public static string? Resolve(string? overridePath, params string[] names)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            var trimmed = overridePath.Trim();
            if (File.Exists(trimmed)) return Path.GetFullPath(trimmed);
            if (OperatingSystem.IsWindows() && !Path.HasExtension(trimmed))
            {
                foreach (var ext in WindowsExtensions)
                    if (File.Exists(trimmed + ext)) return Path.GetFullPath(trimmed + ext);
            }
            return null;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var candidate in names)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            foreach (var dir in dirs.Where(Path.IsPathFullyQualified)) // H2: a relative PATH entry would name the current folder.
            {
                if (OperatingSystem.IsWindows())
                {
                    if (Path.HasExtension(candidate))
                    {
                        var full = Path.Combine(dir, candidate);
                        if (File.Exists(full)) return full;
                    }
                    else
                    {
                        foreach (var ext in WindowsExtensions)
                        {
                            var full = Path.Combine(dir, candidate + ext);
                            if (File.Exists(full)) return full;
                        }
                    }
                }
                else
                {
                    var full = Path.Combine(dir, candidate);
                    if (File.Exists(full)) return full;
                }
            }
        }
        return null;
    }

    /// <summary>Creates a <see cref="ProcessStartInfo"/> that runs <paramref name="executable"/> with <paramref name="arguments"/> over redirected UTF-8 stdio.
    /// On Windows, <c>.cmd</c>/<c>.bat</c> shims are launched via <c>cmd.exe /d /s /c</c> with safe quoting.</summary>
    public static ProcessStartInfo CreateStartInfo(string executable, IReadOnlyList<string> arguments, string? workingDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        var psi = new ProcessStartInfo
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (!string.IsNullOrWhiteSpace(workingDirectory)) psi.WorkingDirectory = workingDirectory;

        var ext = Path.GetExtension(executable);
        if (OperatingSystem.IsWindows() && (ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            // Security review 2026-12-17 (H2): COMSPEC only when fully qualified, else System32's cmd.exe; never a bare cmd.exe, which
            // Windows would look for in the current (project) folder first. The shim's own bare `node` is kept off the working folder too.
            psi.FileName = Environment.GetEnvironmentVariable("COMSPEC") is { Length: > 0 } comspec && Path.IsPathFullyQualified(comspec)
                ? comspec : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            psi.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
            var cmd = new StringBuilder();
            cmd.Append('"').Append(executable).Append('"');
            foreach (var arg in arguments)
            {
                cmd.Append(' ');
                cmd.Append(QuoteCmdArg(arg));
            }
            // /s strips outer quotes around the command string cleanly.
            psi.Arguments = $"/d /s /c \"{cmd}\"";
        }
        else
        {
            psi.FileName = executable;
            foreach (var arg in arguments) psi.ArgumentList.Add(arg);
        }
        return psi;
    }

    /// <summary>Runs <paramref name="executable"/> with <paramref name="arguments"/> (default <c>--version</c>) and returns the first non-empty output line.</summary>
    public static async Task<string?> ProbeVersionAsync(string executable, IReadOnlyList<string>? arguments = null, CancellationToken cancellationToken = default)
    {
        var psi = CreateStartInfo(executable, arguments ?? ["--version"]);
        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start()) return null;
            process.StandardInput.Close();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            var combined = string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
            foreach (var line in combined.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (line.Length > 0) return line.Length > 120 ? line[..120] : line;
            return null;
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            TryKillTree(process);
            return null;
        }
    }

    internal static void TryKillTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Process already exited or inaccessible.
        }
    }

    private static string QuoteCmdArg(string value)
    {
        if (value.Length == 0) return "\"\"";
        var needsQuotes = value.Any(ch => char.IsWhiteSpace(ch) || ch is '"' or '&' or '|' or '<' or '>' or '^' or '%' or '(' or ')');
        if (!needsQuotes) return value;
        return "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }
}
