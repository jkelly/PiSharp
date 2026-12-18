// Modal dialog on the host PC showing a 5-minute single-use 6-digit pairing code and copyable pairing URI.
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.Network;

public sealed partial class PairHostDialogViewModel(AppServices services, string certFingerprint, Func<Task> onChanged) : OverlayViewModel
{
    public string CertFingerprint { get; } = certFingerprint;

    // Security review 2026-12-17 (M3): a new pairing may only look until the person ticks more.
    [ObservableProperty] private bool scopeObserve = true;
    [ObservableProperty] private bool scopeControl;
    [ObservableProperty] private bool scopeDelegate;
    [ObservableProperty] private bool scopeGpu;

    [ObservableProperty] private string codeDisplay = "—";
    [ObservableProperty] private string rawCode = "";
    [ObservableProperty] private string pairString = "";
    [ObservableProperty] private string expiresText = "";
    [ObservableProperty] private bool hasOffer;
    [ObservableProperty] private string? error;
    [ObservableProperty] private string? notice;

    [RelayCommand]
    public async Task StartAsync()
    {
        Error = null;
        Notice = null;
        var scopes = new List<string>();
        if (ScopeObserve) scopes.Add("observe");
        if (ScopeControl) scopes.Add("control");
        if (ScopeDelegate) scopes.Add("delegate");
        if (ScopeGpu) scopes.Add("gpu");
        if (scopes.Count == 0) scopes.Add("observe");

        try
        {
            var offer = await services.Host.LocalDesk.StartPairingAsync(scopes).ConfigureAwait(true);
            RawCode = offer.Code;
            CodeDisplay = offer.Code.Length == 6 ? $"{offer.Code[..3]} {offer.Code[3..]}" : offer.Code;
            PairString = offer.PairString;
            var exp = DateTimeOffset.FromUnixTimeMilliseconds(offer.ExpiresAt).ToLocalTime();
            ExpiresText = $"Valid until {exp:HH:mm:ss} (single-use, max {offer.AttemptsRemaining} attempts)";
            HasOffer = true;
            await onChanged().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
    }

    [RelayCommand]
    private void CopyCode()
    {
        if (string.IsNullOrEmpty(RawCode)) return;
        services.Shell.Copy(RawCode);
        Notice = "Copied 6-digit pairing code.";
    }

    [RelayCommand]
    private void CopyPairString()
    {
        if (string.IsNullOrEmpty(PairString)) return;
        services.Shell.Copy(PairString);
        Notice = "Copied pairing string (paste into Add peer on the other PC).";
    }

    [RelayCommand]
    private async Task CancelPairingAsync()
    {
        try { await services.Host.LocalDesk.CancelPairingAsync().ConfigureAwait(true); }
        catch { }
        await onChanged().ConfigureAwait(true);
        Close?.Invoke();
    }
}
