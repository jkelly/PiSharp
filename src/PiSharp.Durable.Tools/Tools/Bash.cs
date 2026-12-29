// Pi f9a26365568127461c47a07a37dcb42c140a3ac5 (MIT): packages/durable/src/tools/bash.ts
// Timeouts stay in seconds as JavaScript numbers; messages print them as JavaScript does. Upstream's `prepare` may return a promise or
// nothing; here it returns a ValueTask. v1.2.0: a nonzero exit is an error result with an exit_code diagnostic instead of a throw, and both
// tools declare structuredOutputSchema and return {output, truncated, fullOutputPath?, exitCode} (upstream ShellStructuredOutput).
using PiSharp.Durable.Chord;
using PiSharp.Durable.Env;
using PiSharp.Durable.Internal;
using PiSharp.Durable.Internal.PiAi.Validation;

namespace PiSharp.Durable.Tools;

/// <summary>A command about to run, which <see cref="BashToolOptions.Prepare"/> may change: the script, its working directory and
/// environment (upstream <c>BashExecution</c>).</summary>
public sealed class BashExecution
{
    /// <summary>The script, with the tool's command prefix.</summary>
    public required string Command { get; set; }
    /// <summary>The working directory; starts as the environment's.</summary>
    public required string Cwd { get; set; }
    /// <summary>Variables set for the command; starts empty.</summary>
    public Dictionary<string, string> Env { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Whether the command starts from the environment's variables; starts true.</summary>
    public bool InheritEnv { get; set; } = true;
}

/// <summary>Changes a command before it runs, with the call's api and context (upstream <c>BashPrepare</c>).</summary>
public delegate ValueTask BashPrepare(BashExecution execution, IToolExecutionApi api, DurableContext context);

/// <summary>Options of <see cref="CodingTools.CreateBashTool"/> (upstream <c>BashToolOptions</c>).</summary>
public sealed record BashToolOptions
{
    /// <summary>Lines run before each command.</summary>
    public string? CommandPrefix { get; init; }
    /// <summary>Changes each command before it runs.</summary>
    public BashPrepare? Prepare { get; init; }
    /// <summary>Maximum lines retained to the model; default <see cref="Truncation.DefaultMaxLines"/>.</summary>
    public int? MaxLines { get; init; }
    /// <summary>Maximum bytes retained to the model; default <see cref="Truncation.DefaultMaxBytes"/>.</summary>
    public int? MaxBytes { get; init; }
}

/// <summary>Options of <see cref="CodingTools.CreatePowerShellTool"/> (upstream <c>PowerShellToolOptions</c>).</summary>
public sealed record PowerShellToolOptions
{
    /// <summary>Lines run before each command.</summary>
    public string? CommandPrefix { get; init; }
    /// <summary>Changes each command before it runs.</summary>
    public BashPrepare? Prepare { get; init; }
    /// <summary>PowerShell programs to try in order; default <c>pwsh</c>, then <c>powershell</c>. A program that cannot start is skipped.</summary>
    public IReadOnlyList<string>? Programs { get; init; }
    /// <summary>Maximum lines retained to the model; default <see cref="Truncation.DefaultMaxLines"/>.</summary>
    public int? MaxLines { get; init; }
    /// <summary>Maximum bytes retained to the model; default <see cref="Truncation.DefaultMaxBytes"/>.</summary>
    public int? MaxBytes { get; init; }
}

/// <summary>Upstream <c>createBashTool</c> and <c>createPowerShellTool</c>.</summary>
internal static class BashTool
{
    private const double MaxTimeoutSeconds = 2_147_483_647 / 1000.0;
    private const long ProgramOutputBytes = 1024 * 1024;

    private readonly record struct ShellLimits(int MaxLines, int MaxBytes);

    private static ShellLimits LimitsFor(int? maxLines, int? maxBytes) =>
        new(maxLines ?? Truncation.DefaultMaxLines, maxBytes ?? Truncation.DefaultMaxBytes);

    private static string OutputLine(ShellLimits limits) =>
        $"The output you see is truncated to last {limits.MaxLines} lines or {Truncation.FormatLimit(limits.MaxBytes)} (whichever is hit first). If truncated, full output is saved to a temp file.";

