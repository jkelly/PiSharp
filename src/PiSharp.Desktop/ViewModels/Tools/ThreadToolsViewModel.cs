// Decision 0020 (PiSharp Desktop tools): the Tools chip of a thread's header. Its popup lists the servers the thread could use (GET
// /v1/desk/mcp/servers?projectId=<the thread's project>) with a checkbox each, bound to the thread's choice (GET and PUT
// /v1/desk/threads/{sessionId}/mcp-servers). With no choice of its own (servers: null) the thread uses the default set, every enabled,
// trusted server, and the boxes show that set; checking or unchecking one saves an explicit list; "Use defaults" sends null again.
// Decision 0021: the popup also has the thread's Computer use switch, its approval mode and its grants (GET and PUT
// /v1/desk/computer/threads/{sessionId}, DELETE …/grants/{subject}).
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.Tools;

/// <summary>A server in the Tools popup.</summary>
public sealed partial class ThreadServerChoice : ObservableObject
{
    private readonly ThreadToolsViewModel owner;
    private bool quiet;

    internal ThreadServerChoice(ThreadToolsViewModel owner, McpServerInfo server, bool isChecked)
    {
        this.owner = owner;
        Server = server;
        this.isChecked = isChecked;
    }

    public McpServerInfo Server { get; }
    public string Name => Server.Name;
    public string ScopeLabel => Server.Scope == "project" ? "project" : "user";
    public string Dot => McpServerRow.StateDot(Server.State);

    /// <summary>A server that is off or not trusted cannot be picked here: Settings › Tools &amp; MCP turns it on.</summary>
    public bool IsAvailable => Server.Enabled && Server.Trusted;

    public string Note => !Server.Trusted ? "not trusted" : !Server.Enabled ? "off" : Server.Tools.Count switch
    {
        0 => "",
        1 => "1 tool",
        var count => count.ToString(CultureInfo.InvariantCulture) + " tools",
    };

    [ObservableProperty] private bool isChecked;

    partial void OnIsCheckedChanged(bool value)
    {
        if (!quiet) _ = owner.SaveAsync();
    }

    internal void SetQuietly(bool value)
    {
        quiet = true;
        try { IsChecked = value; }
        finally { quiet = false; }
    }
}

/// <summary>A thread's MCP servers.</summary>
public sealed partial class ThreadToolsViewModel : ObservableObject
{
    private readonly AppServices services;

    public ThreadToolsViewModel(AppServices services, string sessionId, string? projectId)
    {
        ArgumentNullException.ThrowIfNull(services);
        this.services = services;
        SessionId = sessionId;
        ProjectId = projectId;
    }

