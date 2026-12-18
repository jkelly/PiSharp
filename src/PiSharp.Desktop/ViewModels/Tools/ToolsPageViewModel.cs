// Decision 0020 (PiSharp Desktop tools): Settings › Tools & MCP (docs/desktop-host-api.md 5.5), in four tabs. MCP servers: the user servers
// plus a chosen project's, each with its state dot, Enable (PATCH enabled), Trust for project servers (PATCH trusted, after a warning that
// the server runs on this PC), Restart, Logs, Edit, Remove, and its tools with a policy menu each (PATCH toolPolicy); Add and Import open
// dialogs. Skills: name, scope and folder. Script tools: effect, scope, error, Trust for project tools, Reload. App tools: the desk_* tools,
// the outside-clients switch and the connect snippets, masked until revealed. `mcp` and `tools` desk events re-fetch what they name.
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.Tools;

/// <summary>Which servers, skills and script tools the page lists: the user's only, or the user's and a project's.</summary>
public sealed record ToolScope(string? ProjectId, string Label)
{
    public override string ToString() => Label;
}

/// <summary>A tool of an MCP server, with its policy menu.</summary>
public sealed partial class McpToolRow : ObservableObject
{
    private readonly ToolsPageViewModel owner;

    internal McpToolRow(ToolsPageViewModel owner, McpServerRow server, McpToolInfo tool)
    {
        this.owner = owner;
        Server = server;
        Tool = tool;
    }

    public McpServerRow Server { get; }
    public McpToolInfo Tool { get; }
    public string Name => Tool.Name;
    public string ToolName => Tool.ToolName;
    public string Description => Tool.Description ?? "";
    public bool IsReadOnly => Tool.ReadOnlyHint == true;
    public string? Policy => Tool.Policy;

    /// <summary>"Default", "Allow", "Ask" or "Deny".</summary>
    public string PolicyLabel => PolicyText(Tool.Policy);

    /// <summary><c>ok</c>, <c>warn</c>, <c>danger</c> or empty: the policy chip's colour.</summary>
    public string PolicyTone => Tool.Policy switch { "allow" => "ok", "ask" => "warn", "deny" => "danger", _ => "" };

    internal static string PolicyText(string? policy) => policy switch { "allow" => "Allow", "ask" => "Ask", "deny" => "Deny", _ => "Default" };

    /// <summary><c>allow</c>, <c>ask</c>, <c>deny</c> or <c>default</c> (no policy: the access mode decides).</summary>
    [RelayCommand]
    private Task SetPolicy(string policy) => owner.SetPolicyAsync(Server, this, policy == "default" ? null : policy);
}

/// <summary>An MCP server row.</summary>
public sealed partial class McpServerRow : ObservableObject
{
    private readonly ToolsPageViewModel owner;
    private bool quiet;

    internal McpServerRow(ToolsPageViewModel owner, McpServerInfo server, string? projectName, bool expanded, bool signingIn = false)
    {
        this.owner = owner;
        Server = server;
        ProjectName = projectName;
        isEnabled = server.Enabled;
        isExpanded = expanded;
        IsSigningIn = signingIn;
        foreach (var tool in server.Tools) Tools.Add(new McpToolRow(owner, this, tool));
    }

    /// <summary>Whether the server signs in with OAuth.</summary>
    public bool UsesOAuth => Server.Auth == "oauth";
    /// <summary>A sign-in of this server is waiting for the browser.</summary>
    public bool IsSigningIn { get; }
    public bool CanSignIn => UsesOAuth && Server.SignedIn != true && Server.Enabled && Server.Trusted && !IsSigningIn;
    public bool CanSignOut => UsesOAuth && Server.SignedIn == true && !IsSigningIn;
    public string SignInText => Server.State == "needs-auth" ? "Sign in" : "Sign in…";

