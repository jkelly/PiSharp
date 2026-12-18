// Pi 06a466935536f8c9bcacb2d5efc0fc021be1bdff (MIT): packages/coding-agent/src/main.ts (main, resolveAppMode, createSessionManager,
// resolveSessionPath, validateForkFlags, validateSessionIdFlags, buildSessionOptions, reportDiagnostics, isTruthyEnvFlag),
// packages/coding-agent/src/cli/setup.ts and packages/coding-agent/src/core/output-guard.ts.
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.Cli.Commands;
using PiSharp.Cli.Extensions.Pi;
using PiSharp.Cli.Prompts;
using PiSharp.Cli.Settings;
using PiSharp.Cli.Skills;
using PiSharp.CodingAgent.Resources;
using PiSharp.CodingAgent.Resources.Skills;

namespace PiSharp.Cli.Pi;

internal enum PiAppMode { Interactive, Print, Json, Rpc }

/// <summary>The non-interactive session choice for <c>--resume</c> (IMPL-I replaces it with the picker): the cwd's sessions and all
/// sessions, returning the chosen file or null for none.</summary>
internal delegate Task<string?> PiSessionSelector(ImmutableArray<PiSessionInfo> current, Func<ImmutableArray<PiSessionInfo>> all, CancellationToken cancellationToken);

/// <summary>The process the Pi entry runs in. Production uses the real console, environment and directories; tests substitute them.</summary>
internal sealed record PiHost
{
    internal string? ProgramResumeToken { get; init; }
    internal required string Cwd { get; init; }
    /// <summary>The process's working directory no longer exists (<see cref="PiCommand.ReadCwd"/> found none); <see cref="Cwd"/> is
    /// empty and every command but <c>auth</c> ends with main.ts's error.</summary>
    internal bool CwdMissing { get; init; }
    internal required string Home { get; init; }
    internal required Func<string, string?> GetEnvironment { get; init; }
    internal Action<string, string?> SetEnvironment { get; init; } = (_, _) => { };
    /// <summary>Observes the RPC mode's owned background catalog refresh.</summary>
    internal Action<Task>? CatalogRefreshStarted { get; init; }
    internal required TextWriter Stdout { get; init; }
    internal required TextWriter Stderr { get; init; }
    internal TextReader Stdin { get; init; } = TextReader.Null;
    internal bool StdinIsTty { get; init; } = true;
    internal bool StdoutIsTty { get; init; } = true;
    internal bool Color { get; init; }
    internal required LiveSessionRuntime LiveRuntime { get; init; }
    internal Func<string, PiSharp.Cli.Mcp.McpSessionHost?> CreateMcpHost { get; init; } = _ => null;
    /// <summary>Raw streams for <c>--mode rpc</c> (the dispatcher owns framing).</summary>
    internal Func<Stream>? OpenRpcInput { get; init; }
    internal Func<Stream>? OpenRpcOutput { get; init; }
    /// <summary>Interactive mode (IMPL-I): runs the terminal frontend over the session the arguments describe.</summary>
    internal Func<string[], PiEntryOptions, CancellationToken, Task<int>>? RunInteractive { get; init; }
    internal PiProjectTrustPrompt? TrustPrompt { get; init; }
    internal PiSessionSelector? SelectSession { get; init; }
    /// <summary>Source promptForMissingSessionCwd (interactive mode): the prompt text and the current cwd; the cwd to continue in, or
    /// null when cancelled.</summary>
    internal Func<string, string, CancellationToken, Task<string?>>? PromptMissingSessionCwd { get; init; }
    internal Func<string, string, CancellationToken, Task<MissingSessionCwdChoice?>>? ChooseMissingSessionCwd { get; init; }
    /// <summary>Extensions loaded before project trust is resolved (IMPL-E: user and CLI extensions); their project_trust and
    /// resources_discover handlers take part in the run. Null without extensions.</summary>
    internal Func<string, CancellationToken, Task<PiLoadedExtensions?>>? LoadExtensions { get; init; }
    /// <summary>Programmatic runtime collaborators for embedded hosts; null retains the normal verified installer.</summary>
    internal string? PiModules { get; init; }
    internal bool UseCompatibilityModules { get; init; }
    /// <summary>The host's termination signals. Embedded hosts may supply their own cancellation token instead.</summary>
    internal Func<ShutdownSignals>? Signals { get; init; }
    /// <summary>The HTTP handler and base URL of rg/fd release downloads (tools-manager.ts; a fake release server in tests).</summary>
    internal Func<HttpMessageHandler>? ToolsHttp { get; init; }
    internal string ToolsReleaseBase { get; init; } = "https://github.com";
    /// <summary>The pinned releases and archive hashes of those downloads (PiToolsManager.PinnedReleases; the fake server's in tests).</summary>
    internal IReadOnlyDictionary<(string Tool, string Target), PiToolsManager.ToolPin>? ToolsPins { get; init; }
    /// <summary>PI_TIMING startup timings (IMPL-G's StartupTimings); disabled by default.</summary>
    internal PiSharp.CodingAgent.Diagnostics.StartupTimings Timings { get; init; } = new(false);
    /// <summary>Source promptConfirm on stdin/stdout.</summary>
    internal Func<string, CancellationToken, Task<bool>>? Confirm { get; init; }
    internal string? ApplicationDirectory { get; init; }
    internal Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;
    /// <summary>The <c>config</c> command's resource selector (IMPL-I's TUI); without one the command reports that it needs the UI.</summary>
    internal PiSharp.Cli.Packages.PiPackageConfigSelector? ConfigSelector { get; init; }
    /// <summary>The child processes package commands and package resolution run (npm, git), given the host's stdout and stderr; null
    /// runs the user's own tools with this process's environment.</summary>
    internal Func<TextWriter, TextWriter, PiSharp.Cli.Packages.PiPackageProcesses>? PackageProcesses { get; init; }
    /// <summary>Adjusts the <c>mcp</c> command's collaborators (tests: fake channels and stores); null keeps the defaults.</summary>
    internal Func<McpCommandOptions, McpCommandOptions>? ConfigureMcp { get; init; }
    /// <summary>The release check of <c>pisharp update</c> with a configured self-update command (tests: a fake NuGet); null uses the
    /// shared client and <see cref="PiSharp.Cli.Interactive.Mode.Utilities.VersionCheck.DefaultNuGetBaseUrl"/>.</summary>
    internal HttpMessageInvoker? VersionCheckHttp { get; init; }
    internal string? NuGetBaseUrl { get; init; }
}

/// <summary>An exit decided by the entry after its messages were written.</summary>
internal sealed class PiExit(int code) : Exception { internal int Code { get; } = code; }

/// <summary>The Pi-compatible command line (plain <c>pisharp</c>, <c>-p</c>, <c>--mode json|rpc</c>) over PiSharp's session host.</summary>
internal static class PiCommand
{
    private static readonly string[] PackageCommands = ["install", "remove", "uninstall", "update", "list", "config"];

