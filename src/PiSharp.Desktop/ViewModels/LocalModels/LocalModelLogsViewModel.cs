// llama-server recent stdout/stderr log viewer overlay dialog.
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.LocalModels;

/// <summary>Shows recent llama-server logs for one local GGUF model, with Refresh and Copy.</summary>
public sealed partial class LocalModelLogsViewModel(AppServices services, string modelId, string modelName) : OverlayViewModel
{
    public string Title => $"llama-server logs · {modelName}";

    [ObservableProperty] private string text = "";
    [ObservableProperty] private string? error;

    [RelayCommand]
    public async Task LoadAsync()
    {
        Error = null;
        if (!services.Host.IsConnected) return;
        try
        {
            var lines = await services.Host.Desk.LocalModelLogsAsync(modelId).ConfigureAwait(true);
            Text = string.Join(Environment.NewLine, lines);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
    }

    [RelayCommand]
    private void Copy()
    {
        if (!string.IsNullOrEmpty(Text)) services.Shell.Copy(Text);
    }
}
