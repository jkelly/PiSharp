// Pi 145f6b3a1f9239e82e587ad60a17290227ae1b55 (MIT): packages/durable/test/tools-path-utils.test.ts and v1.12.0 bash/read/powershell/coding-tools limits.
using System.Reflection;
using PiSharp.Durable;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Env;
using PiSharp.Durable.Tools;
using PiSharp.Durable.Tools.Env;
using static Program;
using static ToolRunner;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> ToolsPathUtilsCases() => ToolsPathUtilsTests.Cases();
}

internal static class ToolsPathUtilsTests
{
    private static readonly DurableContext Context = DurableContext.Background;

    private static JsonObjectValue Args(params (string Key, JsonValue Value)[] fields) =>
        JsonValue.Object(fields.Select(field => KeyValuePair.Create(field.Key, field.Value)));

    public class ExecInterceptProxy : DispatchProxy
    {
        public IExecutionEnv Inner { get; set; } = null!;
        public Func<ShellExecOptions?, Task<Result<ShellExecResult, ExecutionError>>> OnExec { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IExecutionEnv.ExecAsync)
                ? OnExec((ShellExecOptions?)args?[1])
                : targetMethod!.Invoke(Inner, args);

        public static IExecutionEnv Wrap(IExecutionEnv inner, Func<ShellExecOptions?, Task<Result<ShellExecResult, ExecutionError>>> onExec)
        {
            var proxy = Create<IExecutionEnv, ExecInterceptProxy>();
            var impl = (ExecInterceptProxy)(object)proxy;
            impl.Inner = inner;
            impl.OnExec = onExec;
            return proxy;
        }
    }

    private sealed class CallerFakeApi(IExecutionEnv env, ToolCaller caller, ShellOutputWindow? window, bool forceTruncated = false)
        : DelegatingToolExecutionApi(new FakeToolApi(env) { Window = window })
    {
        public override ToolCaller Caller => caller;
        public override RetainedOutput RetainedOutput() =>
            forceTruncated ? new RetainedOutput(new string('Z', 512), true) : base.RetainedOutput();
    }