    public McpServerInfo Server { get; }
    public string Name => Server.Name;
    public string? ProjectId => Server.ProjectId;
    public string? ProjectName { get; }
    public bool IsProject => Server.Scope == "project";
    public bool IsTrusted => Server.Trusted;
    // Security review 2026-12-17 (H3): user servers need trust too (an agent's write could add one to the data folder's mcp.json).
    public bool NeedsTrust => !Server.Trusted;
    public bool CanUntrust => Server.Trusted;
    public string ScopeLabel => IsProject ? "Project" + (ProjectName is { Length: > 0 } name ? " · " + name : "") : "User";
    public string TransportLabel => Server.Transport == "http" ? "HTTP" : "stdio";
    public string? Error => Server.Error is { Length: > 0 } error ? error : null;
    public string? Source => Server.Source;
    public ObservableCollection<McpToolRow> Tools { get; } = [];

    /// <summary>The command line, or the URL.</summary>
    public string Summary => Server.Transport == "http"
        ? Server.Url ?? ""
        : string.Join(' ', new[] { Server.Command ?? "" }.Concat(Server.Args ?? []).Where(part => part.Length > 0).Select(Quote));

    public string ToolsText => Tools.Count switch
    {
        0 => Server.State == "connected" ? "No tools" : "Tools show once it connects",
        1 => "1 tool",
        var count => count.ToString(CultureInfo.InvariantCulture) + " tools",
    };

    /// <summary>The <c>Dot</c> style's tag.</summary>
    public string Dot => StateDot(Server.State);

    public string StateText => StateLabel(Server.State);

    [ObservableProperty] private bool isEnabled;
    [ObservableProperty] private bool isExpanded;

    partial void OnIsEnabledChanged(bool value)
    {
        if (!quiet) _ = owner.SetEnabledAsync(this, value);
    }

    internal void SetEnabledQuietly(bool value)
    {
        quiet = true;
        try { IsEnabled = value; }
        finally { quiet = false; }
    }

    [RelayCommand] private void ToggleExpanded() => IsExpanded = !IsExpanded;
    [RelayCommand] private void Edit() => owner.EditServer(this);
    [RelayCommand] private Task Trust() => owner.TrustAsync(this);
    [RelayCommand] private Task Untrust() => owner.UntrustAsync(this);
    [RelayCommand] private Task Restart() => owner.RestartAsync(this);
    [RelayCommand] private Task Logs() => owner.ShowLogsAsync(this);
    [RelayCommand] private Task Remove() => owner.RemoveAsync(this);
    [RelayCommand] private Task SignIn() => owner.SignInAsync(this);
    [RelayCommand] private Task SignOut() => owner.SignOutAsync(this);
    [RelayCommand] private Task CancelSignIn() => owner.CancelSignInAsync(this);
    [RelayCommand] private Task PasteRedirect() => owner.PasteRedirectAsync(this);

    internal static string StateDot(string state) => state switch
    {
        "connected" => "ok",
        "connecting" => "running",
        "failed" => "failed",
        "needs-auth" or "untrusted" => "waiting",
        _ => "idle",
    };

    internal static string StateLabel(string state) => state switch
    {
        "connected" => "Connected",
        "connecting" => "Connecting…",
        "failed" => "Failed",
        "needs-auth" => "Needs sign-in",
        "untrusted" => "Not trusted",
        "disabled" => "Off",
        "idle" => "Idle: connects when a thread uses it",
        var other => other,
    };

    private static string Quote(string part) => part.Contains(' ', StringComparison.Ordinal) ? "\"" + part + "\"" : part;
}

/// <summary>A skill row.</summary>
public sealed partial class SkillRow(ToolsPageViewModel owner, SkillInfo skill) : ObservableObject
{
    public SkillInfo Skill { get; } = skill;
    public string Name => Skill.Name;
    public string Description => Skill.Description ?? "";
    public string ScopeLabel => Skill.Scope == "project" ? "Project" : "User";
    public string Path => Skill.Path;

    /// <summary>Opens the skill's folder in Explorer (only on a click).</summary>
    [RelayCommand] private void OpenFolder() => owner.OpenSkillFolder(this);
}

