// 4-tab Add/Edit Custom Provider overlay ViewModel (General, Models, Advanced, Preview JSON) supporting OpenAI Chat Completions,
// OpenAI Responses API, Azure OpenAI Responses, Azure Chat Completions / Foundry, llama.cpp (with rich /v1/models discovery),
// Ollama, LM Studio, vLLM, Anthropic, Google, Mistral, and Pi Messages.
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.Providers;

/// <summary>An editable HTTP header row.</summary>
public sealed partial class CustomHeaderRow : ObservableObject
{
    [ObservableProperty] private string name = "";
    [ObservableProperty] private string value = "";
    [ObservableProperty] private bool hidden;

    public bool ShowsHiddenPlaceholder => Hidden && Value.Length == 0;

    partial void OnValueChanged(string value) => OnPropertyChanged(nameof(ShowsHiddenPlaceholder));
    partial void OnHiddenChanged(bool value) => OnPropertyChanged(nameof(ShowsHiddenPlaceholder));
}

/// <summary>One discovered model candidate from GET /models.</summary>
public sealed partial class DiscoveredModelRow : ObservableObject
{
    public DiscoveredModelRow(DiscoveredModelDto info, bool alreadyAdded)
    {
        Info = info;
        AlreadyAdded = alreadyAdded;
        selected = !alreadyAdded && !info.Embedding;
    }

    public DiscoveredModelDto Info { get; }
    public string Id => Info.Id;
    public string? Name => Info.Name;
    public bool Embedding => Info.Embedding;
    public bool AlreadyAdded { get; }

    [ObservableProperty] private bool selected;

    public string Detail
    {
        get
        {
            var parts = new List<string>();
            if (Info.ContextWindow is { } ctx && ctx > 0)
                parts.Add(ctx >= 1000 ? $"{Math.Round(ctx / 1000.0):0}k ctx" : $"{ctx:0} ctx");
            if (Info.Images == true) parts.Add("vision");
            if (Info.Reasoning == true) parts.Add("reasoning");
            if (Info.Status is { Length: > 0 } st) parts.Add(st);
            if (Info.Embedding) parts.Add("embedding");
            if (AlreadyAdded) parts.Add("already added");
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>One editable model row inside the custom provider editor.</summary>
public sealed partial class CustomModelRow : ObservableObject
{
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ScopeLabel))] private string id = "";
    [ObservableProperty] private string name = "";
    [ObservableProperty] private bool reasoning;
    [ObservableProperty] private bool images;
    [ObservableProperty] private string contextWindowText = "128000";
    [ObservableProperty] private string maxTokensText = "16384";
    [ObservableProperty] private bool omitMaxTokens;
    [ObservableProperty] private string costInputText = "0";
    [ObservableProperty] private string costOutputText = "0";
    [ObservableProperty] private string apiOverride = "";
    [ObservableProperty] private string baseUrlOverride = "";
    [ObservableProperty] private bool showOverrides;

