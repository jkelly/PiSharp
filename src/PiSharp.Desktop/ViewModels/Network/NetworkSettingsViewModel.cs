// Settings › Network: inbound HTTPS listener & firewall helper, 6-digit pairing offer + inbound client revocation,
// auto-discovered LAN peers, and connected remote PiSharp peers (Desktop Hosts + headless pisharp durable serve).
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.Network;

/// <summary>One inbound paired client row.</summary>
public sealed partial class PairedClientRowViewModel(NetworkSettingsViewModel owner, PairedClientDto dto)
{
    public string Id => dto.Id;
    public string Name => dto.Name;
    public string TokenPrefix => dto.TokenPrefix;
    public string ScopesText => string.Join(", ", dto.Scopes);
    public bool Revoked => dto.Revoked;
    public string StatusLabel => Revoked ? "Revoked" : "Active";
    public string StatusTone => Revoked ? "danger" : "ok";
    public bool CanRevoke => !Revoked;

    [RelayCommand] private Task RevokeAsync() => owner.RevokeClientAsync(this);
    [RelayCommand] private Task DeleteAsync() => owner.DeleteClientAsync(this);
}

/// <summary>One auto-discovered LAN peer row.</summary>
public sealed partial class DiscoveredPeerRowViewModel(NetworkSettingsViewModel owner, DiscoveredPeerDto dto)
{
    public DiscoveredPeerDto Dto => dto;
    public string Name => dto.Name;
    public string Address => dto.Addresses.Count > 0 ? $"https://{dto.Addresses[0]}:{dto.HttpsPort}" : $"https://{dto.HostName}:{dto.HttpsPort}";
    public string Version => dto.Version;
    public string FingerprintShort => dto.CertFingerprint.Length > 23 ? dto.CertFingerprint[..23] + "…" : dto.CertFingerprint;
    public string? GpuSummary => dto.GpuSummary;
    public bool HasGpu => !string.IsNullOrWhiteSpace(GpuSummary);
    public bool PairingOpen => dto.PairingOpen;
    public string PairBadge => PairingOpen ? "Pairing open" : "LAN peer";
    public string PairTone => PairingOpen ? "ok" : "";

    [RelayCommand] private void Pair() => owner.OpenPairDiscovered(this);
}

/// <summary>One configured outbound peer row (another Desktop Host or headless pisharp durable serve).</summary>
public sealed partial class PeerCardViewModel(NetworkSettingsViewModel owner, PeerViewDto dto) : ObservableObject
{
    public PeerViewDto Dto => dto;
    public string Id => dto.Id;
    public string Slug => dto.Slug;
    public string Name => dto.Name;
    public string BaseUrl => dto.BaseUrl;
    public string KindLabel => dto.Kind == "durable-device" ? "Durable CLI" : "Desktop Host";
    public bool IsDesktopHost => dto.Kind != "durable-device";
    public bool Online => dto.Status.Online;
    public string StatusLabel => Online ? "Online" : "Offline";
    public string StatusTone => Online ? "ok" : "danger";
    public string? StatusError => !Online ? dto.Status.Error : null;
    public bool HasError => !string.IsNullOrWhiteSpace(StatusError);
    public string? GpuSummary => dto.Status.GpuSummary;
    public bool HasGpu => !string.IsNullOrWhiteSpace(GpuSummary);
    public string RemoteModelsSummary => dto.Status.LocalModels.Count > 0
        ? $"{dto.Status.LocalModels.Count} shared GGUF model{(dto.Status.LocalModels.Count == 1 ? "" : "s")}: {string.Join(", ", dto.Status.LocalModels.Take(3).Select(m => m.Name))}"
        : "";
    public bool HasRemoteModels => RemoteModelsSummary.Length > 0;
    public string TlsBadge => dto.TlsMode switch
    {
        "pinned" => "Pinned TLS",
        "system-ca" => "HTTPS (CA)",
        _ => "HTTP",
    };