/// <summary>A script tool row.</summary>
public sealed partial class ScriptToolRow : ObservableObject
{
    private readonly ToolsPageViewModel owner;
    private bool quiet;

    internal ScriptToolRow(ToolsPageViewModel owner, ScriptToolInfo tool)
    {
        this.owner = owner;
        Tool = tool;
        isTrusted = tool.Trusted;
    }

    public ScriptToolInfo Tool { get; }
    public string Name => Tool.Name;
    public string ToolName => Tool.ToolName;
    public string Description => Tool.Description ?? "";
    public bool IsProject => Tool.Scope == "project";
    public string ScopeLabel => IsProject ? "Project" : "User";
    public string Effect => Tool.Effect;
    /// <summary><c>ok</c> for read, <c>warn</c> for write and exec: the effect chip's colour.</summary>
    public string EffectTone => Tool.Effect == "read" ? "ok" : "warn";
    public string Path => Tool.Path;
    public string? Error => Tool.Error is { Length: > 0 } error ? error : null;

    [ObservableProperty] private bool isTrusted;

    partial void OnIsTrustedChanged(bool value)
    {
        if (!quiet) _ = owner.SetScriptTrustAsync(this, value);
    }

    internal void SetTrustedQuietly(bool value)
    {
        quiet = true;
        try { IsTrusted = value; }
        finally { quiet = false; }
    }
}

/// <summary>Settings › Tools &amp; MCP.</summary>
public sealed partial class ToolsPageViewModel : ObservableObject
{
    private readonly AppServices services;
    private readonly IReadOnlyList<DeskProject> projects;
    private bool quiet;

    public ToolsPageViewModel(AppServices services, IReadOnlyList<DeskProject>? projects = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        this.services = services;
        this.projects = projects ?? [];
        Scopes = [new ToolScope(null, "User only"), .. this.projects.Select(project => new ToolScope(project.Id, "User and " + project.Name))];
        selectedScope = Scopes.Count > 1 ? Scopes[1] : Scopes[0];
        Computer = new ComputerSettingsViewModel(services);
    }

    /// <summary>Shows a dialog (the main window's overlay). Tests replace it.</summary>
    public Action<OverlayViewModel> ShowDialog { get; set; } = _ => { };

    public IReadOnlyList<ToolScope> Scopes { get; }
    public ObservableCollection<McpServerRow> Servers { get; } = [];
    public ObservableCollection<SkillRow> Skills { get; } = [];
    public ObservableCollection<ScriptToolRow> ScriptTools { get; } = [];
    public IReadOnlyList<AppToolInfo> AppTools => DeskToolCatalog.Tools;

    /// <summary>Decision 0021: the Computer use tab.</summary>
    public ComputerSettingsViewModel Computer { get; }

    /// <summary><c>mcp</c>, <c>skills</c>, <c>scripts</c>, <c>app</c> or <c>computer</c>.</summary>
    [ObservableProperty] private string tab = "mcp";
    [ObservableProperty] private ToolScope selectedScope;
    [ObservableProperty] private string? error;
    [ObservableProperty] private string? notice;
    [ObservableProperty] private bool loaded;
    [ObservableProperty] private bool allowOutsideChanges;
    [ObservableProperty] private McpConnectInfo? connect;
    [ObservableProperty] private bool revealToken;

    public string? ProjectId => SelectedScope.ProjectId;
    public string? ProjectName => projects.FirstOrDefault(project => project.Id == ProjectId)?.Name;
    public bool HasProject => ProjectId is not null;

    /// <summary>The Claude Code command, masked unless <see cref="RevealToken"/>.</summary>
    public string ClaudeCodeText => Shown(Connect?.ClaudeCode ?? "");

    /// <summary>The <c>mcpServers</c> entry, masked unless <see cref="RevealToken"/>.</summary>
    public string JsonText => Shown(Connect?.JsonText ?? "");

    public string EndpointText => Connect?.Url ?? "";

    public string RevealLabel => RevealToken ? "Hide token" : "Show token";

    private string Shown(string text) => RevealToken ? text : services.Host.MaskToken(text);