    internal static IEnumerable<(string, Func<Task>)> Cases()
    {
        const string prefix = "sync1120.tools.";

        yield return Case(prefix + "path-utils.write-keeps-at-and-unicode-spaces", async () =>
        {
            var dir = Temp("path-utils-write");
            try
            {
                var env = new LocalExecutionEnv(dir);
                var atPath = await PathUtils.ResolveWriteToolPathAsync(env, "@literal.txt", Context);
                Equal(Path.GetFullPath(Path.Combine(dir, "@literal.txt")), atPath, "write keeps @");

                var nbspName = "file\u00A0name.txt";
                var nbspPath = await PathUtils.ResolveWriteToolPathAsync(env, nbspName, Context);
                Equal(Path.GetFullPath(Path.Combine(dir, nbspName)), nbspPath, "write keeps unicode spaces");
            }
            finally { await RemoveTempDirAsync(dir); }
        });

        yield return Case(prefix + "path-utils.read-resolves-exact-unicode-macos-and-file-urls", async () =>
        {
            var dir = Temp("path-utils-read");
            try
            {
                var env = new LocalExecutionEnv(dir);
                // Literal U+00A0 file is preferred as written.
                var literalNbsp = "exact\u00A0space.txt";
                (await env.WriteFileAsync(literalNbsp, "exact", Context)).GetOrThrow();
                var foundLiteral = await PathUtils.ResolveReadToolPathAsync(env, literalNbsp, Context);
                Equal(literalNbsp, foundLiteral.Spelling, "exact unicode space spelling");

                // Screenshot NNBSP before AM./PM. and curly apostrophe fallbacks.
                var screenshot = "Screenshot 10\u202FAM.png";
                (await env.WriteFileAsync(screenshot, "png", Context)).GetOrThrow();
                var foundShot = await PathUtils.ResolveReadToolPathAsync(env, "Screenshot 10 AM.png", Context);
                Equal(screenshot, foundShot.Spelling, "narrow no-break space AM fallback");

                var curly = "Capture d\u2019ecran.txt";
                (await env.WriteFileAsync(curly, "ok", Context)).GetOrThrow();
                var foundCurly = await PathUtils.ResolveReadToolPathAsync(env, "Capture d'ecran.txt", Context);
                Equal(curly, foundCurly.Spelling, "curly apostrophe fallback");

                // file:// URL segment fallback preserves drive colon and resolves NNBSP screenshot.
                var shotUrl = new Uri(Path.Combine(dir, "Screenshot 10 AM.png")).AbsoluteUri;
                var resolvedUrl = await PathUtils.ResolveReadToolPathAsync(env, shotUrl, Context);
                Check(resolvedUrl.AbsolutePath.Equals(Path.GetFullPath(Path.Combine(dir, screenshot)), StringComparison.Ordinal),
                    $"file:// URL fell back to screenshot: {resolvedUrl.AbsolutePath}");

                // Malformed file:// URL falls back cleanly as a regular path.
                var badUrl = "file:///%E0%A4%A";
                var resolvedBad = await PathUtils.ResolveReadToolPathAsync(env, badUrl, Context);
                Equal(badUrl, resolvedBad.Spelling, "malformed file:// URL spelling");
            }
            finally { await RemoveTempDirAsync(dir); }
        });

        yield return Case(prefix + "read-and-coding-tools-respect-custom-output-limits", () =>
        {
            var customRead = CodingTools.CreateReadTool(new ReadToolOptions { MaxLines = 15, MaxBytes = 4096 });
            Equal(15L, customRead.OutputLimits?.MaxLines, "read MaxLines");
            Equal(4096L, customRead.OutputLimits?.MaxBytes, "read MaxBytes");
            Check(customRead.Description.Contains("15 lines or 4KB", StringComparison.Ordinal), customRead.Description);

            var ext = CodingTools.CreateCodingTools(new ReadToolOptions { MaxLines = 25, MaxBytes = 8192 });
            var bash = ext.Tools!.Single(t => t.Name == "bash");
            Equal(25L, bash.OutputLimits?.MaxLines, "bash MaxLines");
            Equal(8192L, bash.OutputLimits?.MaxBytes, "bash MaxBytes");
            Equal(ToolOutputRetention.Tail, bash.OutputLimits?.Retain, "bash tail retention");
            Check(bash.Description.Contains("25 lines or 8KB", StringComparison.Ordinal), bash.Description);
        });

        yield return Case(prefix + "bash-timeout-message-includes-shell-exited-info", async () =>
        {
            var dir = Temp("bash-timeout-exited");
            try
            {
                var bash = CodingTools.CreateBashTool();
                var env = ExecInterceptProxy.Wrap(new LocalExecutionEnv(dir), _ =>
                    Task.FromResult(Result<ShellExecResult, ExecutionError>.Err(
                        new ExecutionError(ExecutionErrorCode.Timeout, "timed out") { Exited = new ExecutionExited(42, 350) })));
                var api = new CallerFakeApi(env, ToolCaller.Model, null);
                var err = await ThrowsAsync<TimeoutException>(
                    () => bash.Execute(Args(("command", "slow"), ("timeout", 2)), api, Context), "timeout");
                Equal("Command timed out after 2 seconds. The shell exited with code 42 after 0.4 seconds, but background processes it started kept writing output until the timeout.",
                    err.Message, "timeout message with exited");
            }
            finally { await RemoveTempDirAsync(dir); }
        });

        yield return Case(prefix + "bash-program-output-reads-spill-up-to-1mib", async () =>
        {
            var dir = Temp("bash-program-output");
            try
            {
                var local = new LocalExecutionEnv(dir);
                var bigText = new string('A', 60_000) + "\n" + new string('Z', 60_000);
                var spillPath = Path.Combine(dir, "spill.log");
                (await local.WriteFileAsync(spillPath, bigText, Context)).GetOrThrow();

                var env = ExecInterceptProxy.Wrap(local, _ =>
                    Task.FromResult(Result<ShellExecResult, ExecutionError>.Ok(new ShellExecResult(0, spillPath))));
                var bash = CodingTools.CreateBashTool(new BashToolOptions { MaxBytes = 1024, MaxLines = 100 });
                var window = new ShellOutputWindow(1024, 100, 1000, ToolOutput.ProgressBytesPerSecond);

                var toolsCallerApi = new CallerFakeApi(env, ToolCaller.Tools, window, forceTruncated: true);
                var toolsResult = await bash.Execute(Args(("command", "anything")), toolsCallerApi, Context);
                var toolsOut = (JsonObjectValue)toolsResult.StructuredOutput!;
                Equal(false, toolsOut["truncated"], "Tools caller gets full 120KB spill untruncated");
                Equal(bigText, ((JsonStringValue)toolsOut["output"]).Value, "Tools caller output matches whole spill");

                var modelCallerApi = new CallerFakeApi(env, ToolCaller.Model, window, forceTruncated: true);
                var modelResult = await bash.Execute(Args(("command", "anything")), modelCallerApi, Context);
                var modelOut = (JsonObjectValue)modelResult.StructuredOutput!;
                Equal(true, modelOut["truncated"], "Model caller keeps truncated flag");
                Check(((JsonStringValue)modelOut["output"]).Value.Length <= 1024, "Model caller kept tail only");
            }
            finally { await RemoveTempDirAsync(dir); }
        });

        yield return Case(prefix + "powershell-sets-telemetry-optout-unless-prepare-overrides", async () =>
        {
            var dir = Temp("ps-optout");
            try
            {
                string? capturedDefault = null;
                var env1 = ExecInterceptProxy.Wrap(new LocalExecutionEnv(dir), options =>
                {
                    capturedDefault = options?.Env?.GetValueOrDefault("POWERSHELL_TELEMETRY_OPTOUT");
                    return Task.FromResult(Result<ShellExecResult, ExecutionError>.Ok(new ShellExecResult(0, null)));
                });
                var ps1 = CodingTools.CreatePowerShellTool();
                await ps1.Execute(Args(("command", "echo hi")), new FakeToolApi(env1), Context);
                Equal("1", capturedDefault, "default POWERSHELL_TELEMETRY_OPTOUT=1");

                string? capturedOverride = null;
                var env2 = ExecInterceptProxy.Wrap(new LocalExecutionEnv(dir), options =>
                {
                    capturedOverride = options?.Env?.GetValueOrDefault("POWERSHELL_TELEMETRY_OPTOUT");
                    return Task.FromResult(Result<ShellExecResult, ExecutionError>.Ok(new ShellExecResult(0, null)));
                });
                var ps2 = CodingTools.CreatePowerShellTool(new PowerShellToolOptions
                {
                    Prepare = (exec, _, _) => { exec.Env["POWERSHELL_TELEMETRY_OPTOUT"] = "0"; return ValueTask.CompletedTask; },
                });
                await ps2.Execute(Args(("command", "echo hi")), new FakeToolApi(env2), Context);
                Equal("0", capturedOverride, "Prepare override preserved");
            }
            finally { await RemoveTempDirAsync(dir); }
        });
    }
}