    public bool UseRemoteGpuModels => dto.UseRemoteGpuModels;
    public bool AutoAllowDelegation => dto.AutoAllowDelegation;

    [ObservableProperty] private bool busy;

    [RelayCommand] private Task SwitchToHostAsync() => owner.SwitchToPeerAsync(this);
    [RelayCommand] private Task TestAsync() => owner.TestPeerAsync(this);
    [RelayCommand] private Task ToggleRemoteGpuAsync() => owner.TogglePeerGpuAsync(this);
    [RelayCommand] private Task ToggleAutoDelegationAsync() => owner.TogglePeerDelegationAsync(this);
    [RelayCommand] private Task RemoveAsync() => owner.RemovePeerAsync(this);
}

/// <summary>Settings › Network page view model.</summary>
public sealed partial class NetworkSettingsViewModel : ObservableObject
{
    private readonly AppServices services;
    private int refreshQueued;

    public NetworkSettingsViewModel(AppServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        this.services = services;
    }

    public Action<OverlayViewModel>? ShowDialog { get; set; }
    public Func<Task>? RefreshCatalog { get; set; }
    public Func<string?, string?, string?, Task>? SwitchHost { get; set; }
    public Func<Task>? RestartHost { get; set; }

    public ObservableCollection<PairedClientRowViewModel> Clients { get; } = [];
    public ObservableCollection<DiscoveredPeerRowViewModel> Discovered { get; } = [];
    public ObservableCollection<PeerCardViewModel> Peers { get; } = [];

    [ObservableProperty] private bool loaded;
    [ObservableProperty] private bool busy;
    [ObservableProperty] private string? error;
    [ObservableProperty] private string? notice;

    // Inbound listener state
    [ObservableProperty] private bool listening;
    [ObservableProperty] private string listenerBadge = "Local only";
    [ObservableProperty] private string listenerTone = "";
    [ObservableProperty] private string boundHttpsUrl = "";
    [ObservableProperty] private string certFingerprint = "";
    [ObservableProperty] private string localAddressesText = "";
    [ObservableProperty] private string firewallCommand = "";
    [ObservableProperty] private bool restartRequired;
    [ObservableProperty] private bool showFirewallHelp;

    // Editable settings
    [ObservableProperty] private bool enabled;
    [ObservableProperty] private string displayName = Environment.MachineName;
    [ObservableProperty] private string bindAddress = "0.0.0.0";
    [ObservableProperty] private string httpsPortText = "4796";
    [ObservableProperty] private bool lanDiscoveryEnabled = true;
    [ObservableProperty] private string discoveryPortText = "4797";
    [ObservableProperty] private bool shareGpuModels = true;
    [ObservableProperty] private bool allowRemoteDelegation = true;

    public bool HasClients => Clients.Count > 0;
    public bool HasDiscovered => Discovered.Count > 0;
    public bool HasPeers => Peers.Count > 0;

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (!services.Host.IsConnected) return;
        Busy = true;
        Error = null;
        try
        {
            var snap = await services.Host.LocalDesk.NetworkAsync().ConfigureAwait(true);
            Apply(snap);
            Loaded = true;
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
        finally { Busy = false; }
    }

    public async Task OnNetworkChangedAsync()
    {
        if (!Loaded || !services.Host.IsConnected) return;
        if (Interlocked.Exchange(ref refreshQueued, 1) != 0) return;
        try
        {
            await Task.Delay(80).ConfigureAwait(true);
            var snap = await services.Host.LocalDesk.NetworkAsync().ConfigureAwait(true);
            services.Ui.Post(() => Apply(snap));
        }
        catch (DurableApiException) { }
        catch (HttpRequestException) { }
        finally { Interlocked.Exchange(ref refreshQueued, 0); }
    }

