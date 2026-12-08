// Settings › Custom providers page ViewModel: lists configured custom providers from <data>\models.json, offers quick-start presets
// (llama.cpp, OpenAI Chat Completions, OpenAI Responses, Azure OpenAI Responses, Azure Foundry Chat, Ollama, LM Studio, vLLM, Anthropic),
// inline connection tests, duplicate/remove, import/export, one-click Pi CLI import, and collapsible built-in model overrides.
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.Providers;

/// <summary>One configured custom provider card on Settings › Custom providers.</summary>
public sealed partial class CustomProviderCardViewModel : ObservableObject
{
    private readonly CustomProvidersPageViewModel owner;

    public CustomProviderCardViewModel(CustomProvidersPageViewModel owner, CustomProviderRowData data)
    {
        this.owner = owner;
        Data = data;
        lastTest = data.LastTest;
    }

    public CustomProviderRowData Data { get; private set; }
    public CustomProviderMeta Provider => Data.Provider;
    public string Id => Provider.Id;
    public string Name => Provider.Name.Length > 0 ? Provider.Name : Provider.Id;
    public string BaseUrl => Provider.BaseUrl;
    public string Api => Provider.Api;
    public string? Problem => Provider.Problem;
    public bool HasProblem => !string.IsNullOrEmpty(Problem);
    public bool Loopback => Provider.Loopback;

    public string KeySummary => Data.KeySource switch
    {
        "stored" => "Encrypted key" + (Data.KeyHint is { Length: > 0 } hint ? $" ({hint})" : ""),
        "env" => "$" + (Provider.KeyVariable ?? "ENV") + (Data.VariableSet == true ? " · set" : Data.VariableSet == false ? " · not set" : ""),
        "unsupported" => "Unsupported key in models.json",
        _ => Loopback ? "No key (local)" : "No key",
    };

    public string KeyTone => Data.KeySource switch
    {
        "stored" => "ok",
        "env" => Data.VariableSet == false ? "warn" : "ok",
        "unsupported" => "danger",
        _ => "",
    };

    public string ModelCountText => Provider.Models.Count == 1
        ? "1 model"
        : $"{Provider.Models.Count.ToString(CultureInfo.InvariantCulture)} models";

    public string ModelsPreview
    {
        get
        {
            if (Provider.Models.Count == 0) return "No models configured";
            var shown = Provider.Models.Take(4).Select(m => m.Id).ToList();
            var text = string.Join(", ", shown);
            if (Provider.Models.Count > 4) text += $" +{Provider.Models.Count - 4} more";
            return text;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTest), nameof(TestText), nameof(TestTone))]
    private CustomProviderTestInfo? lastTest;

    [ObservableProperty] private bool testing;

    public bool HasTest => LastTest is not null;

    public string TestText => LastTest is null ? "" : LastTest.Ok
        ? $"Connected{(LastTest.LatencyMs is { } ms ? $" · {ms} ms" : "")} · {LastTest.Models.Count} listed"
        : LastTest.Message;

    public string TestTone => LastTest is null ? "" : LastTest.Ok ? "ok" : LastTest.Supported ? "danger" : "warn";

    public void Update(CustomProviderRowData next)
    {
        Data = next;
        LastTest = next.LastTest ?? LastTest;
        OnPropertyChanged(nameof(Provider));
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(BaseUrl));
        OnPropertyChanged(nameof(Api));
        OnPropertyChanged(nameof(Problem));
        OnPropertyChanged(nameof(HasProblem));
        OnPropertyChanged(nameof(Loopback));
        OnPropertyChanged(nameof(KeySummary));
        OnPropertyChanged(nameof(KeyTone));
        OnPropertyChanged(nameof(ModelCountText));
        OnPropertyChanged(nameof(ModelsPreview));
    }

    [RelayCommand] private Task EditAsync() => owner.EditProviderAsync(this);
    [RelayCommand] private Task TestAsync() => owner.TestProviderAsync(this);
    [RelayCommand] private Task DuplicateAsync() => owner.DuplicateProviderAsync(this);
    [RelayCommand] private Task RemoveAsync() => owner.RemoveProviderAsync(this);
}