    public double? CostCacheRead { get; set; }
    public double? CostCacheWrite { get; set; }
    public Dictionary<string, JsonElement?> Compat { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string?> ThinkingLevelMap { get; } = new(StringComparer.Ordinal);
    public bool HasExplicitThinkingMap { get; set; }

    public string ScopeLabel => string.IsNullOrWhiteSpace(Id) ? "(unnamed model)" : Id.Trim();

    public static CustomModelRow FromDraft(CustomModelDraftDto dto)
    {
        var row = new CustomModelRow
        {
            Id = dto.Id ?? "",
            Name = dto.Name ?? "",
            Reasoning = dto.Reasoning,
            Images = dto.Images,
            ContextWindowText = dto.ContextWindow is { } cw ? cw.ToString("0", CultureInfo.InvariantCulture) : "128000",
            MaxTokensText = dto.MaxTokens is { } mt ? mt.ToString("0", CultureInfo.InvariantCulture) : "16384",
            OmitMaxTokens = dto.OmitMaxTokens,
            CostInputText = (dto.CostInput ?? 0).ToString("0.####", CultureInfo.InvariantCulture),
            CostOutputText = (dto.CostOutput ?? 0).ToString("0.####", CultureInfo.InvariantCulture),
            CostCacheRead = dto.CostCacheRead,
            CostCacheWrite = dto.CostCacheWrite,
            ApiOverride = dto.Api ?? "",
            BaseUrlOverride = dto.BaseUrl ?? "",
            ShowOverrides = !string.IsNullOrWhiteSpace(dto.Api) || !string.IsNullOrWhiteSpace(dto.BaseUrl),
        };
        if (dto.Compat is not null)
            foreach (var (k, v) in dto.Compat) row.Compat[k] = v;
        if (dto.ThinkingLevelMap is { Count: > 0 })
        {
            row.HasExplicitThinkingMap = true;
            foreach (var (k, v) in dto.ThinkingLevelMap) row.ThinkingLevelMap[k] = v;
        }
        return row;
    }

    public CustomModelDraftDto ToDraft() => new()
    {
        Id = Id.Trim(),
        Name = string.IsNullOrWhiteSpace(Name) ? null : Name.Trim(),
        Api = string.IsNullOrWhiteSpace(ApiOverride) ? null : ApiOverride.Trim(),
        BaseUrl = string.IsNullOrWhiteSpace(BaseUrlOverride) ? null : BaseUrlOverride.Trim(),
        Reasoning = Reasoning,
        Images = Images,
        ContextWindow = ParseDouble(ContextWindowText),
        MaxTokens = OmitMaxTokens ? null : ParseDouble(MaxTokensText),
        OmitMaxTokens = OmitMaxTokens,
        CostInput = ParseDouble(CostInputText) ?? 0,
        CostOutput = ParseDouble(CostOutputText) ?? 0,
        CostCacheRead = CostCacheRead,
        CostCacheWrite = CostCacheWrite,
        Compat = Compat.Count > 0 ? new Dictionary<string, JsonElement?>(Compat, StringComparer.Ordinal) : null,
        ThinkingLevelMap = HasExplicitThinkingMap ? new Dictionary<string, string?>(ThinkingLevelMap, StringComparer.Ordinal) : null,
    };

    private static double? ParseDouble(string? text) =>
        double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : null;
}

/// <summary>One row in the per-model thinkingLevelMap editor.</summary>
public sealed partial class ThinkingLevelRow : ObservableObject
{
    public ThinkingLevelRow(string level, Action<string, string, string> onChange)
    {
        Level = level;
        this.onChange = onChange;
    }

    private readonly Action<string, string, string> onChange;
    private bool suppressing;

    public string Level { get; }
    public IReadOnlyList<Choice> Modes { get; } =
    [
        new("default", "Default"),
        new("value", "Custom value"),
        new("null", "Unsupported (hide)"),
    ];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsCustomValue))] private string mode = "default";
    [ObservableProperty] private string value = "";

    public bool IsCustomValue => Mode == "value";

    public void Load(bool hasKey, string? mapped)
    {
        suppressing = true;
        try
        {
            if (!hasKey) { Mode = "default"; Value = ""; }
            else if (mapped is null) { Mode = "null"; Value = ""; }
            else { Mode = "value"; Value = mapped; }
        }
        finally { suppressing = false; }
    }

    partial void OnModeChanged(string value)
    {
        if (suppressing) return;
        if (value == "value" && string.IsNullOrWhiteSpace(Value))
        {
            suppressing = true;
            try { Value = Level == "off" ? "none" : Level; }
            finally { suppressing = false; }
        }
        onChange(Level, value, Value);
    }

    partial void OnValueChanged(string value)
    {
        if (!suppressing && Mode == "value") onChange(Level, Mode, value);
    }
}

/// <summary>Choice representing provider scope or a specific model for the Advanced tab.</summary>
public sealed record CompatScopeChoice(string Label, CustomModelRow? Model);

/// <summary>Add or edit a custom provider.</summary>
public sealed partial class CustomProviderEditorViewModel : OverlayViewModel
{
    public static IReadOnlyList<string> ThinkingLevelNames { get; } = ["off", "minimal", "low", "medium", "high", "xhigh", "max"];
    public static IReadOnlyList<string> BoolChoices { get; } = ["default", "true", "false"];
    public static IReadOnlyList<string> MaxTokensFields { get; } = ["default", "max_completion_tokens", "max_tokens"];
    public static IReadOnlyList<string> ThinkingFormats { get; } =
        ["default", "openai", "openrouter", "together", "baseten", "deepseek", "zai", "qwen", "chat-template", "qwen-chat-template", "string-thinking", "ant-ling"];
    public static IReadOnlyList<string> ThinkingTokenBudgetFields { get; } =
        ["default", "thinking_token_budget", "thinking_budget", "thinking_budget_tokens"];
    public static IReadOnlyList<string> CacheControlFormats { get; } = ["default", "anthropic"];