    internal void Apply(NetworkSnapshotDto snap)
    {
        Listening = snap.Listening;
        ListenerBadge = snap.Listening ? "Listening (HTTPS)" : "Local only";
        ListenerTone = snap.Listening ? "ok" : "";
        BoundHttpsUrl = snap.BoundHttpsUrl ?? "";
        CertFingerprint = snap.CertFingerprint;
        LocalAddressesText = snap.LocalAddresses.Count > 0 ? string.Join(", ", snap.LocalAddresses) : "127.0.0.1";
        FirewallCommand = snap.FirewallCommand;
        RestartRequired = snap.RestartRequired;

        Enabled = snap.Settings.Enabled;
        DisplayName = snap.Settings.DisplayName;
        BindAddress = snap.Settings.BindAddress;
        HttpsPortText = snap.Settings.HttpsPort.ToString(CultureInfo.InvariantCulture);
        LanDiscoveryEnabled = snap.Settings.LanDiscoveryEnabled;
        DiscoveryPortText = snap.Settings.DiscoveryPort.ToString(CultureInfo.InvariantCulture);
        ShareGpuModels = snap.Settings.ShareGpuModels;
        AllowRemoteDelegation = snap.Settings.AllowRemoteDelegation;

        Clients.Clear();
        foreach (var c in snap.Clients) Clients.Add(new PairedClientRowViewModel(this, c));
        Discovered.Clear();
        foreach (var d in snap.Discovered) Discovered.Add(new DiscoveredPeerRowViewModel(this, d));
        Peers.Clear();
        foreach (var p in snap.Peers) Peers.Add(new PeerCardViewModel(this, p));

        OnPropertyChanged(nameof(HasClients));
        OnPropertyChanged(nameof(HasDiscovered));
        OnPropertyChanged(nameof(HasPeers));
    }

    [RelayCommand] private void DismissError() => Error = null;
    [RelayCommand] private void ToggleFirewallHelp() => ShowFirewallHelp = !ShowFirewallHelp;

    [RelayCommand]
    private void CopyFirewall()
    {
        if (!string.IsNullOrEmpty(FirewallCommand))
        {
            services.Shell.Copy(FirewallCommand);
            Notice = "Copied PowerShell firewall command (run in an elevated PowerShell prompt if peers cannot connect).";
        }
    }