    /// <summary><c>obj({ command, timeout: opt(...) }, { open: true })</c> as pi-schema builds it, for <paramref name="shell"/>: open, as the
    /// tools accepted extra arguments when their schemas were TypeBox's.</summary>
    internal static JsonObjectValue ParametersFor(string shell) => (JsonObjectValue)JsonValue.Parse(
        """{"type":"object","properties":{"command":{"type":"string","description":""" + "\"" + shell +
        """ command to execute"},"timeout":{"type":"number","description":"Timeout in seconds (optional, no default timeout)"}},"required":["command"]}""");

    /// <summary>What a program that calls <c>bash</c> or <c>powershell</c> receives (upstream <c>shellStructuredOutputSchema</c>), as
    /// pi-schema builds it.</summary>
    internal static readonly JsonObjectValue StructuredOutputSchema = (JsonObjectValue)JsonValue.Parse(
        """{"type":"object","properties":{"output":{"type":"string","description":"Combined stdout and stderr, whole up to 1 MiB (or the tool's own byte limit, when higher). Longer output keeps its start and end around an omission marker; when the full output's file cannot be read, only its end."},"truncated":{"type":"boolean","description":"Whether `output` omits part of the command's output"},"fullOutputPath":{"type":"string","description":"File with the complete output, when it was spilled"},"exitCode":{"type":"number"}},"required":["output","truncated","exitCode"]}""");

    private static void ValidateTimeout(double? timeout)
    {
        if (timeout is not { } seconds) return;
        if (!double.IsFinite(seconds) || seconds <= 0) throw new ArgumentException("Invalid timeout: must be a finite number of seconds");
        if (seconds > MaxTimeoutSeconds) throw new ArgumentException($"Invalid timeout: maximum is {Js.NumberToString(MaxTimeoutSeconds)} seconds");
    }

    private static (string Command, double? Timeout) Arguments(JsonValue arguments)
    {
        var args = (JsonObjectValue)arguments;
        return (((JsonStringValue)args["command"]).Value,
            args.TryGetValue("timeout", out var timeout) && timeout is JsonNumberValue seconds ? seconds.Value : null);
    }

    /// <summary>The execution of one call: the command with its prefix, in the environment's working directory, then <c>prepare</c>.</summary>
    private static async Task<BashExecution> PrepareExecutionAsync(string command, string? commandPrefix, BashPrepare? prepare, IToolExecutionApi api,
        DurableContext context)
    {
        var execution = new BashExecution
        {
            Command = string.IsNullOrEmpty(commandPrefix) ? command : $"{commandPrefix}\n{command}",
            Cwd = ToolEnv.Require(api).Cwd,
        };
        if (prepare is not null) await prepare(execution, api, context).ConfigureAwait(false);
        return execution;
    }

    /// <summary>
    /// Runs each command form in turn until one starts, streaming output to <c>api.Output</c> within the retained window, and turns the result
    /// into the tool's result: a spill diagnostic, an error result for a nonzero exit, and a thrown error for a failure such as a timeout. The
    /// structured output has the output for programs (<c>programOutput</c>) and the exit code.
    /// </summary>
    private static async Task<ToolExecutionResult> RunCommandAsync(IReadOnlyList<ShellCommand> commands, BashExecution execution, double? timeout,
        ShellLimits limits, IToolExecutionApi api, DurableContext context)
    {
        var env = ToolEnv.Require(api);
        Result<ShellExecResult, ExecutionError>? last = null;
        foreach (var command in commands)
        {
            var result = await env.ExecAsync(command, new ShellExecOptions
            {
                Cwd = execution.Cwd,
                Env = execution.Env,
                InheritEnv = execution.InheritEnv,
                Timeout = timeout,
                OnOutput = (text, _, info) => api.Output(text, info.Skipped),
                Spill = new ShellSpillOptions(limits.MaxBytes, limits.MaxLines),
                // An environment may then omit output outside the retained tail and report the omission.
                Window = api.OutputWindow,
            }, context).ConfigureAwait(false);
            last = result;
            // A program that could not start produced no output; the next form may.
            if (result.IsOk || result.Error.Code != ExecutionErrorCode.SpawnError) break;
        }
        if (last is not { } outcome) throw new InvalidOperationException("No command to run");
        var spillPath = outcome.IsOk ? outcome.Value.SpillPath : outcome.Error.SpillPath;
        if (spillPath is not null) api.Diagnostic(new ToolDiagnostic(ToolDiagnosticSeverity.Info, $"Full output: {spillPath}", "full_output"));
        if (!outcome.IsOk)
        {
            var error = outcome.Error;
            if (error.Code == ExecutionErrorCode.Aborted && context.IsCancellationRequested) throw error;
            if (error.Code == ExecutionErrorCode.Timeout) throw new TimeoutException(TimeoutMessage(timeout, error.Exited));
            if (error.Code == ExecutionErrorCode.Aborted) throw new OperationCanceledException("Command aborted");
            throw error;
        }
        var exitCode = outcome.Value.ExitCode;
        var output = await ProgramOutputAsync(env, spillPath, api, context).ConfigureAwait(false);
        var structuredOutput = new RecordJson.Writer()
            .Add("output", output.Text)
            .Add("truncated", output.Truncated)
            .Add("fullOutputPath", spillPath)
            .Number("exitCode", exitCode)
            .Build();
        if (exitCode == 0) return new ToolExecutionResult { StructuredOutput = structuredOutput };
        var exited = new ToolDiagnostic(ToolDiagnosticSeverity.Error, $"Command exited with code {exitCode}", "exit_code");
        return new ToolExecutionResult { StructuredOutput = structuredOutput, IsError = true, Diagnostics = [exited] };
    }