    /// <summary>Source isTruthyEnvFlag.</summary>
    internal static bool IsTruthyEnvFlag(string? value) =>
        !string.IsNullOrEmpty(value) && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("yes", StringComparison.OrdinalIgnoreCase));

    /// <summary>http-dispatcher.ts applyHttpProxySettings: the global httpProxy fills HTTP_PROXY and HTTPS_PROXY when they are unset.</summary>
    private static void ApplyHttpProxy(PiHost host, JsonObject global)
    {
        if (global["httpProxy"] is JsonValue proxyValue && proxyValue.TryGetValue<string>(out var proxy) && PiArgs.JsTrim(proxy) is { Length: > 0 } trimmedProxy)
            foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY" })
                if (host.GetEnvironment(name) is null) host.SetEnvironment(name, trimmedProxy);
    }

    internal const string DeletedCwdMessage = "Error: The current working directory no longer exists. Change to an existing directory and try again.";

    /// <summary>Source main.ts (Pi 1.5.0): the first <c>process.cwd()</c>, null when the directory no longer exists (ENOENT, which .NET
    /// reports as a missing file or directory on Linux and macOS; Windows does not let a process's directory be deleted). Other errors
    /// propagate.</summary>
    internal static string? ReadCwd(Func<string> read)
    {
        try { return read(); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    internal static async Task<int> RunAsync(string[] args, PiHost host, CancellationToken cancellationToken)
    {
        try { return await RunCoreAsync(args, host, cancellationToken).ConfigureAwait(false); }
        catch (PiExitWithMessage exit)
        {
            await Line(host.Stderr, host.Color ? Red + exit.Message + "\u001b[39m" : exit.Message).ConfigureAwait(false);
            await host.Stdout.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            return exit.Code;
        }
        catch (PiExit exit)
        {
            await host.Stdout.FlushAsync(CancellationToken.None).ConfigureAwait(false); await host.Stderr.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            return exit.Code;
        }
    }

    private static async Task<int> RunCoreAsync(string[] args, PiHost host, CancellationToken token)
    {
        var err = host.Stderr; var color = host.Color;
        if (host.GetEnvironment("OSC7577_TOKEN") is { } resumeToken)
        {
            host.SetEnvironment("OSC7577_TOKEN", null);
            if (resumeToken.Length > 0) host = host with { ProgramResumeToken = resumeToken };
        }
        if (!PiArgs.TakeAgentDir(ref args, out var profile))
        { await Error("--agent-dir requires a directory"); return 1; }
        if (profile is not null)
        {
            var dir = PiPaths.ResolvePath(profile, host.Cwd, host.Home);
            host.SetEnvironment(PiConfig.EnvAgentDir, dir);
            host = host with { LiveRuntime = host.LiveRuntime with { AuthPath = Path.Join(dir, "auth.json"), ModelsPath = Path.Join(dir, "models.json") } };
        }
        // cli/setup.ts: child processes see that they run under the agent.
        host.SetEnvironment("PI_CODING_AGENT", "true");
        host.SetEnvironment("AI_AGENT", "pi");
        var offline = args.Contains("--offline") || IsTruthyEnvFlag(host.GetEnvironment("PI_OFFLINE"));
        if (offline) { host.SetEnvironment("PI_OFFLINE", "1"); host.SetEnvironment("PI_SKIP_VERSION_CHECK", "1"); }
        if (args.Length > 0 && args[0] == "auth") return await PiAuthCommand.RunAsync(args, host, token).ConfigureAwait(false);
        if (host.CwdMissing) { await Line(err, Paint(Red, DeletedCwdMessage)).ConfigureAwait(false); return 1; }
        // main.ts: the bootstrap settings (project untrusted) apply the global httpProxy before the package, config and mcp commands.
        ApplyHttpProxy(host, PiSettings.Load(host.Cwd, PiPaths.AgentDirectory(host.GetEnvironment, host.Home), projectTrusted: false).Global);
        if (args.Length > 0 && PackageCommands.Contains(args[0]))
            return await PiSharp.Cli.Packages.PiPackageCommands.RunAsync(args, host, token).ConfigureAwait(false) ??
                await PiSharp.Cli.Packages.PiPackageCommands.RunConfigAsync(args, host, token).ConfigureAwait(false) ?? 1;
        // Decision 0005: `durable [--continue|-c]` runs the experimental durable agent (Pi v1.1.0 experimental/durable/main.ts, which ran from
        // source with no pi subcommand; upstream deleted it in v1.2.0 and PiSharp keeps it as a PiSharp-only mode). Listed in --help as
        // experimental since 1.2.0.1.
        if (args.Length > 0 && args[0] == "durable") return await PiSharp.Cli.Durable.DurableMain.RunAsync(args[1..], host, token).ConfigureAwait(false);
        // main.ts: `mcp` runs runMcpCommand(args.slice(1), { cwd, agentDir }) after that setup, before the main argument parser.
        if (args.Length > 0 && args[0] == "mcp")
        {
            var mcpAgentDir = PiPaths.AgentDirectory(host.GetEnvironment, host.Home);
            var mcpOptions = new McpCommandOptions(host.Cwd, mcpAgentDir)
            {
                HomeDirectory = host.Home, Environment = host.GetEnvironment, IsProjectTrusted = PiProjectTrust.CreateResolver(mcpAgentDir, host.Home)
            };
            var mcpCode = await McpCommand.RunAsync(args[1..], host.Stdout, host.Stderr, host.ConfigureMcp?.Invoke(mcpOptions) ?? mcpOptions, token).ConfigureAwait(false);
            await host.Stdout.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            return mcpCode;
        }

        host.Timings.ResetTimings();
        var parsed = PiArgs.Parse(args);
        if (parsed.Diagnostics.Count > 0)
        {
            foreach (var diagnostic in parsed.Diagnostics)
                await Line(err, Paint(diagnostic.Type == "error" ? Red : Yellow, $"{(diagnostic.Type == "error" ? "Error" : "Warning")}: {diagnostic.Message}")).ConfigureAwait(false);
            if (parsed.Diagnostics.Any(diagnostic => diagnostic.Type == "error")) return 1;
        }
        if (parsed.Version) { await Line(host.Stdout, PiConfig.Version).ConfigureAwait(false); return 0; }
        if (parsed.Export is { } exportPath) return await PiExport.RunAsync(exportPath, parsed.Messages.FirstOrDefault(), host, token).ConfigureAwait(false);

        var appMode = ResolveAppMode(parsed, host.StdinIsTty, host.StdoutIsTty);
        // Pi faac585884ae2c013a6b1400f3e9e77f10b34bac main.ts (#11264): interactive mode installs and refreshes packages again on /reload
        // while the TUI draws on the terminal, where git and npm output would corrupt its screen. Their output is captured there, and
        // until the TUI starts each install is announced on stderr instead. The other modes keep live output on stderr.
        var packageRun = new PiSharp.Cli.Packages.PiPackageRunOutput(appMode == PiAppMode.Interactive
            ? PiSharp.Cli.Packages.PiPackageCommandOutput.Capture : PiSharp.Cli.Packages.PiPackageCommandOutput.Inherit, err, color);
        if (parsed.Mode == PiOutputMode.Rpc && parsed.FileArgs.Count > 0) { await Error("@file arguments are not supported in RPC mode").ConfigureAwait(false); return 1; }
        ValidateForkFlags(parsed);
        ValidateSessionIdFlags(parsed);

        host.Timings.Time("parseArgs");
        var cwd = host.Cwd; var home = host.Home;
        var agentDir = PiPaths.AgentDirectory(host.GetEnvironment, home);
        // Source isPlainRuntimeMetadataCommand/takeOverStdout: outside interactive mode (and plain --help/--list-models) console output
        // goes to stderr, so the mode's stdout stays clean.
        var plainMetadata = !parsed.Print && parsed.Mode is null && (parsed.Help || parsed.ListModels is not null);
        var console = appMode == PiAppMode.Interactive || plainMetadata ? host.Stdout : err;
        var migrations = PiMigrations.Run(cwd, agentDir);
        foreach (var message in migrations.Messages) await Line(console, message).ConfigureAwait(false);
        // Source startupSettingsManager: SettingsManager.create(cwd, agentDir) reads the project layer (projectTrusted defaults to true).
        host.Timings.Time("runMigrations");
        var startupSettings = PiSettings.Load(cwd, agentDir, projectTrusted: true);
        var startupDiagnostics = startupSettings.DrainDiagnostics();
        ApplyHttpProxy(host, startupSettings.Global);

        if (parsed.Help)
        {
            // main.ts: help prints after the runtime loaded the extensions (no trust prompt in this pass), listing their flags; the
            // diagnostics reported first include the runtime's (a configured package that failed to install).
            IReadOnlyList<PiExtensionFlag>? helpFlags = null;
            PiDiagnostic[] helpDiagnostics = [];
            if (host.LoadExtensions is null)
            {
                // main.ts createRuntime: the saved decision comes before auto-trust.
                var helpTrusted = parsed.ProjectTrustOverride ?? new ProjectTrustStore(agentDir, home).Get(cwd) ?? !ProjectTrustStore.HasTrustRequiringProjectResources(cwd, home);
                await using var helpRun = await PiExtensionRun.LoadAsync(host, parsed, cwd, agentDir, home, helpTrusted, "print", false, null, token, packageRun).ConfigureAwait(false);
                helpFlags = helpRun.Host?.Flags; helpDiagnostics = [.. helpRun.Diagnostics];
            }
            await Report(Deduplicate([.. startupDiagnostics, .. helpDiagnostics])).ConfigureAwait(false);
            await console.WriteAsync((PiHelp.Text(helpFlags, color: color) + "\n").AsMemory(), token).ConfigureAwait(false);
            await console.FlushAsync(token).ConfigureAwait(false);
            return 0;
        }
        if (parsed.ListModels is { } search)
        {
            // main.ts: --list-models lists the runtime's models after createAgentSessionRuntime loaded the extensions (no trust prompt in
            // this pass): their providers join the registry, and a built-in llama.cpp extension that is not loaded registers none.
            var listRuntime = host.LiveRuntime;
            PiExtensionRun? listRun = null;
            if (host.LoadExtensions is null)
            {
                var listTrusted = parsed.ProjectTrustOverride ?? new ProjectTrustStore(agentDir, home).Get(cwd) ?? !ProjectTrustStore.HasTrustRequiringProjectResources(cwd, home);
                listRun = await PiExtensionRun.LoadAsync(host, parsed, cwd, agentDir, home, listTrusted, "print", false, null, token, packageRun).ConfigureAwait(false);
                if (listRun.Host is { NativeExtensions.IsEmpty: false })
                    await listRun.PreSessionAsync(token).ConfigureAwait(false);
                PiSharp.Cli.Packages.PiResolvedPaths listPackages;
                try
                {
                    listPackages = await packageRun.CreateManager(host, cwd, agentDir, home, PiSettings.Load(cwd, agentDir, listTrusted), err, err, PiBuiltinExtensions.Names)
                        .ResolveAsync(cancellationToken: token).ConfigureAwait(false);
                }
                catch (PiSharp.Cli.Packages.PiPackageException) { listPackages = PiSharp.Cli.Packages.PiResolvedPaths.Empty; }
                var listBuiltins = new PiBuiltinExtensions(PiBuiltinExtensions.Resolve(parsed.Extensions, listPackages, parsed.NoExtensions,
                    parsed.NoMcp ? [PiBuiltinExtensions.Mcp] : [], listRun.Host?.Extensions ?? [], listRun.Host?.NativeExtensions).Enabled);
                listRuntime = listRuntime with { LlamaProvider = () => listBuiltins.IsEnabled(PiBuiltinExtensions.Llama) };
                if (listRun.Host is { } listHost)
                {
                    var configured = listRuntime.ConfigureRegistry;
                    var authPath = listRuntime.AuthPath; var time = listRuntime.Time;
                    listRuntime = listRuntime with { ConfigureRegistry = registry => { configured?.Invoke(registry); listHost.RegisterProviders(registry, authPath, time); listHost.RegisterVirtualModels(registry); } };
                }
            }
            await using var listed = listRun;
            await Report(Deduplicate([.. startupDiagnostics, .. listRun?.Diagnostics ?? []])).ConfigureAwait(false);
            var registry = await listRuntime.CreateModelRegistryAsync(token).ConfigureAwait(false);
            await PiSharp.Cli.Models.ModelListing.ListAsync(registry, search.Length == 0 ? null : search, console, err, cancellationToken: token).ConfigureAwait(false);
            await console.FlushAsync(token).ConfigureAwait(false);
            return 0;
        }
        if (appMode == PiAppMode.Interactive && parsed.UseTheme is not null) startupSettings.ApplyOverrides(new JsonObject { ["theme"] = parsed.UseTheme });

        var envSessionDir = host.GetEnvironment(PiConfig.EnvSessionDir);
        var sessionDir = (parsed.SessionDir is { } cliDir ? PiPaths.ResolvePath(cliDir, cwd, home) : null) ??
            (!string.IsNullOrEmpty(envSessionDir) ? PiPaths.ResolvePath(envSessionDir, cwd, home) : null) ??
            (startupSettings.SessionDir(home) is { } settingsDir ? PiPaths.ResolvePath(settingsDir, cwd, home) : null);
        var plan = await PiSessionPlanner.PlanAsync(parsed, cwd, sessionDir, agentDir, home, appMode, host, token).ConfigureAwait(false);
        string? sessionCwdOverride = null;
        if (plan.SessionFile is not null && plan.Cwd.Length > 0 && !Directory.Exists(plan.Cwd))
        {
            // Source getMissingSessionCwdIssue: interactive mode asks to continue in the current cwd (SessionManager.open with the cwd
            // override; Cancel exits 0); the other modes stop with the error.
            if (appMode == PiAppMode.Interactive && (host.ChooseMissingSessionCwd is not null || host.PromptMissingSessionCwd is not null))
            {
                var prompt = PiSessions.MissingCwdPrompt(plan.Cwd, cwd);
                var legacyCwd = host.ChooseMissingSessionCwd is null
                    ? await host.PromptMissingSessionCwd!(prompt, cwd, token).ConfigureAwait(false) : null;
                var choice = host.ChooseMissingSessionCwd is { } choose
                    ? await choose(prompt, cwd, token).ConfigureAwait(false)
                    : legacyCwd is null ? (MissingSessionCwdChoice?)null : MissingSessionCwdChoice.Continue;
                if (choice is null) return 0;
                if (choice == MissingSessionCwdChoice.Fork)
                {
                    var fork = PiSessions.ForkFrom(plan.SessionFile, cwd, sessionDir, agentDir, now: host.Now());
                    plan = plan with { SessionPath = fork, Cwd = cwd, SessionDirectory = Path.GetDirectoryName(fork) };
                }
                else { sessionCwdOverride = legacyCwd ?? cwd; plan = plan with { Cwd = sessionCwdOverride }; }
            }
            else
            {
                await Line(err, Paint(Red, PiSessions.MissingCwdError(plan.Cwd, plan.SessionFile, cwd))).ConfigureAwait(false);
                return 1;
            }
        }
        host.Timings.Time("createSessionManager");
        string? sessionName = null;
        if (parsed.Name is not null)
        {
            sessionName = PiArgs.NormalizeSessionName(parsed.Name);
            if (sessionName is null) { await Error("--name requires a non-empty value").ConfigureAwait(false); return 1; }
        }

        // Project trust for the session cwd (source createRuntime): the override, else no trust-requiring resources, else the store,
        // defaultProjectTrust and, with a UI, the prompt.
        var sessionCwd = plan.Cwd;
        var trustStore = new ProjectTrustStore(agentDir, home);
        // resource-loader.ts loadProjectTrustExtensions: user and CLI extensions load before trust (their project_trust handlers vote);
        // project extensions load after a trusted decision (loadFinalExtensionSet). Tests substitute host.LoadExtensions.
        var extensionMode = appMode switch { PiAppMode.Interactive => "tui", PiAppMode.Rpc => "rpc", PiAppMode.Json => "json", _ => "print" };
        await using var extensionRun = host.LoadExtensions is null
            ? await PiExtensionRun.LoadAsync(host, parsed, sessionCwd, agentDir, home, false, extensionMode, appMode is PiAppMode.Interactive or PiAppMode.Rpc,
                appMode == PiAppMode.Interactive ? null : err, token, packageRun).ConfigureAwait(false)
            : null;
        var extensions = host.LoadExtensions is not null ? await host.LoadExtensions(sessionCwd, token).ConfigureAwait(false)
            : extensionRun?.Host is not null ? await extensionRun.PreSessionAsync(token).ConfigureAwait(false) : null;
        var projectTrustDiagnostics = new List<PiDiagnostic>();
        bool projectTrusted;
        try
        {
            projectTrusted = await PiProjectTrust.ResolveAsync(sessionCwd, home, trustStore, parsed.ProjectTrustOverride, startupSettings.DefaultProjectTrust,
                appMode == PiAppMode.Interactive ? host.TrustPrompt : null, token, extensions is null ? null : (trustCwd, trustToken) =>
                    PiExtensionEvents.ProjectTrustAsync(extensions.Registry, extensions.Snapshot, trustCwd, message =>
                    { projectTrustDiagnostics.Add(new("warning", message)); return ValueTask.CompletedTask; }, trustToken)).ConfigureAwait(false);
        }
        catch (InvalidDataException error) { await Error(error.Message).ConfigureAwait(false); return 1; }
        var settings = PiSettings.Load(sessionCwd, agentDir, projectTrusted);
        if (extensionRun is not null)
        {
            if (projectTrusted) await extensionRun.LoadProjectAsync(settings, token).ConfigureAwait(false);
            if (extensionRun.Host is { } trustedHost) trustedHost.ProjectTrusted = projectTrusted;
            await extensionRun.ApplyFlagValuesAsync(parsed.UnknownFlags, token).ConfigureAwait(false);
            if (extensionRun.Host is not null) extensions = await extensionRun.PreSessionAsync(token).ConfigureAwait(false);
        }
        var runtimeDiagnostics = new List<PiDiagnostic>([.. projectTrustDiagnostics, .. settings.DrainDiagnostics(), .. extensionRun?.Diagnostics ?? []]);
        // agent-session.ts extendResourcesFromExtensions: resources_discover adds skill, prompt and theme paths (reason "startup").
        var extensionErrors = new List<string>();
        var discovered = extensions is null ? PiDiscoveredResources.Empty : await PiExtensionEvents.ResourcesDiscoverAsync(extensions.Registry, extensions.Snapshot,
            sessionCwd, "startup", (path, message) => { extensionErrors.Add($"Extension error ({path}): {message}"); return ValueTask.CompletedTask; }, token).ConfigureAwait(false);
        // resource-loader reload: packageManager.resolve() installs missing settings packages and lists their resources (IMPL-E).
        PiSharp.Cli.Packages.PiResolvedPaths packageResources;
        try
        {
            packageResources = await packageRun.CreateManager(host, sessionCwd, agentDir, home, settings, err, err, PiBuiltinExtensions.Names)
                .ResolveAsync(cancellationToken: token).ConfigureAwait(false);
        }
        catch (PiSharp.Cli.Packages.PiPackageException error) { await Error(error.Message).ConfigureAwait(false); return 1; }
        // resource-loader.ts: the builtin: extension paths of -e and resolve() (main.ts disabledBuiltinExtensions: --no-mcp leaves mcp
        // out), less the replaceable ones another loaded extension takes over from.
        string[] disabledBuiltins = parsed.NoMcp ? [PiBuiltinExtensions.Mcp] : [];
        var builtinResolution = PiBuiltinExtensions.Resolve(parsed.Extensions, packageResources, parsed.NoExtensions, disabledBuiltins,
            extensionRun?.Host?.Extensions ?? [], extensionRun?.Host?.NativeExtensions);
        var builtins = new PiBuiltinExtensions(builtinResolution.Enabled);
        builtins.SetScopes(packageResources);
        runtimeDiagnostics.AddRange([.. builtinResolution.Errors, .. builtinResolution.Warnings]);
        // resource-loader.ts reload: packageManager.resolveExtensionSources(-e sources, temporary) contributes the -e packages' skills,
        // prompts and themes as well as their extensions (their enabled resources lead each list).
        async Task<PiSharp.Cli.Packages.PiResolvedPaths?> ExtensionSourcesAsync(PiSettings sourceSettings, TextWriter output, TextWriter errorOutput, CancellationToken sourceToken)
        {
            if (parsed.Extensions is not { Count: > 0 } sources) return null;
            try
            {
                return await packageRun.CreateManager(host, sessionCwd, agentDir, home, sourceSettings, output, errorOutput)
                    .ResolveExtensionSourcesAsync(sources, temporary: true, cancellationToken: sourceToken).ConfigureAwait(false);
            }
            catch (PiSharp.Cli.Packages.PiPackageException) { return null; } // The extension loader reports the failed source.
        }
        var extensionSources = await ExtensionSourcesAsync(settings, err, err, token).ConfigureAwait(false);
        var resources = PiResources.Discover(new(sessionCwd, agentDir, home, settings, projectTrusted)
        {
            Packages = packageResources, ExtensionSources = extensionSources,
            CliSkills = [.. parsed.Skills ?? []], CliPromptTemplates = [.. parsed.PromptTemplates ?? []], CliThemes = [.. parsed.Themes ?? []],
            NoSkills = parsed.NoSkills, NoPromptTemplates = parsed.NoPromptTemplates, NoThemes = parsed.NoThemes, NoContextFiles = parsed.NoContextFiles,
            SystemPrompt = parsed.SystemPrompt, AppendSystemPrompt = parsed.AppendSystemPrompt is null ? default : [.. parsed.AppendSystemPrompt]
        });
        resources = PiResources.WithDiscovered(resources, discovered, sessionCwd, home);
        if (appMode != PiAppMode.Interactive) foreach (var line in extensionErrors) await Line(err, line).ConfigureAwait(false);
        runtimeDiagnostics.AddRange(resources.Diagnostics.Where(diagnostic => diagnostic.Message.StartsWith("Warning: ", StringComparison.Ordinal))
            .Select(diagnostic => diagnostic with { Message = diagnostic.Message["Warning: ".Length..] }));
        foreach (var diagnostic in resources.Diagnostics.Where(diagnostic => diagnostic.Type == "error"))
            runtimeDiagnostics.Add(new("warning", diagnostic.Message));

        // Skills: loaded once here for the prompt and the /skill:name commands.
        SkillCliBinding? skills = null;
        if (!resources.SkillPaths.IsEmpty)
            skills = await SkillCliBinding.LoadAsync(new([.. resources.SkillPaths.Select(path => new SkillPathSelection(path.Path)
            {
                Scope = path.Scope switch { "user" => PromptTemplateSourceScope.User, "project" => PromptTemplateSourceScope.Project, _ => PromptTemplateSourceScope.Temporary },
                ReportMissingPath = path.ReportMissing
            })]), options: PiSharp.Cli.Commands.PiPayloadBudget.PiSkills, token: token).ConfigureAwait(false);
        var prompts = new PromptTemplateCliConfiguration([.. resources.PromptPaths.Select(path => new PromptTemplatePathSelection(path.Path,
            new(path.Path, path.Source, path.Scope switch { "user" => PromptTemplateSourceScope.User, "project" => PromptTemplateSourceScope.Project, _ => PromptTemplateSourceScope.Temporary },
                PromptTemplateSourceOrigin.TopLevel), ReportMissingPath: path.ReportMissing))]);

        // resource-loader.ts reload(): the same discovery for /reload and ctx.reload(), with resources_discover reason "reload".
        async Task<PiReloadedResources> ReloadResources(PiSharp.Cli.Extensions.NativeExtensionActivation? activation, CancellationToken reloadToken)
        {
            var reloadExtensionDiagnostics = new List<PiSharp.Cli.Interactive.Mode.ResourceDiagnostic>();
            var reloadSettings = PiSettings.Load(sessionCwd, agentDir, projectTrusted);
            foreach (var diagnostic in reloadSettings.DrainDiagnostics())
                reloadExtensionDiagnostics.Add(new(diagnostic.Type, diagnostic.Message));
            var reloadDiscovered = activation is null ? PiDiscoveredResources.Empty : await PiExtensionEvents.ResourcesDiscoverAsync(activation.Registry,
                activation.Registry.CaptureSnapshot(), sessionCwd, "reload", (path, message) =>
                {
                    reloadExtensionDiagnostics.Add(new("error", $"Extension error ({path}): {message}", path));
                    return ValueTask.CompletedTask;
                }, reloadToken).ConfigureAwait(false);
            PiSharp.Cli.Packages.PiResolvedPaths reloadPackages;
            try
            {
                // Pi faac585884ae2c013a6b1400f3e9e77f10b34bac (#11264): the reload's git and npm output is captured in interactive mode
                // and goes to stderr in the other modes, as at startup.
                reloadPackages = await packageRun.CreateManager(host, sessionCwd, agentDir, home, reloadSettings, err, err, PiBuiltinExtensions.Names)
                    .ResolveAsync(cancellationToken: reloadToken).ConfigureAwait(false);
                foreach (var failure in reloadPackages.InstallFailures)
                    reloadExtensionDiagnostics.Add(new("warning", PiExtensionRun.DescribePackageInstallFailure(failure), failure.Source));
            }
            catch (PiSharp.Cli.Packages.PiPackageException error)
            {
                reloadExtensionDiagnostics.Add(new("error", error.Message));
                reloadPackages = packageResources;
            }
            // The reload resolves the built-in extensions again over the reloaded settings and extensions (TypeScript and native C#).
            var reloadBuiltinResolution = PiBuiltinExtensions.Resolve(parsed.Extensions, reloadPackages, parsed.NoExtensions, disabledBuiltins,
                activation?.Pi?.Extensions ?? extensionRun?.Host?.Extensions ?? [],
                activation?.Pi?.NativeExtensions ?? extensionRun?.Host?.NativeExtensions);
            builtins.Set(reloadBuiltinResolution.Enabled);
            builtins.SetScopes(reloadPackages);
            foreach (var diagnostic in reloadBuiltinResolution.Errors)
                reloadExtensionDiagnostics.Add(new("error", diagnostic.Message));
            foreach (var diagnostic in reloadBuiltinResolution.Warnings)
                reloadExtensionDiagnostics.Add(new("warning", diagnostic.Message));
            var reloadSources = await ExtensionSourcesAsync(reloadSettings, err, err, reloadToken).ConfigureAwait(false) ?? extensionSources;
            var reloaded = PiResources.WithDiscovered(PiResources.Discover(new(sessionCwd, agentDir, home, reloadSettings, projectTrusted)
            {
                Packages = reloadPackages, ExtensionSources = reloadSources,
                CliSkills = [.. parsed.Skills ?? []], CliPromptTemplates = [.. parsed.PromptTemplates ?? []], CliThemes = [.. parsed.Themes ?? []],
                NoSkills = parsed.NoSkills, NoPromptTemplates = parsed.NoPromptTemplates, NoThemes = parsed.NoThemes, NoContextFiles = parsed.NoContextFiles,
                SystemPrompt = parsed.SystemPrompt, AppendSystemPrompt = parsed.AppendSystemPrompt is null ? default : [.. parsed.AppendSystemPrompt]
            }), reloadDiscovered, sessionCwd, home);
            var reloadSkills = reloaded.SkillPaths.IsEmpty ? null : await SkillCliBinding.LoadAsync(new([.. reloaded.SkillPaths.Select(path => new SkillPathSelection(path.Path)
            {
                Scope = path.Scope switch { "user" => PromptTemplateSourceScope.User, "project" => PromptTemplateSourceScope.Project, _ => PromptTemplateSourceScope.Temporary },
                ReportMissingPath = path.ReportMissing
            })]), options: PiSharp.Cli.Commands.PiPayloadBudget.PiSkills, token: reloadToken).ConfigureAwait(false);
            var reloadPrompts = new PromptTemplateCliConfiguration([.. reloaded.PromptPaths.Select(path => new PromptTemplatePathSelection(path.Path,
                new(path.Path, path.Source, path.Scope switch { "user" => PromptTemplateSourceScope.User, "project" => PromptTemplateSourceScope.Project, _ => PromptTemplateSourceScope.Temporary },
                    PromptTemplateSourceOrigin.TopLevel), ReportMissingPath: path.ReportMissing))]);
            var skillDiagnostics = (reloadSkills?.Resources.Diagnostics ?? [])
                .Select(diagnostic => diagnostic.Type == "collision" && diagnostic.Name is not null
                    ? new PiSharp.Cli.Interactive.Mode.ResourceDiagnostic("collision", $"name \"{diagnostic.Name}\" collision", diagnostic.Path, diagnostic.Name, diagnostic.WinnerPath, diagnostic.Path)
                    : new PiSharp.Cli.Interactive.Mode.ResourceDiagnostic(diagnostic.Type, diagnostic.Code, diagnostic.Path))
                .ToArray();
            var themeDiagnostics = reloaded.ThemeDiagnostics
                .Select(diagnostic => new PiSharp.Cli.Interactive.Mode.ResourceDiagnostic(diagnostic.Type, diagnostic.Message, diagnostic.Path, diagnostic.CollisionName, diagnostic.WinnerPath, diagnostic.LoserPath))
                .ToArray();
            foreach (var diagnostic in reloaded.NonThemeDiagnostics)
            {
                var message = diagnostic.Message.StartsWith("Warning: ", StringComparison.Ordinal) ? diagnostic.Message["Warning: ".Length..] : diagnostic.Message;
                reloadExtensionDiagnostics.Add(new(diagnostic.Type == "error" ? "error" : "warning", message));
            }
            var reloadDiagnostics = new PiSharp.Cli.Interactive.Mode.ResourceDiagnostics(skillDiagnostics, [], reloadExtensionDiagnostics, themeDiagnostics);
            return new(PiSystemPrompt.Admission(reloaded, reloadSkills?.Resources, host.ApplicationDirectory ?? (host.GetEnvironment("PI_PACKAGE_DIR") is { Length: > 0 } reloadPackageDir ? PiPaths.NormalizePath(reloadPackageDir, home) : null)),
                reloadSkills, reloadPrompts, reloaded, reloadDiagnostics);
        }

        // Model (source buildSessionOptions), then the --api-key runtime override for its provider.
        var startupSnapshot = await settings.ToStartupSnapshotAsync(token).ConfigureAwait(false);
        // main.ts configureHttpDispatcher(settingsManager.getHttpIdleTimeoutMs()): provider requests time out when headers or body data
        // stall; an invalid setting stops startup.
        long idleTimeout;
        TimeSpan websocketConnectTimeout;
        try
        {
            idleTimeout = PiHttpIdleTimeout.FromSettings(settings.Merged);
            websocketConnectTimeout = PiHttpIdleTimeout.WebSocketConnectTimeoutFromSettings(settings.Merged);
        }
        catch (InvalidDataException error) { await Error(error.Message).ConfigureAwait(false); return 1; }
        // sdk.ts transport: settingsManager.getTransport() ("auto" by default); /settings changes it for the running session.
        PiTransportSetting.Start(settings.String("transport"));
        // PiSharp-only (decision 0007): the service tier from --tier, else the serviceTier setting; /tier changes it.
        PiServiceTierSetting.Start(parsed.Tier ?? settings.String("serviceTier"));
        var runtime = host.LiveRuntime with { CreateHttpHandler = PiHttpIdleTimeout.Wrap(host.LiveRuntime.CreateHttpHandler, idleTimeout),
            WebSocketConnectTimeout = websocketConnectTimeout,
            Transport = host.LiveRuntime.Transport ?? (() => PiTransportSetting.Current()),
            // extensions/llama: the llama.cpp provider is the built-in llama.cpp extension's registration.
            LlamaProvider = () => builtins.IsEnabled(PiBuiltinExtensions.Llama) };
        // runner.ts bindCore: the providers and virtual models the extensions registered join every model registry the run builds
        // (model selection, the live routes and model switching), including ones registered later.
        if (extensionRun?.Host is { } virtualHost)
        {
            var configured = runtime.ConfigureRegistry;
            var authPath = runtime.AuthPath; var time = runtime.Time;
            runtime = runtime with { ConfigureRegistry = registry => { configured?.Invoke(registry); virtualHost.RegisterProviders(registry, authPath, time); virtualHost.RegisterVirtualModels(registry); } };
            // model-runtime.ts registerProvider with oauth: the extensions' OAuth methods join /login (and stored credential refreshes).
            Authentication.ProviderAuthCatalog.Extensions = () => virtualHost.OAuthEntries();
        }
        LiveSessionSelection selection;
        try
        {
            selection = await ResolveModelAsync(parsed, startupSnapshot, runtime, plan.HasMessages, runtimeDiagnostics, token, ContinuedSession(plan)).ConfigureAwait(false);
            if (parsed.ApiKey is { } apiKey)
            {
                runtime = WithRuntimeApiKey(runtime, selection.Model.Provider, apiKey);
                selection = await ResolveModelAsync(parsed, startupSnapshot, runtime, plan.HasMessages, [], token, ContinuedSession(plan)).ConfigureAwait(false);
            }
        }
        catch (LiveSessionException) when (parsed.ApiKey is not null && parsed.Model is null && parsed.Models is null)
        {
            // Source: --api-key without a resolved model.
            runtimeDiagnostics.Add(new("error", "--api-key requires a model to be specified via --model, --provider/--model, or --models"));
            await Report(Deduplicate([.. startupDiagnostics, .. runtimeDiagnostics])).ConfigureAwait(false);
            return 1;
        }
        catch (LiveSessionException error) when (error.Code is "NoLiveModel")
        {
            // sdk.ts createAgentSession: no model is not an error. The session keeps the Agent's DEFAULT_MODEL ("unknown"), so
            // the `!session.model` exit in main.ts never applies: every mode starts, and the prompt preflight refuses each prompt until a
            // model is selected (interactive mode also warns with formatNoModelsAvailableMessage).
            selection = LiveSessionSelection.Unselected();
            selection.FallbackMessage = PiSharp.Cli.Models.ModelListing.NoModelsAvailableMessage();
        }
        catch (LiveSessionException error)
        {
            runtimeDiagnostics.Add(new("error", error.Message));
            await Report(Deduplicate([.. startupDiagnostics, .. runtimeDiagnostics])).ConfigureAwait(false);
            return 1;
        }
        catch (SessionCommandException error)
        {
            runtimeDiagnostics.Add(new("error", error.Message));
            await Report(Deduplicate([.. startupDiagnostics, .. runtimeDiagnostics])).ConfigureAwait(false);
            return 1;
        }

        // Pi faac585884ae2c013a6b1400f3e9e77f10b34bac main.ts createRuntime: "Could not restore model x/y. Using a/b" is a diagnostic,
        // so every mode reports it at startup (and the session host after each replacement). Without any model the message is login
        // guidance instead: interactive mode shows it at startup, and each prompt is refused until a model is selected.
        if (!selection.IsUnselected && selection.FallbackMessage is { } restoreFallback)
        {
            runtimeDiagnostics.Add(new("warning", restoreFallback));
            selection.FallbackMessage = null; // Already in the startup diagnostics.
        }
        host.Timings.Time("createAgentSessionRuntime");
        // Piped stdin joins the first message; it also turns interactive mode into print mode.
        string? stdinContent = null;
        if (appMode != PiAppMode.Rpc && !host.StdinIsTty)
        {
            stdinContent = await PiInitialMessage.ReadPipedStdinAsync(host.Stdin, token).ConfigureAwait(false);
            if (stdinContent is not null && appMode == PiAppMode.Interactive) appMode = PiAppMode.Print;
        }
        string? fileText = null; ImmutableArray<PiImageContent> fileImages = [];
        if (parsed.FileArgs.Count > 0)
        {
            try { (fileText, fileImages) = await PiInitialMessage.ProcessFileArgumentsAsync(parsed.FileArgs, cwd, home, autoResizeImages: false, token).ConfigureAwait(false); }
            catch (PiFileArgumentException error) { await Error(error.Message).ConfigureAwait(false); return 1; }
        }
        host.Timings.Time("readPipedStdin");
        var (initialMessage, initialImages) = PiInitialMessage.Build(parsed.Messages, fileText, fileImages, stdinContent);
        host.Timings.Time("prepareInitialMessage");

        // main.ts: taking the runtime's diagnostics marks them reported, so the modes do not report them again after a session
        // replacement (AgentSessionRuntime.takeUnreportedDiagnostics).
        var runtimeView = new PiSharp.CodingAgent.AgentSessionRuntimeDiagnostics();
        runtimeView.Replace(runtimeDiagnostics.Select(diagnostic => new PiSharp.CodingAgent.AgentSessionRuntimeDiagnostic(diagnostic.Type, diagnostic.Message)));
        var allDiagnostics = Deduplicate([.. startupDiagnostics, .. runtimeView.TakeUnreported().Select(diagnostic => new PiDiagnostic(diagnostic.Type, diagnostic.Message))]);
        if (appMode != PiAppMode.Interactive) await Report(allDiagnostics).ConfigureAwait(false);
        // main.ts: runtime errors (an extension that failed to load, an unknown extension flag) stop the run in every mode.
        if (extensionRun?.Diagnostics.Any(diagnostic => diagnostic.Type == "error") == true || !builtinResolution.Errors.IsEmpty)
        {
            if (appMode == PiAppMode.Interactive) await Report(allDiagnostics).ConfigureAwait(false);
            if (extensionRun?.HasLoadErrors == true || !builtinResolution.Errors.IsEmpty) await Line(err, Paint(Yellow, PiExtensionLoading.LoadFailureHint)).ConfigureAwait(false);
            return 1;
        }
        if (IsTruthyEnvFlag(host.GetEnvironment("PI_STARTUP_BENCHMARK")) && appMode != PiAppMode.Interactive)
        { await Error("PI_STARTUP_BENCHMARK only supports interactive mode").ConfigureAwait(false); return 1; }
        var packageDir = host.GetEnvironment("PI_PACKAGE_DIR") is { Length: > 0 } configuredPackage ? PiPaths.NormalizePath(configuredPackage, home) : null;

        var policyName = parsed.ToolPolicy ?? settings.ToolPolicy ?? "pi";
        // Decision 0004 (amended): as in Pi, project trust gates only project-local resources; an untrusted project keeps the pi policy.
        var toolPolicy = policyName == "explicit" ? PiToolPolicy.Explicit : new PiToolPolicy(PiToolPolicyMode.Pi)
        {
            // tools-manager.ts: rg and fd from <agentDir>/bin or PATH, downloaded into <agentDir>/bin on first use.
            Search = new PiToolsManager(Path.Join(agentDir, "bin"), host.GetEnvironment, host.ToolsHttp, host.ToolsReleaseBase, host.ToolsPins),
            ProtectedDirectories = [.. new[] { plan.SessionDirectory, Path.GetDirectoryName(plan.SessionPath) }.OfType<string>().Select(Path.GetFullPath).Distinct(PiPaths.Comparer)],
            ProtectedTrees = [Path.GetFullPath(Path.Join(agentDir, "sessions"))],
            Home = Path.GetFullPath(home)
        };
        var trustedDirectories = new Dictionary<string, bool>(PiPaths.Comparer) { [Path.GetFullPath(sessionCwd)] = projectTrusted };
        // agent-session.ts: the session's queue-mode and auto-compaction/retry setters save the global settings through the settings
        // manager (the interactive mode saves through its own settings).
        var settingsWriter = appMode == PiAppMode.Interactive ? null : new PiSharp.Cli.Interactive.Mode.InteractiveSettings(sessionCwd, agentDir, projectTrusted, host.GetEnvironment);
        // The built-in /mcp outside interactive mode acts on the current MCP generation's server manager.
        PiSharp.Cli.Mcp.McpServerManager? mcpManager = null;
        var options = new PiEntryOptions
        {
            ToolPolicy = toolPolicy, Settings = startupSnapshot, Selection = selection, LiveRuntime = runtime,
            SessionCwdOverride = sessionCwdOverride,
            ReloadSettings = reloadToken => PiSettings.Load(sessionCwd, agentDir, projectTrusted).ToStartupSnapshotAsync(reloadToken),
            ReloadResources = ReloadResources,
            SystemPrompt = PiSystemPrompt.Admission(resources, skills?.Resources, host.ApplicationDirectory ?? packageDir),
            HeaderId = plan.HeaderId, HeaderTimestamp = plan.HeaderTimestamp, SessionName = sessionName,
            Skills = skills, PromptTemplates = prompts, ThinkingLevel = parsed.Thinking, ThinkingFromCli = parsed.Thinking is not null,
            ModelPatterns = parsed.Models is { } modelPatterns ? [.. modelPatterns] : null,
            InitialMessage = initialMessage, InitialImages = [.. initialImages.Select(image => image.ToJson())], InitialMessages = [.. parsed.Messages],
            Theme = startupSettings.Theme, TuiMode = parsed.TuiMode, Verbose = parsed.Verbose, Themes = resources.Themes,
            // interactive-mode.ts: the header hides only for quietStartup true, the details for true or "header"; --verbose shows both.
            ShowStartupHeader = parsed.Verbose || settings.QuietStartup is not true, ShowStartupDetails = parsed.Verbose || settings.QuietStartup is false,
            MigratedAuthProviders = migrations.MigratedAuthProviders, DeprecationWarnings = migrations.DeprecationWarnings,
            ProjectTrusted = PiProjectTrust.Seam(trustedDirectories), StartupDiagnostics = allDiagnostics,
            RuntimeDiagnostics = runtimeView, DiagnosticsColor = color,
            // main.ts createRuntime runs again on /new, /resume and /fork: the settings files are read again, and their errors are
            // diagnostics of the replacement's runtime.
            CollectReplacementDiagnostics = _ => Task.FromResult(PiSettings.Load(sessionCwd, agentDir, projectTrusted).DrainDiagnostics()),
            ExtensionPaths = [.. (parsed.Extensions ?? []).Select(path => PiPaths.IsLocalPath(path) ? PiPaths.ResolvePath(path, cwd, home) : path)],
            NoExtensions = parsed.NoExtensions, ExtensionFlagValues = parsed.UnknownFlags.ToImmutableDictionary(StringComparer.Ordinal),
            Extensions = extensionRun?.Host, ExtensionMode = extensionMode, BuiltinExtensions = builtins,
            McpManager = appMode == PiAppMode.Interactive ? null : () => Volatile.Read(ref mcpManager),
            PersistGlobalSetting = settingsWriter is null ? null : (key, value) =>
            {
                switch (key)
                {
                    case "steeringMode": settingsWriter.SetSteeringMode(value.GetValue<string>()); break;
                    case "followUpMode": settingsWriter.SetFollowUpMode(value.GetValue<string>()); break;
                    case "compaction.enabled": settingsWriter.SetCompactionEnabled(value.GetValue<bool>()); break;
                    case "retry.enabled": settingsWriter.SetRetryEnabled(value.GetValue<bool>()); break;
                }
            },
            Interactive = appMode == PiAppMode.Interactive ? new(agentDir, home, sessionCwd, sessionDir, sessionDir is null, resources, projectTrusted, plan.Mode)
            { ResumeToken = host.ProgramResumeToken, ResumeFlags = parsed.ResumeFlags, LaunchCwd = host.Cwd } : null
        };
        var sessionArgs = SessionArguments(plan, parsed);
        // The project .pi/mcp.json is read only for a trusted project (IMPL-H seam): the run's own trust answer.
        var mcpHost = host.CreateMcpHost(agentDir) is { } createdHost ? createdHost with { IsProjectTrusted = options.ProjectTrusted } : null;
        if (mcpHost is not null && appMode != PiAppMode.Interactive)
        {
            var observe = mcpHost.ObserveManager;
            mcpHost = mcpHost with { ObserveManager = manager => { observe?.Invoke(manager); Volatile.Write(ref mcpManager, manager); } };
        }
        using var entered = options.Enter();
        // Interactive and headless sessions clean up on termination. Print and RPC also use a signal exit code.
        var signals = host.Signals?.Invoke();
        using var signalled = signals is null ? null : CancellationTokenSource.CreateLinkedTokenSource(token, signals.Token);
        var runToken = signalled?.Token ?? token;
        Func<bool> userShutdown = () => signals?.Received is not null;
        host.Timings.Time("createAgentSession");
        host.Timings.PrintTimings();
        switch (appMode)
        {
            case PiAppMode.Rpc:
            {
                // main.ts: RPC refreshes the model catalogs in the background (15 s, errors ignored) unless offline; interactive mode
                // starts its own refresh after the TUI is up.
                var refresh = offline ? Task.CompletedTask : RefreshCatalogsInBackground(runtime);
                var code = 1;
                try
                {
                    if (!offline) host.CatalogRefreshStarted?.Invoke(refresh);
                    var input = host.OpenRpcInput?.Invoke() ?? throw new InvalidOperationException("RPC standard input is unavailable.");
                    await using (input.ConfigureAwait(false))
                    {
                        var output = host.OpenRpcOutput?.Invoke() ?? throw new InvalidOperationException("RPC standard output is unavailable.");
                        code = await RpcSessionCommand.RunWithPresentationAsync(["session", "rpc", .. sessionArgs], input, output, err, null!, runToken,
                            userShutdown: userShutdown, mcpHost: mcpHost, javaScriptInput: true).ConfigureAwait(false);
                        if (settingsWriter is not null) await settingsWriter.FlushAsync().ConfigureAwait(false);
                    }
                }
                // A started OAuth refresh may have rotated its token already. Join the actual
                // catalogue operation (including credential persistence), even on EOF or a first signal.
                // The cooperative refresh timeout must never become an abandon-the-write timeout.
                finally { await refresh.ConfigureAwait(false); }
                // A first signal can arrive after EOF, while the credential write is draining.
                return signals?.Exit(code) ?? code;
            }
            case PiAppMode.Interactive:
                if (host.RunInteractive is null)
                {
                    await Error("Interactive mode is not available in this host; use -p or --mode json|rpc.").ConfigureAwait(false);
                    return 1;
                }
                // main.ts announcePackageInstalls = false: the TUI takes the terminal from here on.
                packageRun.StopAnnouncing();
                return await host.RunInteractive(["session", "terminal", .. sessionArgs], options, runToken).ConfigureAwait(false);
            default:
            {
                var code = await PiPrintMode.RunAsync(["session", "rpc", .. sessionArgs], appMode == PiAppMode.Json, plan, options, host, mcpHost, runToken, userShutdown).ConfigureAwait(false);
                if (settingsWriter is not null) await settingsWriter.FlushAsync().ConfigureAwait(false);
                return signals?.Exit(code) ?? code;
            }
        }

        static Task RefreshCatalogsInBackground(LiveSessionRuntime runtime) => Task.Run(async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                // A registry of its own: the running session's registry is not shared with this refresh.
                var registry = await runtime.CreateModelRegistryAsync(timeout.Token).ConfigureAwait(false);
                await registry.RefreshAsync(allowNetwork: true, force: null, providers: null, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception) { } // .catch(() => {})
        });

        async Task Error(string message) => await Line(err, Paint(Red, $"Error: {message}")).ConfigureAwait(false);
        // modes/diagnostics-stderr.ts writeDiagnosticsToStderr.
        Task Report(IEnumerable<PiDiagnostic> diagnostics) => PiDiagnosticsStderr.WriteAsync(err, diagnostics, color);
        string Paint(string code, string text) => color ? code + text + "\u001b[39m" : text;
    }

    internal const string Red = "\u001b[31m", Yellow = "\u001b[33m", Dim = "\u001b[2m";
    internal static async Task Line(TextWriter writer, string text)
    {
        await writer.WriteAsync((text + "\n").AsMemory()).ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
    }

    /// <summary>Source resolveAppMode.</summary>
    internal static PiAppMode ResolveAppMode(PiArgs parsed, bool stdinIsTty, bool stdoutIsTty) =>
        parsed.Mode == PiOutputMode.Rpc ? PiAppMode.Rpc : parsed.Mode == PiOutputMode.Json ? PiAppMode.Json :
        parsed.Print || !stdinIsTty || !stdoutIsTty ? PiAppMode.Print : PiAppMode.Interactive;

    /// <summary>Source deduplicateDiagnostics.</summary>
    internal static ImmutableArray<PiDiagnostic> Deduplicate(IEnumerable<PiDiagnostic> diagnostics)
    {
        var seen = new HashSet<(string, string)>();
        return [.. diagnostics.Where(diagnostic => seen.Add((diagnostic.Type, diagnostic.Message)))];
    }

    /// <summary>Source validateForkFlags.</summary>
    private static void ValidateForkFlags(PiArgs parsed)
    {
        if (parsed.Fork is null) return;
        var conflicts = new[] { parsed.Session is not null ? "--session" : null, parsed.Continue ? "--continue" : null,
            parsed.Resume ? "--resume" : null, parsed.NoSession ? "--no-session" : null }.OfType<string>().ToArray();
        if (conflicts.Length > 0) throw Fail($"Error: --fork cannot be combined with {string.Join(", ", conflicts)}");
    }

    /// <summary>Source validateSessionIdFlags.</summary>
    private static void ValidateSessionIdFlags(PiArgs parsed)
    {
        if (parsed.SessionId is null) return;
        var conflicts = new[] { parsed.Session is not null ? "--session" : null, parsed.Continue ? "--continue" : null,
            parsed.Resume ? "--resume" : null }.OfType<string>().ToArray();
        if (conflicts.Length > 0) throw Fail($"Error: --session-id cannot be combined with {string.Join(", ", conflicts)}");
        try { PiSessions.AssertValidSessionId(parsed.SessionId); }
        catch (PiSessionException error) { throw Fail($"Error: {error.Message}"); }
    }

    /// <summary>An exit with a message for standard error, written by <see cref="RunAsync"/>'s caller-visible path.</summary>
    internal static PiExitWithMessage Fail(string message, int code = 1) => new(message, code);

    /// <summary>The session host arguments of a plan: the session file and workspace, the storage mode and the tool flags.</summary>
    private static string[] SessionArguments(PiSessionPlan plan, PiArgs parsed)
    {
        var list = new List<string> { "--session", plan.SessionPath, "--workspace", plan.Cwd, "--live", "--session-mode", plan.Mode };
        if (parsed.Thinking is { } thinking) list.AddRange(["--thinking", thinking]);
        if (parsed.Tools is { } tools) list.AddRange(["--tools", string.Join(",", tools)]);
        if (parsed.ExcludeTools is { } excluded) list.AddRange(["--exclude-tools", string.Join(",", excluded)]);
        if (parsed.NoTools) list.Add("--no-tools");
        if (parsed.NoBuiltinTools) list.Add("--no-builtin-tools");
        if (parsed.NoMcp) list.Add("--no-mcp");
        if (plan.SessionDirectory is { } directory) list.AddRange(["--session-store", "session-directory=" + directory]);
        return [.. list];
    }

    /// <summary>Source buildSessionOptions over the registry: <c>--provider</c> requires <c>--model</c>; the CLI model, else the scoped
    /// models for a new session, else the saved default, else the first available model. Warnings join the run's diagnostics.</summary>
    private static async Task<LiveSessionSelection> ResolveModelAsync(PiArgs parsed, PiSharp.CodingAgent.Configuration.StartupSettingsSnapshot settings,
        LiveSessionRuntime runtime, bool hasExistingSession, List<PiDiagnostic> diagnostics, CancellationToken token, string? sessionPath = null)
    {
        if (parsed.Provider is { } provider && parsed.Model is null)
            throw new LiveSessionException("ProviderRequiresModel", $"--provider requires --model (for example: --provider {provider} --model <pattern>)");
        var request = new SettingsModelSelection(parsed.Provider, parsed.Model, null)
        {
            ModelPatterns = parsed.Models is { } models ? [.. models] : null, CliThinking = parsed.Thinking, UseModelMaximumTokens = true,
            InlineApiKey = parsed.ApiKey is not null,
            SessionBranch = sessionPath is null ? null : PiSessions.ReadBranch(sessionPath)
        };
        using var warnings = new StringWriter();
        try { return await request.ResolveAsync(settings, runtime, warnings, hasExistingSession, token).ConfigureAwait(false); }
        finally
        {
            foreach (var line in warnings.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries))
                if (JsonNode.Parse(line)?["message"]?.GetValue<string>() is { } message) diagnostics.Add(new("warning", message));
        }
    }

    /// <summary>The session file whose model sdk.ts restores: an opened session with messages (-c, --session, --resume, --fork).</summary>
    private static string? ContinuedSession(PiSessionPlan plan) => plan.Mode == "open" && plan.HasMessages ? plan.SessionPath : null;

    /// <summary>Source modelRuntime.setRuntimeApiKey: the key answers for the provider's API key variables, and the stored auth.json
    /// credentials step aside so the key wins.</summary>
    internal static LiveSessionRuntime WithRuntimeApiKey(LiveSessionRuntime runtime, string provider, string apiKey)
    {
        var names = new HashSet<string>(PiSharp.AI.Catalogs.ProviderEnvironmentKeys.GetApiKeyVariables(provider) ?? [], StringComparer.Ordinal);
        if (provider == "anthropic") names.Add(PiSharp.AI.Catalogs.ProviderEnvironmentKeys.AnthropicApiKey);
        var suppressed = provider == "anthropic"
            ? new HashSet<string>(StringComparer.Ordinal) { PiSharp.AI.Catalogs.ProviderEnvironmentKeys.AnthropicAuthToken, PiSharp.AI.Catalogs.ProviderEnvironmentKeys.AnthropicOAuthToken }
            : [];
        var read = runtime.ReadEnvironment;
        return runtime with { ReadEnvironment = name => names.Contains(name) ? apiKey : suppressed.Contains(name) ? null : read(name), AuthPath = null };
    }
}

/// <summary>An exit whose message the entry writes to standard error.</summary>
internal sealed class PiExitWithMessage(string message, int code) : Exception(message) { internal int Code { get; } = code; }