/// <summary>Settings › Custom providers.</summary>
public sealed partial class CustomProvidersPageViewModel : ObservableObject
{
    private readonly AppServices services;

    public CustomProvidersPageViewModel(AppServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        this.services = services;
    }

    /// <summary>Opens an overlay dialog in the main window (wired by MainViewModel).</summary>
    public Action<OverlayViewModel>? ShowDialog { get; set; }

    /// <summary>Notifies MainViewModel to refresh the model catalog immediately after local changes.</summary>
    public Func<Task>? RefreshCatalog { get; set; }

    public ObservableCollection<CustomProviderCardViewModel> Providers { get; } = [];
    public ObservableCollection<CustomModelOverrideInfo> Overrides { get; } = [];
    public IReadOnlyList<CustomProviderPreset> Presets => CustomProviderPreset.All;
    public IReadOnlyList<string> Apis { get; private set; } =
        ["openai-completions", "openai-responses", "azure-openai-responses", "anthropic-messages", "google-generative-ai", "mistral-conversations", "pi-messages"];

    [ObservableProperty] private bool loaded;
    [ObservableProperty] private bool busy;
    [ObservableProperty] private bool offline;
    [ObservableProperty] private string filePath = "";
    [ObservableProperty] private bool fileExists;
    [ObservableProperty] private string? fileError;
    [ObservableProperty] private bool hasCliModels;
    [ObservableProperty] private string? cliModelsPath;
    [ObservableProperty] private string? error;
    [ObservableProperty] private string? notice;
    [ObservableProperty] private bool showOverrides;

    public bool HasProviders => Providers.Count > 0;
    public bool HasOverrides => Overrides.Count > 0;
    public string OverridesHeader => $"Built-in model overrides ({Overrides.Count.ToString(CultureInfo.InvariantCulture)})";

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (!services.Host.IsConnected) return;
        Busy = true;
        Error = null;
        try
        {
            var list = await services.Host.Desk.CustomProvidersAsync().ConfigureAwait(true);
            Apply(list);
            Loaded = true;
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
        finally { Busy = false; }
    }

    internal void Apply(CustomProviderListInfo list)
    {
        FilePath = list.Path;
        FileExists = list.Exists;
        FileError = list.Error;
        Offline = list.Offline;
        HasCliModels = list.HasCliModels;
        CliModelsPath = list.CliModelsPath;
        if (list.Apis.Count > 0) Apis = list.Apis;

        Providers.Clear();
        foreach (var row in list.Providers) Providers.Add(new CustomProviderCardViewModel(this, row));
        Overrides.Clear();
        foreach (var item in list.Overrides) Overrides.Add(item);

        OnPropertyChanged(nameof(HasProviders));
        OnPropertyChanged(nameof(HasOverrides));
        OnPropertyChanged(nameof(OverridesHeader));
    }

    [RelayCommand]
    private void AddProvider() => OpenEditor(preset: CustomProviderPreset.All[0], draft: null);

    [RelayCommand]
    private void AddPreset(CustomProviderPreset preset) => OpenEditor(preset: preset, draft: null);