    private readonly record struct ProgramOutput(string Text, bool Truncated);

    private static async Task<ProgramOutput> ProgramOutputAsync(IExecutionEnv env, string? spillPath, IToolExecutionApi api, DurableContext context)
    {
        var retained = api.RetainedOutput();
        var window = api.OutputWindow;
        if (!retained.Truncated || spillPath is null || api.Caller == ToolCaller.Model || window is null)
            return new ProgramOutput(retained.Text, retained.Truncated);
        var spilled = await ReadSpillAsync(env, spillPath, Math.Max(ProgramOutputBytes, window.MaxBytes), context).ConfigureAwait(false);
        context.ThrowIfCancellationRequested();
        return spilled ?? new ProgramOutput(retained.Text, retained.Truncated);
    }

    private static async Task<ProgramOutput?> ReadSpillAsync(IExecutionEnv env, string path, long maxBytes, DurableContext context)
    {
        var opened = await env.OpenBinaryReaderAsync(path, null, context).ConfigureAwait(false);
        if (!opened.IsOk) return null;
        var reader = opened.Value;
        try
        {
            var info = await reader.InfoAsync(context).ConfigureAwait(false);
            if (!info.IsOk) return null;
            var size = info.Value.Size;
            if (size <= maxBytes)
            {
                var whole = await ReadAllAsync(reader, 0, size, context).ConfigureAwait(false);
                if (whole is null) return null;
                var stream = new StreamDecoder();
                return new ProgramOutput(ToolOutput.SanitizeOutput(stream.Decode(whole) + stream.Finish()), false);
            }
            var half = maxBytes / 2;
            var head = await ReadAllAsync(reader, 0, half, context).ConfigureAwait(false);
            var tail = head is null ? null : await ReadAllAsync(reader, size - half, half, context).ConfigureAwait(false);
            if (head is null || tail is null) return null;
            var start = 0;
            while (start < 3 && start < tail.Length && (tail[start] & 0xc0) == 0x80) start++;
            var first = ToolOutput.SanitizeOutput(new StreamDecoder().Decode(head));
            var last = ToolOutput.SanitizeOutput(Utf8Decoding.Decode(Utf8Decoding.RangeDecoder(), tail.AsSpan(start), flush: true));
            var omitted = size - 2 * half + start;
            return new ProgramOutput($"{first}\n\n[... {omitted} bytes omitted ...]\n\n{last}", true);
        }
        finally
        {
            await reader.CloseAsync(context).ConfigureAwait(false);
        }
    }

    private static async Task<byte[]?> ReadAllAsync(IBinaryReader reader, long offset, long length, DurableContext context)
    {
        var read = await reader.ReadAsync(offset, length, context).ConfigureAwait(false);
        return read.IsOk && read.Value.Length == length ? read.Value : null;
    }

    private static string TimeoutMessage(double? timeout, ExecutionExited? exited)
    {
        var timedOut = $"Command timed out after {Js.NumberToString(timeout ?? double.NaN)} seconds";
        if (exited is null) return timedOut;
        var afterSeconds = Math.Round(exited.AfterMs / 100.0) / 10.0;
        return $"{timedOut}. The shell exited with code {exited.ExitCode} after {Js.NumberToString(afterSeconds)} seconds, but background processes it started kept writing output until the timeout.";
    }

