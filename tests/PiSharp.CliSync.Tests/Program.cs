using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using PiSharp.AI;
using PiSharp.Agent;
using PiSharp.Cli.Commands;
using PiSharp.Cli.Interactive;
using PiSharp.Cli.Prompts;
using PiSharp.Cli.Settings;
using PiSharp.CodingAgent;
using PiSharp.CodingAgent.ToolSelection;
using PiSharp.Contracts;
using PiSharp.Tui;
using PiSharp.Tui.Input;
using PiSharp.Tui.Rendering;

// Authored expectations for the Pi v1.1.0 sync rows cli.*, prompt.hidden-tools and tui.* (work packages 2c, 2d, 2h).
// Expected text is written from the upstream v1.1.0 sources and kept current by reading through Pi v1.5.0 (decision 0013, the report's
// sourceSha); no upstream execution or genuine source capture credit.
internal static partial class Program
{
    private const string Upstream = "f9a26365568127461c47a07a37dcb42c140a3ac5";

    private static async Task<int> Main(string[] args)
    {
        if (args.Length != 0 && (args.Length != 2 || args[0] != "--report")) throw new ArgumentException("Use [--report <fresh path>].");
        var cases = new (string Id, Func<Task> Run)[]
        {
            ("tools.read-image-pi-budget-end-to-end", ReadImageEndToEnd),
            ("live.image-pi-budget-every-family", LiveImageEveryFamily),
            ("cli.tools.parse-patterns-modifiers-and-no-mcp", Sync(ParseToolFlags)),
            ("cli.tools.exact-upstream-errors-through-commands", CommandErrors),
            ("cli.provider-requires-model-exact-error", ProviderRequiresModel),
            ("cli.tools.resolve-modifiers-from-available-defaults", Sync(ResolveModifiers)),
            ("selection.patterns-are-anchored-star-globs", Sync(Patterns)),
            ("selection.allowlist-keeps-unnamed-mcp-tools", Sync(McpKept)),
            ("selection.modifiers-change-the-default-selection", Sync(Modifiers)),
            ("selection.initial-patterns-and-tool-search-gate", Sync(InitialSelection)),
            ("selection.registry-drops-unnamed-direct-mcp-activation", Sync(RegistryActivation)),
            ("selection.initial-tools-settings-and-sdk-names-ignore-unregistered", InitialSelectionIgnoresUnregisteredNames),
            ("selection.allowlisted-mcp-tool-activates-when-it-registers", AllowlistedMcpToolActivatesOnRegistration),
            ("selection.explicit-activation-ignores-unknown-and-capped-names", ExplicitActivationIgnoresUnknownNames),
            ("reload.default-tools-additions-only", Sync(ReloadAdditions)),
            ("reload.modifiers-allowlists-and-patterns", Sync(ReloadPolicies)),
            ("reload.planner-host-selector", ReloadPlannerSelector),
            ("reload.pending-tools-activate-on-late-registration", PendingReloadTools),
            ("open.restored-unregistered-tools-pending-until-registration", OpenRestoresPendingTools),
            ("open.restored-disabled-and-excluded-tools-stay-off", OpenKeepsDisabledToolsOff),
            ("tree.navigation-restores-branch-tools-pending-until-registration", NavigationRestoresPendingTools),
            ("restore.changed-declaration-uses-current-binding", OpenReplacesChangedDeclarations),
            ("restore.hidden-tool-skipped-and-pending", RestoreSkipsHiddenTools),
            ("tree.navigation-without-system-message-keeps-current-tools", NavigationWithoutSystemMessageKeepsTools),
            ("open.restored-loadout-recorded-at-the-first-prompt", OpenRecordsRestoredLoadoutAtFirstPrompt),
            ("loadout.tool-change-records-match-declare-tool-changes", Sync(ToolChangeRecords)),
            ("selection.idle-selection-and-catalog-recorded-at-the-next-prompt", IdleSelectionAndCatalogRecordedAtNextPrompt),
            ("prompt.in-memory-loadout-prompt-before-the-next-prompt", InMemoryLoadoutPrompt),
            ("prompt.hidden-tools-byte-exact-sections", Sync(HiddenPrompt)),
            ("prompt.skills-hint-reader-fallback-and-indirect", Sync(SkillsHint)),
            ("prompt.unhidden-docs-line-and-options", Sync(DocsAndOptions)),
            ("prompt.registry-passes-prepared-hidden-declarations", Sync(RegistryHidden)),
            ("prompt.mcp-servers-section-first-prompt-append-and-removal", McpServersPromptSection),
            ("keybindings.home-end-editor-only-defaults", Sync(Keybindings)),
            ("osc7501.format-byte-sequences", Sync(FormatStatus)),
            ("osc7501.query-and-reply-detection", Sync(Replies)),
            ("osc7501.channel-override-negotiation-and-restart", Sync(Channel)),
            ("osc7501.reporter-run-dialog-and-compaction-lifecycle", Sync(Reporter)),
            ("osc7501.terminal-view-start-report-and-stop", TerminalView),
            ("auth.anthropic.login-copy-code-stores-auth-json-and-refreshes", LoginStoresAndRefreshes),
            ("auth.anthropic.login-browser-pasted-redirect-and-state-mismatch", BrowserLoginPastedRedirect),
            ("auth.logout-selects-and-removes-stored-credentials", LogoutRemovesStoredCredentials),
            ("auth.lock-access-denied-retried-briefly-on-windows-other-errors-fail-fast", AuthLockEpermRetries),
            ("auth.anthropic.live-route-stored-oauth-refreshes-mid-session-and-logout-falls-back", LiveStoredOAuthRefreshesMidSession),
            ("auth.anthropic.live-route-stored-key-env-precedence-and-federation", LiveAnthropicPrecedenceAndFederation),
            ("provider.anthropic.live-route-managed-effort-levels-markers-and-recorded-effort", LiveManagedEffortLevels),
            ("summary.compaction-and-branch-requests-match-upstream-per-family", SummaryRequestsFollowUpstream),
            ("provider.opencode.live-main-requests-carry-x-opencode-session", LiveOpenCodeSessionHeader),
            ("provider.azure.live-route-responses-completions-and-endpoint-errors", LiveAzureRoutes),
            ("live.long-session-2000-messages-10000-records-opens-and-sends-whole-transcript", LiveLongSessionOpensAndPrompts),
            ("mcp.session.global-config-direct-background-failure-report-and-no-mcp", McpProductionSession),
            ("mcp.session.oauth-server-sends-stored-mcp-auth-token", McpOAuthServerUsesStoredTokens),
            ("mcp.session.windows-command-resolution-and-cmd-escaping", McpStdioWindowsCommand),
            ("mcp.session.windows-command-never-taken-from-the-working-folder", McpStdioWindowsCommandIgnoresTheWorkingFolder),
            ("process.bare-program-names-never-come-from-the-current-folder", BareProgramNamesNeverComeFromTheCurrentFolder),
            ("wire.agent-settled.json-mode-record-with-aborted", JsonModeAgentSettled),
            ("wire.agent-settled.native-extension-observation-and-reported-failure", ExtensionAgentSettled),
            ("wire.rpc-bash.interactive-bang-commands-abort-and-bounded-deltas", InteractiveUserBash)
        };
        cases = [.. cases, .. Sync150Cases()];
        cases = [.. cases, .. Sync150CatalogCases()];
        cases = [.. cases, .. Sync150PinnedDependencyCases()];
        cases = [.. cases, .. Sync160McpCases()];
        var results = new List<object>(); var failures = 0;
        // The MCP stdio process layer is Windows-only (McpProcessLease), so its cross-spawn resolution case runs on Windows only.
        cases = [.. cases.Where(test => OperatingSystem.IsWindows() || !test.Id.StartsWith("mcp.session.windows-command-", StringComparison.Ordinal))];
        foreach (var test in cases)
        {
            try { await test.Run(); results.Add(new { test.Id, status = "PASS_AUTHORED_NATIVE_ONLY" }); }
            catch (Exception error) { failures++; results.Add(new { test.Id, status = "FAIL", failure = error.ToString() }); }
        }
        var report = new { sourceSha = Upstream, status = "AUTHORED NATIVE; NO UPSTREAM CAPTURE", failures, genuineSourceCasesCaptured = 0, results };
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        if (args.Length == 2)
        {
            await using var file = new FileStream(args[1], FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            await file.WriteAsync(Encoding.UTF8.GetBytes(json));
        }
        Console.WriteLine(json);
        return failures == 0 ? 0 : 1;
    }

    private static Func<Task> Sync(Action run) => () => { run(); return Task.CompletedTask; };
    private static void Check(bool value, string reason) { if (!value) throw new InvalidOperationException(reason); }
    private static void Equal<T>(T expected, T actual, string what)
    { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"{what}: expected <{expected}>, actual <{actual}>."); }
    private static void Names(IEnumerable<string> expected, IEnumerable<string> actual, string what) =>
        Check(expected.SequenceEqual(actual, StringComparer.Ordinal), $"{what}: expected [{string.Join(',', expected)}], actual [{string.Join(',', actual)}].");
    private static T Throws<T>(Action run, string what) where T : Exception
    {
        try { run(); } catch (T error) { return error; }
        throw new InvalidOperationException(what + ": expected " + typeof(T).Name + ".");
    }
    private static string Temp(string name) => Path.Combine(Path.GetFullPath(Path.GetTempPath()), "pisharp-cli-sync", name);
}