    partial void OnConnectChanged(McpConnectInfo? value) => Snippets();
    partial void OnRevealTokenChanged(bool value) => Snippets();

    private void Snippets()
    {
        OnPropertyChanged(nameof(ClaudeCodeText));
        OnPropertyChanged(nameof(JsonText));
        OnPropertyChanged(nameof(EndpointText));
        OnPropertyChanged(nameof(RevealLabel));
    }

    partial void OnSelectedScopeChanged(ToolScope value)
    {
        OnPropertyChanged(nameof(ProjectId));
        OnPropertyChanged(nameof(ProjectName));
        OnPropertyChanged(nameof(HasProject));
        if (Loaded) _ = RefreshAllAsync();
    }

    partial void OnAllowOutsideChangesChanged(bool value)
    {
        if (!quiet) _ = SetOutsideClientsAsync(value);
    }

    [RelayCommand] private void ShowTab(string name) => Tab = name;

    /// <summary>Loads every tab.</summary>
    [RelayCommand]
    public async Task LoadAsync()
    {
        if (!services.Host.IsConnected) return;
        Error = null;
        await RefreshAllAsync().ConfigureAwait(true);
        await Guard(async () =>
        {
            var allow = await services.Host.Desk.OutsideClientsAsync().ConfigureAwait(true);
            Quietly(() => AllowOutsideChanges = allow);
        }).ConfigureAwait(true);
        await Guard(async () => Connect = await services.Host.Desk.McpConnectAsync().ConfigureAwait(true)).ConfigureAwait(true);
        await Computer.LoadAsync().ConfigureAwait(true);
        Loaded = true;
    }

    private async Task RefreshAllAsync()
    {
        await RefreshServersAsync().ConfigureAwait(true);
        await RefreshScriptsAndSkillsAsync().ConfigureAwait(true);
    }

    /// <summary>Re-reads the servers, keeping which rows are open.</summary>
    [RelayCommand]
    public Task RefreshServersAsync() => Guard(async () =>
    {
        var servers = await services.Host.Desk.McpServersAsync(ProjectId).ConfigureAwait(true);
        var open = Servers.Where(row => row.IsExpanded).Select(Key).ToHashSet(StringComparer.Ordinal);
        Servers.Clear();
        foreach (var server in servers.OrderBy(server => server.Scope == "project" ? 1 : 0).ThenBy(server => server.Name, StringComparer.OrdinalIgnoreCase))
            Servers.Add(Row(server, open.Contains(Key(server))));
    });

    /// <summary>Re-reads skills and script tools.</summary>
    public async Task RefreshScriptsAndSkillsAsync()
    {
        await Guard(async () =>
        {
            var skills = await services.Host.Desk.SkillsAsync(ProjectId).ConfigureAwait(true);
            Skills.Clear();
            foreach (var skill in skills) Skills.Add(new SkillRow(this, skill));
        }).ConfigureAwait(true);
        await Guard(async () =>
        {
            var tools = await services.Host.Desk.ScriptToolsAsync(ProjectId).ConfigureAwait(true);
            ScriptTools.Clear();
            foreach (var tool in tools) ScriptTools.Add(new ScriptToolRow(this, tool));
        }).ConfigureAwait(true);
    }

    /// <summary>An <c>mcp</c> event: re-reads the servers once the page has loaded.</summary>
    public Task OnMcpChangedAsync(McpChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (!Loaded) return Task.CompletedTask;
        if (change.ProjectId is { } project && project != ProjectId) return Task.CompletedTask;
        return RefreshServersAsync();
    }

    /// <summary>A <c>tools</c> event: re-reads skills and script tools once the page has loaded.</summary>
    public Task OnToolsChangedAsync() => Loaded ? RefreshScriptsAndSkillsAsync() : Task.CompletedTask;

    private McpServerRow Row(McpServerInfo server, bool expanded) =>
        new(this, server, projects.FirstOrDefault(project => project.Id == server.ProjectId)?.Name, expanded, signIns.ContainsKey(Key(server)));

