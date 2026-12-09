// Decision 0022 (PiSharp Desktop): Settings › Harnesses view model. Shows locally installed external coding-agent CLIs
// (Antigravity via ACP, Codex via app-server, Claude Code via stream-json), their detected paths, versions, sign-in hints,
// and per-harness overrides persisted to `<data>\harnesses.json`.
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels;

/// <summary>One editable external harness card in Settings › Harnesses.</summary>
public sealed partial class HarnessRowViewModel : ObservableObject
{
    private readonly HarnessesSettingsViewModel owner;

    public HarnessRowViewModel(HarnessesSettingsViewModel owner, DeskHarnessInfo info)
    {
        this.owner = owner;
        Id = info.Id;
        Name = info.Name;
        Protocol = info.Protocol;
        Apply(info);
    }

    public string Id { get; }
    public string Name { get; }
    public string Protocol { get; }

    [ObservableProperty] private bool available;
    [ObservableProperty] private string? binaryPath;
    [ObservableProperty] private string? version;
    [ObservableProperty] private string? statusNote;
    [ObservableProperty] private string signInHint = "";
    [ObservableProperty] private bool enabled = true;
    [ObservableProperty] private string customBinaryPath = "";
    [ObservableProperty] private bool passDeskMcp;
    [ObservableProperty] private bool probing;

    public string StatusLabel => !Enabled ? "Disabled" : Available ? "Ready" : "Not found";
    public string StatusTone => !Enabled ? "" : Available ? "ok" : "warn";
    public string DetailText => string.Join(" · ", new[]
    {
        Protocol,
        Version,
        BinaryPath,
    }.Where(part => !string.IsNullOrWhiteSpace(part)));

    public void Apply(DeskHarnessInfo info)
    {
        Available = info.Available;
        BinaryPath = info.BinaryPath;
        Version = info.Version;
        StatusNote = info.StatusNote;
        SignInHint = info.SignInHint;
        Enabled = info.Settings.Enabled;
        CustomBinaryPath = info.Settings.BinaryPath ?? "";
        PassDeskMcp = info.Settings.PassDeskMcp;
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(StatusTone));
        OnPropertyChanged(nameof(DetailText));
    }

    partial void OnEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(StatusTone));
    }

    public DeskHarnessOverride ToOverride() => new()
    {
        Enabled = Enabled,
        BinaryPath = string.IsNullOrWhiteSpace(CustomBinaryPath) ? null : CustomBinaryPath.Trim(),
        PassDeskMcp = PassDeskMcp,
    };

    [RelayCommand] private Task ProbeAsync() => owner.ProbeOneAsync(this);
    [RelayCommand] private Task SaveAsync() => owner.SaveAsync();
}

/// <summary>Settings › Harnesses page view model.</summary>
public sealed partial class HarnessesSettingsViewModel(AppServices services) : ObservableObject
{
    public ObservableCollection<HarnessRowViewModel> Harnesses { get; } = [];

    [ObservableProperty] private bool loaded;
    [ObservableProperty] private bool busy;
    [ObservableProperty] private string? error;
    [ObservableProperty] private string? notice;

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (!services.Host.IsConnected) return;
        Busy = true;
        Error = null;
        try
        {
            var items = await services.Host.Desk.HarnessesAsync().ConfigureAwait(true);
            Harnesses.Clear();
            foreach (var item in items) Harnesses.Add(new HarnessRowViewModel(this, item));
            Loaded = true;
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        finally { Busy = false; }
    }

    internal async Task ProbeOneAsync(HarnessRowViewModel row)
    {
        if (!services.Host.IsConnected) return;
        row.Probing = true;
        Error = null;
        Notice = null;
        try
        {
            var updated = await services.Host.Desk.ProbeHarnessAsync(row.Id).ConfigureAwait(true);
            row.Apply(updated);
            Notice = $"{row.Name}: {row.StatusLabel}.";
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        finally { row.Probing = false; }
    }

    [RelayCommand]
    public async Task SaveAsync()
    {
        if (!services.Host.IsConnected) return;
        Busy = true;
        Error = null;
        Notice = null;
        try
        {
            var map = new Dictionary<string, DeskHarnessOverride>(StringComparer.Ordinal);
            foreach (var row in Harnesses) map[row.Id] = row.ToOverride();
            await services.Host.Desk.SaveHarnessSettingsAsync(new DeskHarnessesSettings { Harnesses = map }).ConfigureAwait(true);
            await LoadAsync().ConfigureAwait(true);
            Notice = "Harness settings saved.";
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        finally { Busy = false; }
    }
}
