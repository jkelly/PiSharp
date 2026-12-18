// Decision 0019 (PiSharp Desktop): Settings, as in the mockup's sections. Accounts (GET /v1/desk/accounts; add an API key, sign in to ChatGPT
// or GitHub Copilot by browser or device code and poll the flow; remove), Defaults for new threads (kept by the app), Tools (the Workbench
// ToolsSettings approval mode; PUT /v1/desk/settings/tools), Host (status, autostart, stop or restart), Appearance (dark or light) and
// About. Keys are sent once and never shown or kept by the app. Tools & MCP (decision 0020) is ToolsPageViewModel, loaded when it is first shown.
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Desktop.ViewModels.LocalModels;
using PiSharp.Desktop.ViewModels.Network;
using PiSharp.Desktop.ViewModels.Providers;
using PiSharp.Desktop.ViewModels.Tools;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels;

/// <summary>A provider an API key can be added for.</summary>
public sealed record KeyProvider(string Id, string Name);

/// <summary>An account row.</summary>
public sealed record AccountRow(DeskAccount Account)
{
    public string Title => Account.Label is { Length: > 0 } label ? label : Account.Provider;
    public string Detail => string.Join(" · ", new[]
    {
        Account.Kind switch { "apiKey" => "API key", "oauth" => "Signed in", "environment" => "Environment variable", "ambient" => "Ambient", var k => k },
        Account.Masked, Account.Plan,
    }.Where(part => !string.IsNullOrEmpty(part)));
    public string Status => Account.Status ?? "";
    /// <summary><c>ok</c>, <c>warn</c> or <c>danger</c>: the status chip's colour.</summary>
    public string Tone => (Account.Status ?? "").ToLowerInvariant() switch
    {
        "valid" or "ok" or "signed in" or "signedin" or "connected" => "ok",
        "rate limited" or "ratelimited" or "expiring" => "warn",
        "invalid" or "error" or "expired" or "failed" => "danger",
        _ => "",
    };
    public bool IsOAuth => Account.Kind == "oauth";
}