    public async Task EditProviderAsync(CustomProviderCardViewModel row)
    {
        Error = null;
        try
        {
            var draft = await services.Host.Desk.CustomProviderDraftAsync(row.Id).ConfigureAwait(true);
            OpenEditor(preset: null, draft: draft);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
    }

    private void OpenEditor(CustomProviderPreset? preset, CustomProviderDraftDto? draft)
    {
        var editor = new CustomProviderEditorViewModel(services, this, Apis, Offline, preset, draft);
        ShowDialog?.Invoke(editor);
    }

    public async Task TestProviderAsync(CustomProviderCardViewModel row)
    {
        if (row.Testing) return;
        row.Testing = true;
        Error = null;
        try
        {
            row.LastTest = await services.Host.Desk.TestSavedCustomProviderAsync(row.Id).ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
        finally { row.Testing = false; }
    }

    public async Task DuplicateProviderAsync(CustomProviderCardViewModel row)
    {
        Error = null;
        try
        {
            var copy = await services.Host.Desk.DuplicateCustomProviderAsync(row.Id).ConfigureAwait(true);
            Notice = $"Duplicated {row.Name} as {copy.Provider.Id}.";
            await AfterMutationAsync().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
    }

    public async Task RemoveProviderAsync(CustomProviderCardViewModel row)
    {
        if (!services.Shell.Confirm("Remove custom provider",
            $"Remove {row.Name} ({row.Id}) and its stored API key? Threads using its models will stop working until you add it again."))
            return;
        Error = null;
        try
        {
            await services.Host.Desk.RemoveCustomProviderAsync(row.Id).ConfigureAwait(true);
            Notice = $"Removed {row.Name}.";
            await AfterMutationAsync().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
    }

    [RelayCommand]
    private void OpenImport()
    {
        var dialog = new CustomProviderImportViewModel(services, this);
        ShowDialog?.Invoke(dialog);
    }

    [RelayCommand]
    private async Task ImportFromCliAsync()
    {
        if (!HasCliModels) return;
        if (!services.Shell.Confirm("Import from Pi CLI",
            $"Merge providers from {CliModelsPath} into PiSharp Desktop? Any literal API keys will be moved into Desktop's encrypted DPAPI vault."))
            return;
        Error = null;
        Notice = null;
        try
        {
            var result = await services.Host.Desk.ImportCustomProvidersAsync(null, fromCli: true, replace: false).ConfigureAwait(true);
            Notice = FormatImportSummary("Imported from Pi CLI", result);
            await AfterMutationAsync().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        Error = null;
        try
        {
            var export = await services.Host.Desk.ExportCustomProvidersAsync().ConfigureAwait(true);
            var target = services.Shell.SaveFile(export.FileName, "JSON files (*.json)|*.json|All files (*.*)|*.*");
            if (string.IsNullOrWhiteSpace(target)) return;
            await File.WriteAllTextAsync(target, export.Json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)).ConfigureAwait(true);
            Notice = $"Exported redacted models.json to {target}.";
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
        catch (IOException failure) { Error = "Could not write file: " + failure.Message; }
        catch (UnauthorizedAccessException failure) { Error = "Could not write file: " + failure.Message; }
    }

    [RelayCommand]
    private async Task RemoveOverrideAsync(CustomModelOverrideInfo item)
    {
        if (!services.Shell.Confirm("Remove model override", $"Remove override for {item.Provider}/{item.Model}?")) return;
        Error = null;
        try
        {
            await services.Host.Desk.RemoveModelOverrideAsync(item.Provider, item.Model).ConfigureAwait(true);
            Notice = $"Removed override for {item.Provider}/{item.Model}.";
            await AfterMutationAsync().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
    }

    [RelayCommand]
    private void OpenModelsFile()
    {
        if (!string.IsNullOrWhiteSpace(FilePath)) services.Shell.Open(FilePath);
    }

    [RelayCommand] private void ToggleOverrides() => ShowOverrides = !ShowOverrides;
    [RelayCommand] private void DismissError() => Error = null;

    internal async Task AfterMutationAsync()
    {
        await LoadAsync().ConfigureAwait(true);
        if (RefreshCatalog is not null) await RefreshCatalog().ConfigureAwait(true);
    }

    internal static string FormatImportSummary(string prefix, CustomProviderImportInfo result)
    {
        var parts = new List<string>();
        if (result.Providers > 0) parts.Add($"{result.Providers} provider{(result.Providers == 1 ? "" : "s")}");
        if (result.Overrides > 0) parts.Add($"{result.Overrides} override{(result.Overrides == 1 ? "" : "s")}");
        if (result.Keys > 0) parts.Add($"{result.Keys} key{(result.Keys == 1 ? "" : "s")} vaulted");
        var summary = parts.Count == 0 ? $"{prefix}." : $"{prefix}: {string.Join(", ", parts)}.";
        if (result.Warnings.Count > 0) summary += " " + string.Join(" ", result.Warnings);
        return summary;
    }
}