    // ---- OAuth sign-in ----

    /// <summary>The running sign-in of each server row (its key → the sign-in's id).</summary>
    private readonly Dictionary<string, string> signIns = new(StringComparer.Ordinal);

    /// <summary>How often a sign-in is checked, and for how long.</summary>
    internal static TimeSpan SignInPoll { get; set; } = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SignInLimit = TimeSpan.FromMinutes(11);

    /// <summary>Starts a sign-in, opens its URL in the browser and waits for it to end.</summary>
    internal Task SignInAsync(McpServerRow row) => Guard(async () =>
    {
        var key = Key(row);
        var started = await services.Host.Desk.StartMcpSignInAsync(row.Name, row.ProjectId).ConfigureAwait(true);
        signIns[key] = started.Id;
        Refresh(row.Server);
        try
        {
            var current = started;
            var opened = false;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (current.State == "pending" && watch.Elapsed < SignInLimit)
            {
                if (!opened && current.Url is { Length: > 0 } url)
                {
                    services.Shell.Open(url);
                    opened = true;
                    Notice = $"Finish signing in to {row.Name} in your browser. If the browser can't get back to the app, copy the address it ends on and choose Paste redirect URL.";
                }
                await Task.Delay(SignInPoll).ConfigureAwait(true);
                if (!signIns.TryGetValue(key, out var id) || id != started.Id) return;
                current = await services.Host.Desk.McpSignInAsync(started.Id).ConfigureAwait(true);
            }
            Notice = current.State switch
            {
                "done" => "Signed in to " + row.Name + ".",
                "cancelled" => "Sign-in cancelled.",
                "pending" => "The sign-in to " + row.Name + " timed out.",
                _ => null,
            };
            if (current.State == "failed") Error = $"Signing in to {row.Name} failed: {current.Error}";
        }
        finally
        {
            if (signIns.TryGetValue(key, out var id) && id == started.Id) signIns.Remove(key);
            await RefreshServersAsync().ConfigureAwait(true);
        }
    });

    /// <summary>Answers the running sign-in with the redirect URL on the clipboard.</summary>
    internal Task PasteRedirectAsync(McpServerRow row) => Guard(async () =>
    {
        if (!signIns.TryGetValue(Key(row), out var id)) return;
        var text = services.Shell.PasteText()?.Trim();
        if (text is null || !Uri.TryCreate(text, UriKind.Absolute, out _))
        {
            Error = "Copy the full address from the browser's address bar first (it starts with http://127.0.0.1).";
            return;
        }
        await services.Host.Desk.CompleteMcpSignInAsync(id, text).ConfigureAwait(true);
    });

    internal Task CancelSignInAsync(McpServerRow row) => Guard(async () =>
    {
        if (signIns.TryGetValue(Key(row), out var id)) await services.Host.Desk.CancelMcpSignInAsync(id).ConfigureAwait(true);
    });

    internal Task SignOutAsync(McpServerRow row)
    {
        if (!services.Shell.Confirm("Sign out of " + row.Name + "?", $"The app forgets {row.Name}'s sign-in. Threads lose its tools until you sign in again.")) return Task.CompletedTask;
        return Guard(async () =>
        {
            Replace(await services.Host.Desk.SignOutMcpServerAsync(row.Name, row.ProjectId).ConfigureAwait(true));
            Notice = "Signed out of " + row.Name + ".";
        });
    }

    /// <summary>Redraws a row (its sign-in state changed).</summary>
    private void Refresh(McpServerInfo server) => Replace(server);

    private static string Key(McpServerRow row) => Key(row.Server);
    private static string Key(McpServerInfo server) => server.Scope + "|" + server.ProjectId + "|" + server.Name;

    /// <summary>Puts the host's answer in place of <paramref name="server"/>'s row (or adds it).</summary>
    internal void Replace(McpServerInfo server)
    {
        var index = Servers.ToList().FindIndex(row => Key(row) == Key(server));
        if (index < 0)
        {
            Servers.Add(Row(server, expanded: false));
            return;
        }
        Servers[index] = Row(server, Servers[index].IsExpanded);
    }

