// Import models.json overlay dialog ViewModel (browse file or paste JSON, merge or replace).
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.Providers;

/// <summary>Imports a models.json file or pasted JSON into the host.</summary>
public sealed partial class CustomProviderImportViewModel : OverlayViewModel
{
    private readonly AppServices services;
    private readonly CustomProvidersPageViewModel owner;

    public CustomProviderImportViewModel(AppServices services, CustomProvidersPageViewModel owner)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(owner);
        this.services = services;
        this.owner = owner;
    }

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(ImportCommand))] private string jsonText = "";
    [ObservableProperty] private bool replaceExisting;
    [ObservableProperty] private string? selectedFile;
    [ObservableProperty] private string? error;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(ImportCommand))] private bool busy;

    private bool CanImport() => !Busy && !string.IsNullOrWhiteSpace(JsonText);

    [RelayCommand]
    private async Task BrowseFileAsync()
    {
        Error = null;
        var files = services.Shell.PickFiles();
        if (files.Count == 0) return;
        var path = files[0];
        try
        {
            JsonText = await File.ReadAllTextAsync(path).ConfigureAwait(true);
            SelectedFile = path;
        }
        catch (IOException failure) { Error = "Could not read file: " + failure.Message; }
        catch (UnauthorizedAccessException failure) { Error = "Could not read file: " + failure.Message; }
    }

    [RelayCommand(CanExecute = nameof(CanImport))]
    public async Task ImportAsync()
    {
        if (ReplaceExisting && !services.Shell.Confirm("Replace custom providers",
            "Replace all existing custom providers with the imported file? Stored keys for removed providers will also be deleted."))
            return;
        Busy = true;
        Error = null;
        try
        {
            var result = await services.Host.Desk.ImportCustomProvidersAsync(JsonText, fromCli: false, replace: ReplaceExisting).ConfigureAwait(true);
            owner.Notice = CustomProvidersPageViewModel.FormatImportSummary("Imported", result);
            Close?.Invoke();
            await owner.AfterMutationAsync().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
        finally { Busy = false; }
    }
}