    public string SessionId { get; }
    public string? ProjectId { get; }
    public ObservableCollection<ThreadServerChoice> Servers { get; } = [];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Label), nameof(Hint))] private bool usesDefaults = true;
    [ObservableProperty] private bool isOpen;
    [ObservableProperty] private bool loaded;
    [ObservableProperty] private string? error;

    /// <summary>"Tools", or "Tools · 2" with the number of servers this thread uses, and " · computer" when computer use is on.</summary>
    public string Label => (Loaded && Servers.Count(server => server.IsChecked) is var count and > 0
        ? "Tools · " + count.ToString(CultureInfo.InvariantCulture)
        : "Tools") + (ComputerEnabled ? " · computer" : "");

    // ---- Decision 0021: computer use ----

    private bool quietComputer;

    /// <summary>The mode picker: "Use the default (…)" and the three modes.</summary>
    public ObservableCollection<ComputerModeOption> ComputerModeOptions { get; } = [];

    /// <summary>The thread's grants (<c>screen</c> and apps), each with a revoke button.</summary>
    public ObservableCollection<string> ComputerGrants { get; } = [];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Label))] private bool computerEnabled;
    [ObservableProperty] private ComputerModeOption? computerMode;
    [ObservableProperty] private bool computerAvailable = true;

    public bool HasComputerGrants => ComputerGrants.Count > 0;

    partial void OnComputerEnabledChanged(bool value)
    {
        if (!quietComputer) _ = SaveComputerAsync();
    }

    partial void OnComputerModeChanged(ComputerModeOption? value)
    {
        if (!quietComputer) _ = SaveComputerAsync();
    }

    /// <summary>Reads the thread's computer use, and the default mode for the picker's first entry.</summary>
    public async Task LoadComputerAsync()
    {
        if (!services.Host.IsConnected) return;
        try
        {
            var settings = await services.Host.Desk.ComputerSettingsAsync().ConfigureAwait(true);
            var choice = await services.Host.Desk.ThreadComputerAsync(SessionId).ConfigureAwait(true);
            ShowComputer(settings, choice);
        }
        catch (DurableApiException failure) when (failure.Code is "not_found") { ComputerAvailable = false; }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    /// <summary>Shows <paramref name="choice"/> without saving it.</summary>
    public void ShowComputer(ComputerSettingsInfo settings, ComputerChoiceInfo choice)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(choice);
        quietComputer = true;
        try
        {
            ComputerModeOptions.Clear();
            ComputerModeOptions.Add(new ComputerModeOption(null, $"Use the default ({ComputerModes.Label(settings.Mode)})", "Settings › Tools & MCP › Computer use."));
            foreach (var option in ComputerModes.Options) ComputerModeOptions.Add(option);
            ComputerEnabled = choice.Enabled;
            ComputerMode = ComputerModeOptions.FirstOrDefault(option => option.Mode == choice.Mode) ?? ComputerModeOptions[0];
            ComputerGrants.Clear();
            foreach (var grant in choice.Grants) ComputerGrants.Add(grant);
            OnPropertyChanged(nameof(HasComputerGrants));
        }
        finally { quietComputer = false; }
    }

    private async Task SaveComputerAsync()
    {
        Error = null;
        try
        {
            var choice = await services.Host.Desk.SetThreadComputerAsync(SessionId, ComputerEnabled, ComputerMode?.Mode).ConfigureAwait(true);
            quietComputer = true;
            try
            {
                ComputerGrants.Clear();
                foreach (var grant in choice.Grants) ComputerGrants.Add(grant);
                OnPropertyChanged(nameof(HasComputerGrants));
            }
            finally { quietComputer = false; }
        }
        catch (DurableApiException failure)
        {
            Error = failure.Message;
            await LoadComputerAsync().ConfigureAwait(true);
        }
    }

    /// <summary>Takes back one grant: the next screenshot or action in that app asks again.</summary>
    [RelayCommand]
    public async Task RevokeGrant(string subject)
    {
        Error = null;
        try
        {
            await services.Host.Desk.RevokeComputerGrantAsync(SessionId, subject).ConfigureAwait(true);
            ComputerGrants.Remove(subject);
            OnPropertyChanged(nameof(HasComputerGrants));
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    /// <summary>A <c>computer</c> event (a switch changed, or stop turned it off): re-reads once loaded.</summary>
    public Task OnComputerChangedAsync() => Loaded ? LoadComputerAsync() : Task.CompletedTask;

    public string Hint => UsesDefaults ? "Default servers: every enabled, trusted server." : "This thread's own choice of servers.";

    public bool IsEmpty => Loaded && Servers.Count == 0;

    partial void OnIsOpenChanged(bool value)
    {
        if (value) _ = LoadAsync();
    }

    partial void OnLoadedChanged(bool value)
    {
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>Reads the servers and the thread's choice.</summary>
    public async Task LoadAsync()
    {
        if (!services.Host.IsConnected) return;
        Error = null;
        try
        {
            var servers = await services.Host.Desk.McpServersAsync(ProjectId).ConfigureAwait(true);
            var choice = await services.Host.Desk.ThreadMcpServersAsync(SessionId).ConfigureAwait(true);
            Show(servers, choice);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        await LoadComputerAsync().ConfigureAwait(true);
    }

    /// <summary>Fills the list: the thread's own names checked, or the default set when <paramref name="choice"/> is null.</summary>
    public void Show(IReadOnlyList<McpServerInfo> servers, IReadOnlyList<string>? choice)
    {
        ArgumentNullException.ThrowIfNull(servers);
        UsesDefaults = choice is null;
        var chosen = choice?.ToHashSet(StringComparer.Ordinal);
        Servers.Clear();
        foreach (var server in servers.OrderBy(server => server.Scope == "project" ? 1 : 0).ThenBy(server => server.Name, StringComparer.OrdinalIgnoreCase))
            Servers.Add(new ThreadServerChoice(this, server, chosen?.Contains(server.Name) ?? (server.Enabled && server.Trusted)));
        Loaded = true;
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>The checked servers' names.</summary>
    public IReadOnlyList<string> Checked() => [.. Servers.Where(server => server.IsChecked).Select(server => server.Name)];

    /// <summary>Saves the checked servers as the thread's own list.</summary>
    internal async Task SaveAsync()
    {
        Error = null;
        try
        {
            await services.Host.Desk.SetThreadMcpServersAsync(SessionId, Checked()).ConfigureAwait(true);
            UsesDefaults = false;
        }
        catch (DurableApiException failure)
        {
            Error = failure.Message;
            await LoadAsync().ConfigureAwait(true);
        }
        OnPropertyChanged(nameof(Label));
    }

    /// <summary>Back to the default set (<c>servers: null</c>).</summary>
    [RelayCommand]
    public async Task UseDefaults()
    {
        Error = null;
        try
        {
            await services.Host.Desk.SetThreadMcpServersAsync(SessionId, null).ConfigureAwait(true);
            UsesDefaults = true;
            foreach (var server in Servers) server.SetQuietly(server.Server.Enabled && server.Server.Trusted);
            OnPropertyChanged(nameof(Label));
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    /// <summary>An <c>mcp</c> event: re-reads once the popup has been opened.</summary>
    public Task OnMcpChangedAsync() => Loaded ? LoadAsync() : Task.CompletedTask;
}
