// Modal dialog to pair with another PiSharp Desktop Host (6-digit code / pairing URI) or add a headless `pisharp durable serve` URL + token.
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.Network;

public sealed partial class AddPeerDialogViewModel : OverlayViewModel
{
    private readonly AppServices services;
    private readonly Func<Task> onAdded;

    public AddPeerDialogViewModel(AppServices services, DiscoveredPeerDto? discovered, Func<Task> onAdded)
    {
        ArgumentNullException.ThrowIfNull(services);
        this.services = services;
        this.onAdded = onAdded;
        if (discovered is not null)
        {
            Title = $"Pair with {discovered.Name}";
            var addr = discovered.Addresses.Count > 0 ? discovered.Addresses[0] : discovered.HostName;
            urlOrPairString = $"https://{addr}:{discovered.HttpsPort}";
            // Security review 2026-12-17 (M4): the beacon's fingerprint is only a hint. Pairing proves the code over this fingerprint, so a
            // spoofed beacon fails the pairing instead of pinning someone else's certificate.
            certFingerprint = discovered.CertFingerprint;
            displayName = discovered.Name;
        }
        else
        {
            Title = "Connect to a PiSharp instance";
        }
        tlsMode = TlsModes[0];
    }

    public string Title { get; }

    public IReadOnlyList<Choice> TlsModes { get; } =
    [
        new("system-ca", "HTTPS (trusted CA / Tailscale / Caddy)", "Use standard OS certificate validation for https:// endpoints."),
        new("pinned", "HTTPS (pinned self-signed cert)", "Auto-pin or verify the server's SHA-256 certificate fingerprint."),
        new("plain-http", "Plain HTTP (SSH tunnel / loopback / trusted LAN)", "Use http:// without TLS encryption."),
    ];

    [ObservableProperty] private string tab = "pair";

    // Tab 1: Pair with Desktop Host
    [ObservableProperty] private string urlOrPairString = "";
    [ObservableProperty] private string code = "";
    [ObservableProperty] private string certFingerprint = "";
    [ObservableProperty] private string displayName = "";

    // Tab 2: Manual URL + Token (headless pisharp durable serve / reverse proxy)
    [ObservableProperty] private string manualUrl = "";
    [ObservableProperty] private string manualToken = "";
    [ObservableProperty] private Choice tlsMode;
    [ObservableProperty] private string manualFingerprint = "";
    [ObservableProperty] private string manualName = "";

    // Shared peer options
    [ObservableProperty] private bool useRemoteGpuModels = true;
    [ObservableProperty] private bool autoAllowDelegation;

    [ObservableProperty] private bool busy;
    [ObservableProperty] private string? error;

    public bool IsPairTab => Tab == "pair";
    public bool IsManualTab => Tab == "manual";

    partial void OnTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsPairTab));
        OnPropertyChanged(nameof(IsManualTab));
        Error = null;
    }

    [RelayCommand] private void SetTab(string next) => Tab = next;

    [RelayCommand]
    public async Task ConnectAsync()
    {
        Error = null;
        Busy = true;
        try
        {
            if (IsPairTab)
            {
                if (string.IsNullOrWhiteSpace(UrlOrPairString))
                {
                    Error = "Enter the remote host URL or paste a pisharp-pair:// string.";
                    return;
                }
                await services.Host.LocalDesk.PairWithPeerAsync(
                    UrlOrPairString.Trim(),
                    Code.Trim(),
                    string.IsNullOrWhiteSpace(CertFingerprint) ? null : CertFingerprint.Trim(),
                    string.IsNullOrWhiteSpace(DisplayName) ? null : DisplayName.Trim(),
                    UseRemoteGpuModels,
                    AutoAllowDelegation).ConfigureAwait(true);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(ManualUrl))
                {
                    Error = "Enter the remote PiSharp server URL (e.g. https://server.ts.net or http://127.0.0.1:14780).";
                    return;
                }
                if (string.IsNullOrWhiteSpace(ManualToken))
                {
                    Error = "Enter the remote server's bearer token.";
                    return;
                }
                await services.Host.LocalDesk.AddManualPeerAsync(
                    ManualUrl.Trim(),
                    ManualToken.Trim(),
                    string.IsNullOrWhiteSpace(ManualName) ? null : ManualName.Trim(),
                    TlsMode.Value,
                    string.IsNullOrWhiteSpace(ManualFingerprint) ? null : ManualFingerprint.Trim(),
                    UseRemoteGpuModels,
                    AutoAllowDelegation).ConfigureAwait(true);
            }
            await onAdded().ConfigureAwait(true);
            Close?.Invoke();
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
        finally { Busy = false; }
    }
}