    // ---- MCP servers ----

    [RelayCommand]
    private void AddServer() => ShowDialog(new McpServerEditorViewModel(services, this, null, ProjectId, ProjectName));

    internal void EditServer(McpServerRow row) => ShowDialog(new McpServerEditorViewModel(services, this, row.Server, row.ProjectId, row.ProjectName));

    [RelayCommand]
    private async Task ImportServers()
    {
        var import = new McpImportViewModel(services, this, ProjectId, ProjectName);
        ShowDialog(import);
        await import.LoadAsync().ConfigureAwait(true);
    }

    internal Task SetEnabledAsync(McpServerRow row, bool enabled) => Guard(async () =>
    {
        try { Replace(await services.Host.Desk.UpdateMcpServerAsync(row.Name, row.ProjectId, enabled: enabled).ConfigureAwait(true)); }
        catch (DurableApiException)
        {
            row.SetEnabledQuietly(!enabled);
            throw;
        }
    });

    /// <summary>The warning shown before a server is trusted.</summary>
    public static string TrustWarning(McpServerInfo server)
    {
        ArgumentNullException.ThrowIfNull(server);
        var what = server.Transport == "http"
            ? $"connects to {server.Url} and sends it whatever its tools are given"
            : $"runs this command on this PC, with your permissions: {string.Join(' ', new[] { server.Command ?? "" }.Concat(server.Args ?? []))}";
        if (server.Scope != "project")
            return $"{server.Name} is in your {server.Source ?? "mcp.json"}, but was not added through the app (an agent or another program may have " +
                $"written it). Once trusted, the host {what}, whenever a thread uses it. Only trust a server you know. Any change to its config makes " +
                "it untrusted again.";
        return $"{server.Name} comes from the project's {server.Source ?? ".pisharp\\mcp.json"}. Once trusted, the host {what}, whenever a thread of " +
            "this project uses it. Only trust a server you know. Any change to its config makes it untrusted again.";
    }

    internal Task TrustAsync(McpServerRow row)
    {
        if (!services.Shell.Confirm("Trust " + row.Name + "?", TrustWarning(row.Server))) return Task.CompletedTask;
        return Guard(async () => Replace(await services.Host.Desk.UpdateMcpServerAsync(row.Name, row.ProjectId, trusted: true).ConfigureAwait(true)));
    }

    internal Task UntrustAsync(McpServerRow row) =>
        Guard(async () => Replace(await services.Host.Desk.UpdateMcpServerAsync(row.Name, row.ProjectId, trusted: false).ConfigureAwait(true)));

    internal Task RestartAsync(McpServerRow row) => Guard(async () =>
    {
        Notice = "Restarting " + row.Name + "…";
        Replace(await services.Host.Desk.RestartMcpServerAsync(row.Name, row.ProjectId).ConfigureAwait(true));
        Notice = row.Name + " restarted.";
    });

    internal async Task ShowLogsAsync(McpServerRow row)
    {
        var logs = new McpLogsViewModel(services, row.Name, row.ProjectId);
        ShowDialog(logs);
        await logs.LoadAsync().ConfigureAwait(true);
    }

    internal Task RemoveAsync(McpServerRow row)
    {
        var where = row.IsProject ? "the project's .pisharp\\mcp.json" : "your mcp.json";
        if (!services.Shell.Confirm("Remove " + row.Name, $"Remove {row.Name} from {where}? Threads stop getting its tools. Its secrets stay stored.")) return Task.CompletedTask;
        return Guard(async () =>
        {
            await services.Host.Desk.RemoveMcpServerAsync(row.Name, row.ProjectId).ConfigureAwait(true);
            Servers.Remove(row);
        });
    }

    internal Task SetPolicyAsync(McpServerRow server, McpToolRow tool, string? policy) => Guard(async () =>
    {
        var change = new Dictionary<string, string?>(StringComparer.Ordinal) { [tool.Name] = policy };
        Replace(await services.Host.Desk.UpdateMcpServerAsync(server.Name, server.ProjectId, toolPolicy: change).ConfigureAwait(true));
    });