/// <summary>Settings.</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppServices services;
    private readonly Action<string> applyTheme;
    private ToolsSettings tools = new();
    private string preferredThinking;
    private bool syncingThinking;

    public SettingsViewModel(AppServices services, DeskModelCatalog catalog, Action<string> applyTheme, IReadOnlyList<DeskProject>? projects = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        this.services = services;
        CustomProvidersPage = new CustomProvidersPageViewModel(services);
        LocalModelsPage = new LocalModelsPageViewModel(services);
        NetworkPage = new NetworkSettingsViewModel(services);
        ToolsPage = new ToolsPageViewModel(services, projects);
        HarnessesPage = new HarnessesSettingsViewModel(services);
        this.applyTheme = applyTheme;
        var prefs = services.Preferences;
        DefaultPicker.Load(catalog, prefs.DefaultProvider is { } p && prefs.DefaultModel is { } m ? new ModelRef(p, m) : null);
        preferredThinking = prefs.DefaultThinking;
        thinkingChoices = Choices.ThinkingFor(DefaultPicker.Model);
        defaultThinking = Choices.ClampThinking(preferredThinking, thinkingChoices);
        DefaultPicker.Changed += selected =>
        {
            services.Preferences.DefaultProvider = selected.Provider;
            services.Preferences.DefaultModel = selected.ModelId;
            SyncThinkingChoices(saveIfChanged: true);
            services.SavePreferences();
        };
        defaultAccess = Choices.AccessOf(prefs.DefaultAccess);
        defaultWorktree = prefs.DefaultWorkspace == "worktree";
        theme = prefs.Theme;
        notifyApprovals = prefs.NotifyApprovals;
    }

    public IReadOnlyList<string> Sections { get; } = ["Accounts", CustomProviders, LocalModels, Network, "Defaults", "Tools", ToolsAndMcp, HarnessesSection, "Host", "Appearance", "About"];

    /// <summary>The Custom providers section's name.</summary>
    public const string CustomProviders = "Custom providers";

    /// <summary>The Local models section's name.</summary>
    public const string LocalModels = "Local models";

    /// <summary>The Network section's name.</summary>
    public const string Network = "Network";

    /// <summary>The Tools &amp; MCP section's name.</summary>
    public const string ToolsAndMcp = "Tools & MCP";

    /// <summary>Settings › Custom providers.</summary>
    public CustomProvidersPageViewModel CustomProvidersPage { get; }

    /// <summary>Settings › Local models.</summary>
    public LocalModelsPageViewModel LocalModelsPage { get; }

    /// <summary>Settings › Network.</summary>
    public NetworkSettingsViewModel NetworkPage { get; }

    /// <summary>Decision 0022: the Harnesses section's name.</summary>
    public const string HarnessesSection = "Harnesses";

    /// <summary>Settings › Tools &amp; MCP.</summary>
    public ToolsPageViewModel ToolsPage { get; }
    /// <summary>Settings › Harnesses (decision 0022).</summary>
    public HarnessesSettingsViewModel HarnessesPage { get; }
    public ObservableCollection<AccountRow> Accounts { get; } = [];
    public IReadOnlyList<KeyProvider> KeyProviders { get; } =
    [
        new("anthropic", "Anthropic"), new("openai", "OpenAI"), new("azure", "Azure OpenAI"),
        new("openrouter", "OpenRouter"), new("xai", "xAI"), new("google", "Google"),
        new("mistral", "Mistral"), new("deepseek", "DeepSeek"),
        new("groq", "Groq"), new("cerebras", "Cerebras"), new("together", "Together AI"),
        new("fireworks", "Fireworks"), new("perplexity", "Perplexity"),
    ];
    public ModelPicker DefaultPicker { get; } = new();
    [ObservableProperty] private IReadOnlyList<Choice> thinkingChoices;
    public IReadOnlyList<Choice> AccessChoices => Choices.Access;
    public IReadOnlyList<Choice> ApprovalModes { get; } =
    [
        new("ask", "Ask", "Every tool that changes something asks first."),
        new("allowList", "Allow list", "Rules below run without asking; anything else asks."),
        new("auto", "Auto", "Nothing asks. The command guard catches common destructive commands, as a guard against accidents rather than a security boundary."),
    ];

    [ObservableProperty] private string section = "Accounts";
    [ObservableProperty] private string? error;
    [ObservableProperty] private string? notice;

    // Accounts
    [ObservableProperty] private bool isAddingKey;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsAzureKeyProvider))] private KeyProvider? keyProvider;
    [ObservableProperty] private string keyLabel = "";
    [ObservableProperty] private string keyBaseUrl = "";
    [ObservableProperty] private string azureBaseUrl = "";
    [ObservableProperty] private string azureResourceName = "";
    [ObservableProperty] private string azureApiVersion = "";
    [ObservableProperty] private string azureDeploymentMap = "";
    [ObservableProperty] private string? signInCode;
    [ObservableProperty] private string? signInUrl;
    [ObservableProperty] private string? signInState;

    public bool IsAzureKeyProvider => KeyProvider?.Id == "azure";

    // Defaults
    [ObservableProperty] private Choice defaultThinking;
    [ObservableProperty] private Choice defaultAccess;
    [ObservableProperty] private bool defaultWorktree;

    // Tools
    [ObservableProperty] private Choice? approvalMode;
    [ObservableProperty] private string workingDirectory = "";
    [ObservableProperty] private int allowRules;

    // Host
    [ObservableProperty] private DeskStatus? status;
    [ObservableProperty] private bool autostart;
    [ObservableProperty] private string hostUrl = "";

    // Appearance
    [ObservableProperty] private string theme;
    [ObservableProperty] private bool notifyApprovals;

    public string DataDirectory => services.Host.DataDirectory;
    public string AppVersion => typeof(SettingsViewModel).Assembly.GetName().Version?.ToString() ?? "";
    public bool IsDark => Theme != "light";

    partial void OnThemeChanged(string value)
    {
        OnPropertyChanged(nameof(IsDark));
        services.Preferences.Theme = value;
        services.SavePreferences();
        applyTheme(value);
    }

    partial void OnNotifyApprovalsChanged(bool value)
    {
        services.Preferences.NotifyApprovals = value;
        services.SavePreferences();
    }

    partial void OnDefaultThinkingChanged(Choice value)
    {
        if (syncingThinking || value is null) return;
        preferredThinking = value.Value;
        services.Preferences.DefaultThinking = value.Value;
        services.SavePreferences();
    }

    private void SyncThinkingChoices(bool saveIfChanged)
    {
        var next = Choices.ThinkingFor(DefaultPicker.Model);
        var target = Choices.ClampThinking(preferredThinking, next);
        syncingThinking = true;
        try
        {
            ThinkingChoices = next;
            DefaultThinking = target;
        }
        finally { syncingThinking = false; }
        if (saveIfChanged && services.Preferences.DefaultThinking != target.Value)
            services.Preferences.DefaultThinking = target.Value;
    }

    partial void OnDefaultAccessChanged(Choice value)
    {
        services.Preferences.DefaultAccess = value.Value;
        services.SavePreferences();
    }

    partial void OnDefaultWorktreeChanged(bool value)
    {
        services.Preferences.DefaultWorkspace = value ? "worktree" : "in-place";
        services.SavePreferences();
    }

    private bool loadingTools;

    partial void OnApprovalModeChanged(Choice? value)
    {
        if (!loadingTools && value is not null) _ = SaveToolsAsync();
    }

    [RelayCommand] private void Show(string name) => Section = name;

    partial void OnSectionChanged(string value)
    {
        if (value == CustomProviders && !CustomProvidersPage.Loaded) _ = CustomProvidersPage.LoadAsync();
        if (value == LocalModels && !LocalModelsPage.Loaded) _ = LocalModelsPage.LoadAsync();
        if (value == Network && !NetworkPage.Loaded) _ = NetworkPage.LoadAsync();
        if (value == ToolsAndMcp && !ToolsPage.Loaded) _ = ToolsPage.LoadAsync();
        if (value == HarnessesSection && !HarnessesPage.Loaded) _ = HarnessesPage.LoadAsync();
    }

    /// <summary>Refreshes Defaults picker and open Custom providers page when models or accounts change.</summary>
    public void RefreshCatalog(DeskModelCatalog catalog)
    {
        var prefs = services.Preferences;
        DefaultPicker.Load(catalog, prefs.DefaultProvider is { } p && prefs.DefaultModel is { } m ? new ModelRef(p, m) : DefaultPicker.Selected);
        SyncThinkingChoices(saveIfChanged: false);
    }
    [RelayCommand] private void SetTheme(string name) => Theme = name;

    /// <summary>Loads accounts, tools and host status.</summary>
    [RelayCommand]
    public async Task LoadAsync()
    {
        Error = null;
        if (!services.Host.IsConnected) return;
        try
        {
            var accounts = await services.Host.Desk.AccountsAsync().ConfigureAwait(true);
            Accounts.Clear();
            foreach (var account in accounts) Accounts.Add(new AccountRow(account));
            tools = await services.Host.Desk.ToolsAsync().ConfigureAwait(true);
            loadingTools = true;
            try
            {
                ApprovalMode = ApprovalModes.FirstOrDefault(mode => mode.Value == tools.ApprovalMode) ?? ApprovalModes[0];
                WorkingDirectory = tools.WorkingDirectory ?? "";
                AllowRules = tools.AllowList?.Count ?? 0;
            }
            finally { loadingTools = false; }
            Status = await services.Host.Desk.StatusAsync().ConfigureAwait(true);
            Autostart = Status.Autostart;
            HostUrl = services.Host.Info?.Url.ToString() ?? "";
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    private async Task SaveToolsAsync()
    {
        try
        {
            tools = await services.Host.Desk.SaveToolsAsync(tools with
            {
                ApprovalMode = ApprovalMode?.Value ?? tools.ApprovalMode,
                WorkingDirectory = WorkingDirectory.Length > 0 ? WorkingDirectory : tools.WorkingDirectory,
            }).ConfigureAwait(true);
            Notice = "Saved.";
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    [RelayCommand] private Task SaveWorkingDirectory() => SaveToolsAsync();

    [RelayCommand]
    private void BeginAddKey()
    {
        KeyProvider ??= KeyProviders[0];
        IsAddingKey = true;
    }

    [RelayCommand] private void CancelAddKey() => IsAddingKey = false;

    /// <summary>Adds the key the view passes from its PasswordBox; the key is not stored anywhere in the app.</summary>
    public async Task AddKeyAsync(string key)
    {
        if (KeyProvider is null || string.IsNullOrWhiteSpace(key)) return;
        Error = null;
        try
        {
            Dictionary<string, string>? settingsMap = null;
            if (IsAzureKeyProvider)
            {
                settingsMap = new Dictionary<string, string>(StringComparer.Ordinal);
                if (!string.IsNullOrWhiteSpace(AzureBaseUrl)) settingsMap["AZURE_OPENAI_BASE_URL"] = AzureBaseUrl.Trim();
                if (!string.IsNullOrWhiteSpace(AzureResourceName)) settingsMap["AZURE_OPENAI_RESOURCE_NAME"] = AzureResourceName.Trim();
                if (!string.IsNullOrWhiteSpace(AzureApiVersion)) settingsMap["AZURE_OPENAI_API_VERSION"] = AzureApiVersion.Trim();
                if (!string.IsNullOrWhiteSpace(AzureDeploymentMap)) settingsMap["AZURE_OPENAI_DEPLOYMENT_NAME_MAP"] = AzureDeploymentMap.Trim();
            }
            else if (!string.IsNullOrWhiteSpace(KeyBaseUrl))
            {
                settingsMap = new Dictionary<string, string>(StringComparer.Ordinal) { ["baseUrl"] = KeyBaseUrl.Trim() };
            }
            await services.Host.Desk.AddApiKeyAsync(KeyProvider.Id, key.Trim(), KeyLabel.Trim(), settingsMap).ConfigureAwait(true);
            IsAddingKey = false;
            KeyLabel = "";
            KeyBaseUrl = "";
            AzureBaseUrl = "";
            AzureResourceName = "";
            AzureApiVersion = "";
            AzureDeploymentMap = "";
            Notice = KeyProvider.Name + " key added.";
            await LoadAsync().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    [RelayCommand]
    private async Task Remove(AccountRow row)
    {
        if (!services.Shell.Confirm("Remove account", $"Remove {row.Title}? Threads that use it stop working until you connect it again.")) return;
        try
        {
            await services.Host.Desk.RemoveAccountAsync(row.Account.Id).ConfigureAwait(true);
            Accounts.Remove(row);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    /// <summary><c>openai-codex/browser</c>, <c>github-copilot/deviceCode</c>, …</summary>
    [RelayCommand]
    private async Task SignIn(string providerAndMethod)
    {
        var parts = providerAndMethod.Split('/');
        if (parts.Length != 2) return;
        Error = null;
        SignInCode = null;
        SignInUrl = null;
        try
        {
            var flow = await services.Host.Desk.StartSignInAsync(parts[0], parts[1]).ConfigureAwait(true);
            SignInCode = flow.UserCode;
            SignInUrl = flow.VerificationUrl ?? flow.Url;
            SignInState = "Waiting for you to finish signing in…";
            if (SignInUrl is { } url) services.Shell.Open(url);
            for (var i = 0; i < 300; i++)
            {
                await Task.Delay(2000).ConfigureAwait(true);
                var state = await services.Host.Desk.SignInStateAsync(flow.FlowId).ConfigureAwait(true);
                if (state.State == "pending") continue;
                SignInState = state.State == "done" ? "Signed in." : "Sign-in failed: " + state.Error;
                SignInCode = null;
                await LoadAsync().ConfigureAwait(true);
                return;
            }
            SignInState = "Sign-in timed out.";
        }
        catch (DurableApiException failure)
        {
            Error = failure.Message;
            SignInState = null;
        }
    }

    partial void OnAutostartChanged(bool value)
    {
        if (Status is { } current && current.Autostart != value) _ = SetAutostartAsync(value);
    }

    private async Task SetAutostartAsync(bool value)
    {
        try
        {
            var on = await services.Host.Desk.SetAutostartAsync(value).ConfigureAwait(true);
            Status = Status! with { Autostart = on };
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    /// <summary>Raised to stop or restart the host (the main view model owns the connection).</summary>
    public event Func<bool, Task>? HostAction;

    [RelayCommand] private Task StopHost() => HostAction?.Invoke(false) ?? Task.CompletedTask;
    [RelayCommand] private Task RestartHost() => HostAction?.Invoke(true) ?? Task.CompletedTask;

    [RelayCommand] private void OpenDataFolder() => services.Shell.Open(DataDirectory);
}