    [RelayCommand]
    private void CopyFingerprint()
    {
        if (!string.IsNullOrEmpty(CertFingerprint))
        {
            services.Shell.Copy(CertFingerprint);
            Notice = "Copied TLS certificate SHA-256 fingerprint.";
        }
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        Error = null;
        Notice = null;
        if (!int.TryParse(HttpsPortText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var httpsPort) || httpsPort is < 0 or > 65535)
        {
            Error = "HTTPS port must be between 0 and 65535.";
            return;
        }
        if (!int.TryParse(DiscoveryPortText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var discPort) || discPort is < 1024 or > 65535)
        {
            Error = "LAN discovery port must be between 1024 and 65535.";
            return;
        }
        try
        {
            var snap = await services.Host.LocalDesk.SaveNetworkSettingsAsync(new NetworkSettingsDto
            {
                Enabled = Enabled,
                DisplayName = DisplayName.Trim(),
                BindAddress = BindAddress.Trim(),
                HttpsPort = httpsPort,
                LanDiscoveryEnabled = LanDiscoveryEnabled,
                DiscoveryPort = discPort,
                ShareGpuModels = ShareGpuModels,
                AllowRemoteDelegation = AllowRemoteDelegation,
            }).ConfigureAwait(true);
            Apply(snap);
            Notice = snap.RestartRequired
                ? "Network settings saved. Restart the host to apply the HTTPS listener change."
                : "Network settings saved.";
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
    }

    [RelayCommand]
    private async Task ApplyAndRestartAsync()
    {
        await SaveSettingsAsync().ConfigureAwait(true);
        if (Error is not null) return;
        if (RestartHost is not null)
        {
            await RestartHost().ConfigureAwait(true);
            await LoadAsync().ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private void OpenPairHost()
    {
        Error = null;
        var dialog = new PairHostDialogViewModel(services, CertFingerprint, () => LoadAsync());
        ShowDialog?.Invoke(dialog);
        _ = dialog.StartAsync();
    }

    [RelayCommand]
    private void OpenAddPeer()
    {
        Error = null;
        var dialog = new AddPeerDialogViewModel(services, null, async () =>
        {
            await LoadAsync().ConfigureAwait(true);
            if (RefreshCatalog is not null) await RefreshCatalog().ConfigureAwait(true);
        });
        ShowDialog?.Invoke(dialog);
    }

    internal void OpenPairDiscovered(DiscoveredPeerRowViewModel discovered)
    {
        Error = null;
        var dialog = new AddPeerDialogViewModel(services, discovered.Dto, async () =>
        {
            await LoadAsync().ConfigureAwait(true);
            if (RefreshCatalog is not null) await RefreshCatalog().ConfigureAwait(true);
        });
        ShowDialog?.Invoke(dialog);
    }

    internal async Task RevokeClientAsync(PairedClientRowViewModel client)
    {
        if (!services.Shell.Confirm("Revoke remote client", $"Revoke access for \"{client.Name}\"? That device will immediately lose access to this PC."))
            return;
        try
        {
            await services.Host.LocalDesk.RevokeClientAsync(client.Id).ConfigureAwait(true);
            Notice = $"Revoked {client.Name}.";
            await LoadAsync().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    internal async Task DeleteClientAsync(PairedClientRowViewModel client)
    {
        try
        {
            await services.Host.LocalDesk.DeleteClientAsync(client.Id).ConfigureAwait(true);
            await LoadAsync().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    internal async Task SwitchToPeerAsync(PeerCardViewModel card)
    {
        if (SwitchHost is not null)
            await SwitchHost(card.Id, card.Name, card.Dto.Kind).ConfigureAwait(true);
    }

    internal async Task TestPeerAsync(PeerCardViewModel card)
    {
        card.Busy = true;
        Error = null;
        try
        {
            var result = await services.Host.LocalDesk.TestPeerAsync(card.Id).ConfigureAwait(true);
            Notice = result.Status.Online
                ? $"{result.Name} is online{(string.IsNullOrWhiteSpace(result.Status.GpuSummary) ? "" : " · " + result.Status.GpuSummary)}."
                : $"{result.Name} is offline: {result.Status.Error}";
            await LoadAsync().ConfigureAwait(true);
            if (RefreshCatalog is not null) await RefreshCatalog().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        finally { card.Busy = false; }
    }

    internal async Task TogglePeerGpuAsync(PeerCardViewModel card)
    {
        try
        {
            await services.Host.LocalDesk.UpdatePeerAsync(card.Id, useRemoteGpuModels: !card.UseRemoteGpuModels).ConfigureAwait(true);
            await LoadAsync().ConfigureAwait(true);
            if (RefreshCatalog is not null) await RefreshCatalog().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    internal async Task TogglePeerDelegationAsync(PeerCardViewModel card)
    {
        try
        {
            await services.Host.LocalDesk.UpdatePeerAsync(card.Id, autoAllowDelegation: !card.AutoAllowDelegation).ConfigureAwait(true);
            await LoadAsync().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    internal async Task RemovePeerAsync(PeerCardViewModel card)
    {
        if (!services.Shell.Confirm("Remove peer", $"Disconnect and remove \"{card.Name}\"?")) return;
        try
        {
            if (services.Host.ActivePeerId == card.Id && SwitchHost is not null)
                await SwitchHost(null, null, null).ConfigureAwait(true);
            await services.Host.LocalDesk.RemovePeerAsync(card.Id).ConfigureAwait(true);
            Notice = $"Removed {card.Name}.";
            await LoadAsync().ConfigureAwait(true);
            if (RefreshCatalog is not null) await RefreshCatalog().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }
}