    private readonly AppServices services;
    private readonly CustomProvidersPageViewModel owner;
    private readonly Dictionary<string, JsonElement?> providerCompat = new(StringComparer.Ordinal);
    private bool syncingCompat;
    private bool omitMaxTokensForNewModels;

    public CustomProviderEditorViewModel(AppServices services, CustomProvidersPageViewModel owner, IReadOnlyList<string> apis, bool offline,
        CustomProviderPreset? preset = null, CustomProviderDraftDto? draft = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(owner);
        this.services = services;
        this.owner = owner;
        Apis = apis.Count > 0 ? apis : ["openai-completions", "openai-responses", "azure-openai-responses", "anthropic-messages", "google-generative-ai", "mistral-conversations", "pi-messages"];
        ModelApiChoices = ["", .. Apis];
        Offline = offline;
        IsEdit = draft is not null;
        OriginalId = draft?.OriginalId;

        foreach (var level in ThinkingLevelNames)
            ThinkingRows.Add(new ThinkingLevelRow(level, OnThinkingRowChanged));

        Models.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ModelCount));
            RebuildCompatScopes();
        };

        if (draft is not null)
        {
            LoadDraft(draft);
        }
        else if (preset is not null)
        {
            ApplyPreset(preset);
        }
        else
        {
            api = Apis[0];
            Models.Add(new CustomModelRow());
        }

        RebuildCompatScopes();
        LoadCompatForTarget();
    }

    public bool IsEdit { get; }
    public string? OriginalId { get; }
    public bool Offline { get; }
    public string Title => IsEdit ? $"Edit {(string.IsNullOrWhiteSpace(DisplayName) ? OriginalId : DisplayName)}" : "Add custom provider";
    public IReadOnlyList<CustomProviderPreset> Presets => CustomProviderPreset.All;
    public IReadOnlyList<string> Apis { get; }
    public IReadOnlyList<string> ModelApiChoices { get; }
    public ObservableCollection<CustomHeaderRow> Headers { get; } = [];
    public ObservableCollection<CustomModelRow> Models { get; } = [];
    public ObservableCollection<DiscoveredModelRow> AllDiscovered { get; } = [];
    public ObservableCollection<DiscoveredModelRow> FilteredDiscovered { get; } = [];
    public ObservableCollection<CompatScopeChoice> CompatScopes { get; } = [];
    public ObservableCollection<ThinkingLevelRow> ThinkingRows { get; } = [];

    public int ModelCount => Models.Count;

    // Navigation & state
    [ObservableProperty] private string tab = "general";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(TestConnectionCommand), nameof(DiscoverModelsCommand))] private bool busy;
    [ObservableProperty] private string? error;

    // General tab
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IdPrefixExample))] private string providerId = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Title))] private string displayName = "";
    [ObservableProperty] private string baseUrl = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsAzureResponses), nameof(SupportsApiKeyHeader), nameof(ApiHint))] private string api = "openai-completions";
    [ObservableProperty] private bool authHeader;
    /// <summary><c>bearer</c>, <c>api-key</c>, or <c>custom</c> (mapped to <c>compat.apiKeyHeader</c>).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsCustomApiKeyHeader))] private string authStyle = "bearer";
    [ObservableProperty] private string customApiKeyHeader = "";
    [ObservableProperty] private string azureApiVersion = "v1";

    /// <summary><c>none</c>, <c>stored</c>, or <c>env</c>.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsKeyNone), nameof(IsKeyStored), nameof(IsKeyEnv))] private string keySource = "none";
    /// <summary>Write-only API key entered via PasswordBox; cleared on close/save.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsStoredKeyHint))] private string typedApiKey = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsStoredKeyHint))] private string? storedKeyHint;
    [ObservableProperty] private string keyVariable = "";
    [ObservableProperty] private string? keyProblem;
    [ObservableProperty] private string variableCheckText = "";
    [ObservableProperty] private string variableCheckTone = "";

    public string IdPrefixExample => $"{(string.IsNullOrWhiteSpace(ProviderId) ? "provider-id" : ProviderId.Trim())}/<model-id>";
    public bool IsAzureResponses => Api == "azure-openai-responses";
    public bool SupportsApiKeyHeader => Api is "openai-completions" or "openai-responses";
    public bool IsCustomApiKeyHeader => AuthStyle == "custom";
    public bool IsKeyNone => KeySource == "none";
    public bool IsKeyStored => KeySource == "stored";
    public bool IsKeyEnv => KeySource == "env";
    public bool ShowsStoredKeyHint => IsKeyStored && !string.IsNullOrEmpty(StoredKeyHint) && TypedApiKey.Length == 0;

    public string ApiHint => Api switch
    {
        "openai-completions" => "POST {baseUrl}/chat/completions · OpenAI, llama.cpp, Ollama, LM Studio, vLLM, Azure Foundry v1 & classic deployment URLs.",
        "openai-responses" => "POST {baseUrl}/responses · OpenAI Responses API & compatible gateways.",
        "azure-openai-responses" => "POST {baseUrl}/responses?api-version=<ver> with api-key header · model IDs map to Azure deployment names.",
        "anthropic-messages" => "POST {baseUrl}/v1/messages with x-api-key · Anthropic-compatible gateways.",
        "google-generative-ai" => "Google Generative AI protocol with x-goog-api-key.",
        "mistral-conversations" => "Mistral Conversations API.",
        "pi-messages" => "Pi Messages protocol.",
        _ => "",
    };

    // Discovery & bulk model add
    [ObservableProperty] private bool showDiscovered;
    [ObservableProperty] private string discoverFilter = "";
    [ObservableProperty] private bool hideEmbeddings = true;
    [ObservableProperty] private string bulkModelIdsText = "";
    [ObservableProperty] private bool showBulkAdd;

    // Advanced tab (compat & thinkingLevelMap)
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasModelCompatScope))] private CompatScopeChoice? selectedCompatScope;
    public bool HasModelCompatScope => SelectedCompatScope?.Model is not null;

    [ObservableProperty] private string compatSupportsMaxOutputTokens = "default";
    [ObservableProperty] private string compatSupportsDeveloperRole = "default";
    [ObservableProperty] private string compatSupportsReasoningEffort = "default";
    [ObservableProperty] private string compatSupportsUsageInStreaming = "default";
    [ObservableProperty] private string compatRequiresToolResultName = "default";
    [ObservableProperty] private string compatSupportsStrictMode = "default";
    [ObservableProperty] private string compatMaxTokensField = "default";
    [ObservableProperty] private string compatThinkingFormat = "default";
    [ObservableProperty] private string compatThinkingTokenBudgetField = "default";
    [ObservableProperty] private string compatCacheControlFormat = "default";

    // Preview tab
    [ObservableProperty] private string previewJson = "";
    [ObservableProperty] private bool previewValid = true;
    [ObservableProperty] private string? previewError;

    // Footer test status
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasTestResult), nameof(TestSummary), nameof(TestTone))] private CustomProviderTestInfo? testResult;
    public bool HasTestResult => TestResult is not null;
    public string TestSummary => TestResult is null ? "" : TestResult.Ok
        ? $"Connected{(TestResult.LatencyMs is { } ms ? $" · {ms} ms" : "")} · {TestResult.Models.Count} model{(TestResult.Models.Count == 1 ? "" : "s")} found"
        : TestResult.Message;
    public string TestTone => TestResult is null ? "" : TestResult.Ok ? "ok" : TestResult.Supported ? "danger" : "warn";

    private void LoadDraft(CustomProviderDraftDto draft)
    {
        ProviderId = draft.Id ?? "";
        DisplayName = draft.Name ?? "";
        BaseUrl = draft.BaseUrl ?? "";
        Api = !string.IsNullOrWhiteSpace(draft.Api) ? draft.Api : Apis[0];
        AuthHeader = draft.AuthHeader;
        KeySource = draft.Key?.Source is "stored" or "env" ? draft.Key.Source : "none";
        StoredKeyHint = draft.Key?.Hint;
        KeyVariable = draft.Key?.Variable ?? "";
        KeyProblem = draft.Key?.Problem;
        if (draft.Key?.Set is { } isSet)
        {
            VariableCheckText = isSet ? "Set on host" : "Not set on host";
            VariableCheckTone = isSet ? "ok" : "warn";
        }
        foreach (var h in draft.Headers ?? [])
            Headers.Add(new CustomHeaderRow { Name = h.Name ?? "", Value = h.Value ?? "", Hidden = h.Hidden });
        if (draft.Compat is not null)
        {
            foreach (var (k, v) in draft.Compat) providerCompat[k] = v;
            if (providerCompat.TryGetValue("apiKeyHeader", out var hdr) && hdr is { ValueKind: JsonValueKind.String } hdrVal)
            {
                var name = hdrVal.GetString()?.Trim() ?? "";
                if (name.Equals("api-key", StringComparison.OrdinalIgnoreCase)) AuthStyle = "api-key";
                else if (name.Length > 0) { AuthStyle = "custom"; CustomApiKeyHeader = name; }
            }
            if (providerCompat.TryGetValue("azureApiVersion", out var ver) && ver is { ValueKind: JsonValueKind.String } verVal &&
                verVal.GetString()?.Trim() is { Length: > 0 } version)
            {
                AzureApiVersion = version;
            }
        }
        foreach (var model in draft.Models ?? []) Models.Add(CustomModelRow.FromDraft(model));
        if (Models.Count == 0) Models.Add(new CustomModelRow());
    }

    [RelayCommand]
    public void ApplyPreset(CustomProviderPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        Error = null;
        ProviderId = preset.DefaultId;
        DisplayName = preset.DisplayName;
        BaseUrl = preset.BaseUrl;
        Api = preset.Api;
        AuthHeader = false;
        KeySource = preset.KeySource;
        omitMaxTokensForNewModels = preset.OmitMaxTokensByDefault;

        providerCompat.Clear();
        if (preset.ApiKeyHeader is { Length: > 0 } keyHeader)
        {
            AuthStyle = keyHeader.Equals("api-key", StringComparison.OrdinalIgnoreCase) ? "api-key" : "custom";
            CustomApiKeyHeader = keyHeader;
            providerCompat["apiKeyHeader"] = JsonSerializer.SerializeToElement(keyHeader);
        }
        else
        {
            AuthStyle = "bearer";
            CustomApiKeyHeader = "";
        }

        if (preset.AzureApiVersion is { Length: > 0 } ver)
        {
            AzureApiVersion = ver;
            providerCompat["azureApiVersion"] = JsonSerializer.SerializeToElement(ver);
        }
        else
        {
            AzureApiVersion = "v1";
        }

        if (preset.SupportsMaxOutputTokens is { } supportsMax)
            providerCompat["supportsMaxOutputTokens"] = JsonSerializer.SerializeToElement(supportsMax);

        if (Models.Count == 0 || (Models.Count == 1 && string.IsNullOrWhiteSpace(Models[0].Id)))
        {
            Models.Clear();
            Models.Add(new CustomModelRow
            {
                Id = preset.DefaultModelId ?? "",
                Name = preset.DefaultModelName ?? "",
                OmitMaxTokens = preset.OmitMaxTokensByDefault,
            });
        }
        LoadCompatForTarget();
    }

    [RelayCommand]
    private void SetTab(string next)
    {
        Tab = next;
        if (next == "preview") _ = RefreshPreviewAsync();
    }

    [RelayCommand] private void SetKeySource(string source) => KeySource = source;
    [RelayCommand] private void SetAuthStyle(string style) => AuthStyle = style;
    [RelayCommand] private void AddHeader() => Headers.Add(new CustomHeaderRow());
    [RelayCommand] private void RemoveHeader(CustomHeaderRow row) => Headers.Remove(row);
    [RelayCommand] private void ToggleBulkAdd() => ShowBulkAdd = !ShowBulkAdd;

    [RelayCommand]
    private void AddModel()
    {
        Models.Add(new CustomModelRow { OmitMaxTokens = omitMaxTokensForNewModels });
    }

    [RelayCommand]
    private void RemoveModel(CustomModelRow row) => Models.Remove(row);

    [RelayCommand]
    private void MoveModelUp(CustomModelRow row)
    {
        var idx = Models.IndexOf(row);
        if (idx > 0) Models.Move(idx, idx - 1);
    }

    [RelayCommand]
    private void MoveModelDown(CustomModelRow row)
    {
        var idx = Models.IndexOf(row);
        if (idx >= 0 && idx < Models.Count - 1) Models.Move(idx, idx + 1);
    }

    [RelayCommand]
    private void AddBulkModels()
    {
        var existing = Models.Select(m => m.Id.Trim()).Where(id => id.Length > 0).ToHashSet(StringComparer.Ordinal);
        var tokens = BulkModelIdsText
            .Replace("\r", "\n", StringComparison.Ordinal)
            .Split(['\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var added = 0;
        // Drop a single blank starter row before adding bulk entries.
        if (Models.Count == 1 && string.IsNullOrWhiteSpace(Models[0].Id) && string.IsNullOrWhiteSpace(Models[0].Name))
            Models.Clear();
        foreach (var token in tokens)
        {
            if (token.Length == 0 || !existing.Add(token)) continue;
            Models.Add(new CustomModelRow { Id = token, OmitMaxTokens = omitMaxTokensForNewModels });
            added++;
        }
        if (added > 0)
        {
            BulkModelIdsText = "";
            ShowBulkAdd = false;
        }
    }

    [RelayCommand]
    private async Task CheckVariableAsync()
    {
        var name = KeyVariable.Trim().TrimStart('$').Trim('{', '}');
        if (name.Length == 0)
        {
            VariableCheckText = "Enter a variable name";
            VariableCheckTone = "warn";
            return;
        }
        try
        {
            var result = await services.Host.Desk.CheckVariableAsync(name).ConfigureAwait(true);
            VariableCheckText = result.Set ? "Set on host" : "Not set on host";
            VariableCheckTone = result.Set ? "ok" : "warn";
        }
        catch (DurableApiException failure)
        {
            VariableCheckText = failure.Message;
            VariableCheckTone = "danger";
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunAction))]
    public async Task TestConnectionAsync() => await RunTestAsync(openDiscovered: false).ConfigureAwait(true);

    [RelayCommand(CanExecute = nameof(CanRunAction))]
    public async Task DiscoverModelsAsync() => await RunTestAsync(openDiscovered: true).ConfigureAwait(true);

    private bool CanRunAction() => !Busy;

    private async Task RunTestAsync(bool openDiscovered)
    {
        Busy = true;
        Error = null;
        try
        {
            var result = await services.Host.Desk.TestCustomProviderAsync(BuildDraft()).ConfigureAwait(true);
            TestResult = result;
            PopulateDiscovered(result);
            if (openDiscovered && result.Ok) ShowDiscovered = true;
        }
        catch (DurableApiException failure)
        {
            Error = failure.Message;
        }
        catch (HttpRequestException failure)
        {
            Error = failure.Message;
        }
        finally { Busy = false; }
    }

    internal void PopulateDiscovered(CustomProviderTestInfo result)
    {
        AllDiscovered.Clear();
        var existing = Models.Select(m => m.Id.Trim()).Where(id => id.Length > 0).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<DiscoveredModelDto> list = result.DiscoveredModels.Count > 0
            ? result.DiscoveredModels
            : [.. result.Models.Select(id => new DiscoveredModelDto { Id = id, Embedding = result.Embeddings.Contains(id, StringComparer.Ordinal) })];
        foreach (var item in list)
            AllDiscovered.Add(new DiscoveredModelRow(item, existing.Contains(item.Id)));
        ApplyDiscoveryFilter();
    }

    partial void OnDiscoverFilterChanged(string value) => ApplyDiscoveryFilter();
    partial void OnHideEmbeddingsChanged(bool value) => ApplyDiscoveryFilter();

    private void ApplyDiscoveryFilter()
    {
        FilteredDiscovered.Clear();
        var query = DiscoverFilter.Trim();
        foreach (var item in AllDiscovered)
        {
            if (HideEmbeddings && item.Embedding) continue;
            if (query.Length > 0 && !item.Id.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                (item.Name is null || !item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)))
                continue;
            FilteredDiscovered.Add(item);
        }
    }

    [RelayCommand]
    private void SelectAllDiscovered()
    {
        foreach (var item in FilteredDiscovered)
            if (!item.AlreadyAdded) item.Selected = true;
    }

    [RelayCommand]
    private void SelectNoneDiscovered()
    {
        foreach (var item in FilteredDiscovered) item.Selected = false;
    }

    [RelayCommand]
    public void AddSelectedDiscovered()
    {
        var chosen = AllDiscovered.Where(item => item.Selected && !item.AlreadyAdded).ToList();
        if (chosen.Count == 0) return;
        var existing = Models.Select(m => m.Id.Trim()).Where(id => id.Length > 0).ToHashSet(StringComparer.Ordinal);
        if (Models.Count == 1 && string.IsNullOrWhiteSpace(Models[0].Id) && string.IsNullOrWhiteSpace(Models[0].Name))
            Models.Clear();
        foreach (var item in chosen)
        {
            if (!existing.Add(item.Id)) continue;
            Models.Add(new CustomModelRow
            {
                Id = item.Id,
                Name = item.Name ?? "",
                ContextWindowText = item.Info.ContextWindow is { } cw and > 0 ? cw.ToString("0", CultureInfo.InvariantCulture) : "128000",
                Images = item.Info.Images == true,
                Reasoning = item.Info.Reasoning == true,
                OmitMaxTokens = omitMaxTokensForNewModels,
            });
        }
        ShowDiscovered = false;
        if (TestResult is not null) PopulateDiscovered(TestResult);
    }

    [RelayCommand]
    public async Task RefreshPreviewAsync()
    {
        try
        {
            var result = await services.Host.Desk.PreviewCustomProviderAsync(BuildDraft()).ConfigureAwait(true);
            PreviewJson = result.Json ?? "";
            PreviewValid = result.Valid;
            PreviewError = result.Error;
        }
        catch (DurableApiException failure)
        {
            PreviewValid = false;
            PreviewError = failure.Message;
        }
    }

    [RelayCommand]
    private void CopyPreview()
    {
        if (!string.IsNullOrWhiteSpace(PreviewJson)) services.Shell.Copy(PreviewJson);
    }

    [RelayCommand(CanExecute = nameof(CanRunAction))]
    public async Task SaveAsync()
    {
        Busy = true;
        Error = null;
        try
        {
            var draft = BuildDraft();
            var saved = await services.Host.Desk.SaveCustomProviderAsync(draft).ConfigureAwait(true);
            TypedApiKey = "";
            owner.Notice = $"Saved {saved.Provider.Name}.";
            Close?.Invoke();
            await owner.AfterMutationAsync().ConfigureAwait(true);
        }
        catch (DurableApiException failure)
        {
            Error = failure.Message;
        }
        catch (HttpRequestException failure)
        {
            Error = failure.Message;
        }
        finally { Busy = false; }
    }

    /// <summary>Builds the wire draft from the current form state.</summary>
    public CustomProviderDraftDto BuildDraft()
    {
        var compat = new Dictionary<string, JsonElement?>(providerCompat, StringComparer.Ordinal);
        if (SupportsApiKeyHeader)
        {
            var keyHeader = AuthStyle switch
            {
                "api-key" => "api-key",
                "custom" => CustomApiKeyHeader.Trim(),
                _ => "",
            };
            if (keyHeader.Length > 0) compat["apiKeyHeader"] = JsonSerializer.SerializeToElement(keyHeader);
            else compat["apiKeyHeader"] = null;
        }
        else
        {
            compat["apiKeyHeader"] = null;
        }

        if (IsAzureResponses)
        {
            var ver = AzureApiVersion.Trim();
            compat["azureApiVersion"] = ver.Length > 0 ? JsonSerializer.SerializeToElement(ver) : null;
        }
        else
        {
            compat["azureApiVersion"] = null;
        }

        return new CustomProviderDraftDto
        {
            OriginalId = OriginalId,
            Id = ProviderId.Trim(),
            Name = DisplayName.Trim(),
            BaseUrl = BaseUrl.Trim(),
            Api = Api.Trim(),
            AuthHeader = AuthHeader,
            Key = new CustomProviderKeyDraftDto
            {
                Source = KeySource,
                Variable = KeySource == "env" ? KeyVariable.Trim().TrimStart('$').Trim('{', '}') : null,
                ApiKey = KeySource == "stored" && TypedApiKey.Trim().Length > 0 ? TypedApiKey.Trim() : null,
            },
            Headers = [.. Headers
                .Where(h => !string.IsNullOrWhiteSpace(h.Name) || !string.IsNullOrWhiteSpace(h.Value))
                .Select(h => new CustomHeaderDraftDto(h.Name.Trim(), h.Hidden && h.Value.Length == 0 ? null : h.Value, h.Hidden))],
            Compat = compat.Count > 0 ? compat : null,
            Models = [.. Models
                .Where(m => !string.IsNullOrWhiteSpace(m.Id) || !string.IsNullOrWhiteSpace(m.Name))
                .Select(m => m.ToDraft())],
        };
    }

    // ---- Advanced compat scope synchronization ----

    private void RebuildCompatScopes()
    {
        var previousModel = SelectedCompatScope?.Model;
        CompatScopes.Clear();
        CompatScopes.Add(new CompatScopeChoice("Provider (all models)", null));
        foreach (var model in Models)
            CompatScopes.Add(new CompatScopeChoice($"Model: {model.ScopeLabel}", model));
        SelectedCompatScope = previousModel is not null
            ? CompatScopes.FirstOrDefault(s => ReferenceEquals(s.Model, previousModel)) ?? CompatScopes[0]
            : CompatScopes[0];
    }

    partial void OnSelectedCompatScopeChanged(CompatScopeChoice? value) => LoadCompatForTarget();

    private Dictionary<string, JsonElement?> ActiveCompat => SelectedCompatScope?.Model?.Compat ?? providerCompat;

    private void LoadCompatForTarget()
    {
        syncingCompat = true;
        try
        {
            var map = ActiveCompat;
            CompatSupportsMaxOutputTokens = ReadBoolCompat(map, "supportsMaxOutputTokens");
            CompatSupportsDeveloperRole = ReadBoolCompat(map, "supportsDeveloperRole");
            CompatSupportsReasoningEffort = ReadBoolCompat(map, "supportsReasoningEffort");
            CompatSupportsUsageInStreaming = ReadBoolCompat(map, "supportsUsageInStreaming");
            CompatRequiresToolResultName = ReadBoolCompat(map, "requiresToolResultName");
            CompatSupportsStrictMode = ReadBoolCompat(map, "supportsStrictMode");
            CompatMaxTokensField = ReadStringCompat(map, "maxTokensField");
            CompatThinkingFormat = ReadStringCompat(map, "thinkingFormat");
            CompatThinkingTokenBudgetField = ReadStringCompat(map, "thinkingTokenBudgetField");
            CompatCacheControlFormat = ReadStringCompat(map, "cacheControlFormat");

            var model = SelectedCompatScope?.Model;
            foreach (var row in ThinkingRows)
            {
                if (model is null) row.Load(false, null);
                else row.Load(model.ThinkingLevelMap.TryGetValue(row.Level, out var mapped), mapped);
            }
        }
        finally { syncingCompat = false; }
    }

    private void SetBoolCompat(string key, string choice)
    {
        if (syncingCompat) return;
        ActiveCompat[key] = choice switch
        {
            "true" => JsonSerializer.SerializeToElement(true),
            "false" => JsonSerializer.SerializeToElement(false),
            _ => null,
        };
    }

    private void SetStringCompat(string key, string choice)
    {
        if (syncingCompat) return;
        ActiveCompat[key] = choice == "default" || string.IsNullOrWhiteSpace(choice) ? null : JsonSerializer.SerializeToElement(choice);
    }

    partial void OnCompatSupportsMaxOutputTokensChanged(string value) => SetBoolCompat("supportsMaxOutputTokens", value);
    partial void OnCompatSupportsDeveloperRoleChanged(string value) => SetBoolCompat("supportsDeveloperRole", value);
    partial void OnCompatSupportsReasoningEffortChanged(string value) => SetBoolCompat("supportsReasoningEffort", value);
    partial void OnCompatSupportsUsageInStreamingChanged(string value) => SetBoolCompat("supportsUsageInStreaming", value);
    partial void OnCompatRequiresToolResultNameChanged(string value) => SetBoolCompat("requiresToolResultName", value);
    partial void OnCompatSupportsStrictModeChanged(string value) => SetBoolCompat("supportsStrictMode", value);
    partial void OnCompatMaxTokensFieldChanged(string value) => SetStringCompat("maxTokensField", value);
    partial void OnCompatThinkingFormatChanged(string value) => SetStringCompat("thinkingFormat", value);
    partial void OnCompatThinkingTokenBudgetFieldChanged(string value) => SetStringCompat("thinkingTokenBudgetField", value);
    partial void OnCompatCacheControlFormatChanged(string value) => SetStringCompat("cacheControlFormat", value);

    private void OnThinkingRowChanged(string level, string mode, string value)
    {
        if (syncingCompat || SelectedCompatScope?.Model is not { } model) return;
        model.HasExplicitThinkingMap = true;
        if (mode == "default") model.ThinkingLevelMap.Remove(level);
        else if (mode == "null") model.ThinkingLevelMap[level] = null;
        else model.ThinkingLevelMap[level] = value;
    }

    private static string ReadBoolCompat(Dictionary<string, JsonElement?> map, string key) =>
        map.TryGetValue(key, out var val) && val is { ValueKind: JsonValueKind.True or JsonValueKind.False }
            ? (val.Value.GetBoolean() ? "true" : "false")
            : "default";

    private static string ReadStringCompat(Dictionary<string, JsonElement?> map, string key) =>
        map.TryGetValue(key, out var val) && val is { ValueKind: JsonValueKind.String } && val.Value.GetString() is { Length: > 0 } text
            ? text
            : "default";
}