    // ---- skills and script tools ----

    internal void OpenSkillFolder(SkillRow row)
    {
        var path = row.Path;
        if (path.Length == 0) return;
        var folder = path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? System.IO.Path.GetDirectoryName(path) ?? path : path;
        services.Shell.Open(folder);
    }

    internal Task SetScriptTrustAsync(ScriptToolRow row, bool trusted)
    {
        // Security review 2026-12-17 (H3, M7): user tools need trust too, trust covers every file in the tool's folder, and only a user
        // read tool runs without asking.
        if (trusted && !services.Shell.Confirm("Trust " + row.Name + "?",
                (row.IsProject
                    ? $"{row.Name} is a project script tool ({row.Path}). Once trusted, threads of this project can run its command on this PC, with your permissions, after asking under Ask and Allow list."
                    : $"{row.Name} is a script tool in the app's data folder ({row.Path}). Once trusted, threads can run its command on this PC, with your permissions" +
                      (row.Effect == "read" ? ", without asking." : ", after asking under Ask and Allow list.")) +
                " Any change to a file in its folder makes it untrusted again."))
        {
            row.SetTrustedQuietly(false);
            return Task.CompletedTask;
        }
        return Guard(async () =>
        {
            try
            {
                var updated = await services.Host.Desk.SetScriptToolTrustAsync(row.Name, row.IsProject ? ProjectId : null, trusted).ConfigureAwait(true);
                var index = ScriptTools.IndexOf(row);
                if (index >= 0) ScriptTools[index] = new ScriptToolRow(this, updated);
            }
            catch (DurableApiException)
            {
                row.SetTrustedQuietly(!trusted);
                throw;
            }
        });
    }

    [RelayCommand]
    private Task ReloadScripts() => Guard(async () =>
    {
        await services.Host.Desk.ReloadScriptToolsAsync().ConfigureAwait(true);
        await RefreshScriptsAndSkillsAsync().ConfigureAwait(true);
        Notice = "Script tools reloaded.";
    });

    // ---- app tools ----

    private async Task SetOutsideClientsAsync(bool allow)
    {
        if (allow && !services.Shell.Confirm("Let outside clients change the app?",
                "Agents outside PiSharp Desktop that hold the host's token (Claude Code, for example) will be able to create, change and run tasks, start " +
                "threads and add MCP servers, without asking, because there is no thread to ask in. Turn it off again to stop them."))
        {
            Quietly(() => AllowOutsideChanges = false);
            return;
        }
        await Guard(async () =>
        {
            try
            {
                var on = await services.Host.Desk.SetOutsideClientsAsync(allow).ConfigureAwait(true);
                Quietly(() => AllowOutsideChanges = on);
            }
            catch (DurableApiException)
            {
                Quietly(() => AllowOutsideChanges = !allow);
                throw;
            }
        }).ConfigureAwait(true);
    }

    [RelayCommand] private void ToggleReveal() => RevealToken = !RevealToken;

    /// <summary>Copies the unmasked Claude Code command.</summary>
    [RelayCommand]
    private void CopyClaudeCode()
    {
        if (Connect is { ClaudeCode.Length: > 0 } info)
        {
            services.Shell.Copy(info.ClaudeCode);
            Notice = "Command copied. It holds the host's token.";
        }
    }

    /// <summary>Copies the unmasked JSON entry.</summary>
    [RelayCommand]
    private void CopyJson()
    {
        if (Connect is { } info && info.JsonText.Length > 0)
        {
            services.Shell.Copy(info.JsonText);
            Notice = "JSON copied. It holds the host's token.";
        }
    }

    [RelayCommand] private void DismissError() => Error = null;

    private void Quietly(Action change)
    {
        quiet = true;
        try { change(); }
        finally { quiet = false; }
    }

    private async Task Guard(Func<Task> work)
    {
        try { await work().ConfigureAwait(true); }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
    }
}