    /// <summary>
    /// Runs a command through the environment's shell. Its output streams to <c>api.Output</c>, where the Harness keeps the tail within the
    /// limits (<see cref="BashToolOptions.MaxLines"/>, <see cref="BashToolOptions.MaxBytes"/>; the defaults without them); the result content
    /// is that retained output. The retained window goes to the environment, which may omit output outside it and report how much it omitted, so
    /// dropped counts stay exact. Output beyond the limits is spilled to a file whose path is reported as a diagnostic. A nonzero exit is an
    /// error result with the exit code; a timeout throws, which makes an error result that still carries the output and diagnostics.
    /// </summary>
    public static ToolRegistration CreateBash(BashToolOptions? options)
    {
        var limits = LimitsFor(options?.MaxLines, options?.MaxBytes);
        return Define.Tool(new ToolRegistration
        {
            Name = "bash",
            Description = $"Execute a bash command in the current working directory. Returns combined stdout and stderr. {OutputLine(limits)} Optionally provide a timeout in seconds.",
            Parameters = ParametersFor("Bash"),
            StructuredOutputSchema = StructuredOutputSchema,
            OutputLimits = new ToolOutputLimits { MaxLines = limits.MaxLines, MaxBytes = limits.MaxBytes, Retain = ToolOutputRetention.Tail },
            Execute = async (arguments, api, context) =>
            {
                var (command, timeout) = Arguments(arguments);
                ValidateTimeout(timeout);
                var execution = await PrepareExecutionAsync(command, options?.CommandPrefix, options?.Prepare, api, context).ConfigureAwait(false);
                return await RunCommandAsync([execution.Command], execution, timeout, limits, api, context).ConfigureAwait(false);
            },
        });
    }

    /// <summary>Output in UTF-8 whatever the console's code page, as the coding agent's <c>powershell</c> tool does.</summary>
    private const string Utf8Output = "try { [Console]::OutputEncoding=[System.Text.Encoding]::UTF8 } catch {}";
    private static readonly string[] PowerShellArgs = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command"];

    /// <summary>
    /// Runs a PowerShell command, like <c>bash</c> but through PowerShell instead of the environment's shell: <c>pwsh</c> (PowerShell 7),
    /// else Windows PowerShell, started directly with the command as an argument, so no other shell parses it. PowerShell 7 telemetry is off
    /// unless <see cref="PowerShellToolOptions.Prepare"/> set <c>POWERSHELL_TELEMETRY_OPTOUT</c>.
    /// </summary>
    public static ToolRegistration CreatePowerShell(PowerShellToolOptions? options)
    {
        var programs = options?.Programs?.ToArray() ?? ["pwsh", "powershell"];
        var limits = LimitsFor(options?.MaxLines, options?.MaxBytes);
        return Define.Tool(new ToolRegistration
        {
            Name = "powershell",
            Description = $"Execute a PowerShell command in the current working directory. Returns combined stdout and stderr. {OutputLine(limits)} Optionally provide a timeout in seconds.",
            Parameters = ParametersFor("PowerShell"),
            StructuredOutputSchema = StructuredOutputSchema,
            OutputLimits = new ToolOutputLimits { MaxLines = limits.MaxLines, MaxBytes = limits.MaxBytes, Retain = ToolOutputRetention.Tail },
            Execute = async (arguments, api, context) =>
            {
                var (command, timeout) = Arguments(arguments);
                ValidateTimeout(timeout);
                var execution = await PrepareExecutionAsync(command, options?.CommandPrefix, options?.Prepare, api, context).ConfigureAwait(false);
                var script = $"{Utf8Output}\n{execution.Command}";
                var commands = programs.Select(program => ShellCommand.FromArgv([program, .. PowerShellArgs, script])).ToList();
                var env = new Dictionary<string, string>(execution.Env, StringComparer.Ordinal);
                env.TryAdd("POWERSHELL_TELEMETRY_OPTOUT", "1");
                var prepared = new BashExecution { Command = execution.Command, Cwd = execution.Cwd, Env = env, InheritEnv = execution.InheritEnv };
                return await RunCommandAsync(commands, prepared, timeout, limits, api, context).ConfigureAwait(false);
            },
        });
    }
}
