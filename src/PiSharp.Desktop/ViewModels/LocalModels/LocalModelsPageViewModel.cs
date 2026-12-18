// Settings › Local models: live GPU VRAM gauges, llama-server binary status & path picker, global eviction policy / reserve settings,
// and configured local GGUF model cards with Load / Unload / Pin / Edit / Logs / Remove actions.
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.LocalModels;

/// <summary>Live VRAM gauge model for one physical GPU.</summary>
public sealed class GpuCardViewModel
{
    public GpuCardViewModel(GpuDeviceDto device, long piSharpMiB, long reserveMiB)
    {
        Index = device.Index;
        Name = device.Name;
        Vendor = device.Vendor;
        TotalMiB = device.TotalMiB;
        UsedMiB = device.UsedMiB;
        FreeMiB = device.FreeMiB;
        PiSharpMiB = Math.Clamp(piSharpMiB, 0, device.UsedMiB);
        OtherMiB = Math.Max(0, device.UsedMiB - PiSharpMiB);
        ReserveMiB = reserveMiB;

        var headerParts = new List<string> { $"GPU {device.Index}" };
        if (device.UtilizationPct is { } util) headerParts.Add($"{util}% util");
        if (device.TemperatureC is { } temp) headerParts.Add($"{temp}°C");
        Subtitle = string.Join(" · ", headerParts);

        UsageSummary = $"{FormatGiB(UsedMiB)} / {FormatGiB(TotalMiB)} used · {FormatGiB(FreeMiB)} free";
        BreakdownSummary = PiSharpMiB > 0
            ? $"PiSharp models: {FormatGiB(PiSharpMiB)} · Other apps: {FormatGiB(OtherMiB)} · Reserve: {FormatGiB(ReserveMiB)}"
            : $"Other apps: {FormatGiB(OtherMiB)} · Reserve: {FormatGiB(ReserveMiB)}";

        var total = Math.Max(1.0, TotalMiB);
        var piPct = Math.Clamp(PiSharpMiB / total, 0, 1);
        var otherPct = Math.Clamp(OtherMiB / total, 0, Math.Max(0, 1 - piPct));
        var freePct = Math.Max(0, 1 - piPct - otherPct);
        if (piPct + otherPct + freePct <= 0) freePct = 1;
        PiSharpStar = new GridLength(piPct, GridUnitType.Star);
        OtherStar = new GridLength(otherPct, GridUnitType.Star);
        FreeStar = new GridLength(freePct, GridUnitType.Star);
    }

    public int Index { get; }
    public string Name { get; }
    public string Vendor { get; }
    public long TotalMiB { get; }
    public long UsedMiB { get; }
    public long FreeMiB { get; }
    public long PiSharpMiB { get; }
    public long OtherMiB { get; }
    public long ReserveMiB { get; }
    public string Subtitle { get; }
    public string UsageSummary { get; }
    public string BreakdownSummary { get; }
    public GridLength PiSharpStar { get; }
    public GridLength OtherStar { get; }
    public GridLength FreeStar { get; }

    public static string FormatGiB(long mib) =>
        mib >= 1024
            ? string.Format(CultureInfo.InvariantCulture, "{0:0.0} GB", mib / 1024.0)
            : string.Format(CultureInfo.InvariantCulture, "{0} MiB", mib);
}

/// <summary>One configured local GGUF model row in Settings › Local models.</summary>
public sealed partial class LocalModelCardViewModel : ObservableObject
{
    private readonly LocalModelsPageViewModel owner;

    public LocalModelCardViewModel(LocalModelsPageViewModel owner, LocalLlamaModelStatusDto status)
    {
        this.owner = owner;
        Status = status;
    }

    public LocalLlamaModelStatusDto Status { get; }
    public LocalLlamaModelConfigDto Config => Status.Config;
    public LocalLlamaRuntimeDto Runtime => Status.Runtime;
    public VramEstimateDto Estimate => Status.Estimate;
    public VramFitDto Fit => Status.Fit;

    public string Id => Config.Id;
    public string Name => string.IsNullOrWhiteSpace(Config.Name) ? Config.Id : Config.Name;
    public string ModelPath => Config.ModelPath;
    public string Quantization => Config.Gguf is { Quantization.Length: > 0 } g ? g.Quantization : "GGUF";
    public string Architecture => Config.Gguf is { Architecture.Length: > 0 } g ? g.Architecture : "";
    public string ContextSummary => LocalModelEditorViewModel.FormatContext(Config.ContextSize) + " ctx";
    public string GpuLayersSummary => Config.GpuLayers < 0
        ? "All GPU"
        : Config.GpuLayers == 0
            ? "CPU only"
            : Config.Gguf is { BlockCount: > 0 } g
                ? $"{Math.Min(Config.GpuLayers, g.BlockCount)}/{g.BlockCount} layers"
                : $"{Config.GpuLayers} layers";
    public bool HasVision => !string.IsNullOrWhiteSpace(Config.MmprojPath);
    public bool IsReasoning => Config.Reasoning;
    public bool Pinned => Config.Pinned;

    public string StateLabel => Runtime.State switch
    {
        "loaded" => Runtime.ActiveRequests > 0 ? $"Busy ({Runtime.ActiveRequests})" : "Loaded",
        "loading" => string.IsNullOrWhiteSpace(Runtime.Progress) ? "Loading…" : Runtime.Progress!,
        "unloading" => "Unloading…",
        "failed" => "Failed",
        _ => "Unloaded",
    };

    public string StateTone => Runtime.State switch
    {
        "loaded" => "ok",
        "loading" or "unloading" => "warn",
        "failed" => "danger",
        _ => "",
    };

    public bool IsLoaded => Runtime.State == "loaded";
    public bool IsLoading => Runtime.State is "loading" or "unloading";
    public bool CanLoad => !Busy && Runtime.State is not ("loaded" or "loading" or "unloading");
    public bool CanUnload => !Busy && Runtime.State == "loaded";

    public string VramSummary
    {
        get
        {
            if (IsLoaded && Runtime.ActualVramMiB is { } actual and > 0)
                return $"VRAM: {GpuCardViewModel.FormatGiB(actual)} active";
            var src = Estimate.Source == "measured" ? "calibrated" : "est.";
            return Estimate.CpuOnly
                ? $"CPU RAM: ~{GpuCardViewModel.FormatGiB(Estimate.WeightsMiB)} (0 GPU VRAM)"
                : $"VRAM: ~{GpuCardViewModel.FormatGiB(Estimate.TotalMiB)} ({src})";
        }
    }

    public string FitBadge => Fit.Status switch
    {
        "loaded" => "",
        "fits" => "Fits in GPU",
        "fits_with_eviction" => Fit.WouldEvict.Count > 0 ? $"Evicts {string.Join(", ", Fit.WouldEvict)}" : "Fits after eviction",
        "busy" => "GPU busy",
        "insufficient" => "Exceeds VRAM",
        _ => "",
    };

    public string FitTone => Fit.Status switch
    {
        "fits" => "ok",
        "fits_with_eviction" or "busy" => "warn",
        "insufficient" => "danger",
        _ => "",
    };

    public bool HasFitBadge => !IsLoaded && FitBadge.Length > 0;
    public string? FitReason => !IsLoaded && Fit.Status is "fits_with_eviction" or "busy" or "insufficient" ? Fit.Reason : null;
    public bool HasFitReason => !string.IsNullOrWhiteSpace(FitReason);
    public string? RuntimeError => Runtime.Error;
    public bool HasError => !string.IsNullOrWhiteSpace(RuntimeError);
    public string PinLabel => Pinned ? "Pinned" : "Pin";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLoad))]
    [NotifyPropertyChangedFor(nameof(CanUnload))]
    private bool busy;

    [RelayCommand] private Task LoadAsync() => owner.LoadModelAsync(this);
    [RelayCommand] private Task UnloadAsync() => owner.UnloadModelAsync(this);
    [RelayCommand] private Task TogglePinAsync() => owner.TogglePinAsync(this);
    [RelayCommand] private void Edit() => owner.EditModel(this);
    [RelayCommand] private void Logs() => owner.ShowLogs(this);
    [RelayCommand] private Task RemoveAsync() => owner.RemoveModelAsync(this);
}

/// <summary>Settings › Local models page view model.</summary>
public sealed partial class LocalModelsPageViewModel : ObservableObject
{
    private readonly AppServices services;
    private LocalLlamaSnapshotDto? lastSnapshot;
    private int refreshQueued;

    public LocalModelsPageViewModel(AppServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        this.services = services;
        evictionPolicy = EvictionPolicies[0];
    }

    /// <summary>Shows a modal overlay dialog in the main window.</summary>
    public Action<OverlayViewModel>? ShowDialog { get; set; }

    /// <summary>Refreshes /v1/desk/models across all pickers.</summary>
    public Func<Task>? RefreshCatalog { get; set; }

    public ObservableCollection<GpuCardViewModel> GpuCards { get; } = [];
    public ObservableCollection<LocalModelCardViewModel> Models { get; } = [];

    public IReadOnlyList<Choice> EvictionPolicies { get; } =
    [
        new("auto-evict-idle", "Auto-evict idle models (LRU)", "Automatically unload idle non-pinned models when GPU memory is needed for another model."),
        new("never-evict", "Never evict automatically", "Refuse to load a conflicting model until you manually unload an existing one."),
    ];

    [ObservableProperty] private bool loaded;
    [ObservableProperty] private bool busy;
    [ObservableProperty] private string? error;
    [ObservableProperty] private string? notice;

    // GPU & RAM summary
    [ObservableProperty] private bool hasGpu;
    [ObservableProperty] private string gpuSourceSummary = "";
    [ObservableProperty] private string ramSummary = "";

    // llama-server binary
    [ObservableProperty] private bool binaryFound;
    [ObservableProperty] private string binaryBadge = "Checking";
    [ObservableProperty] private string binarySummary = "Checking llama-server…";
    [ObservableProperty] private string binaryTone = "";
    /// <summary>A llama-server found on PATH or in a standard folder, offered with "Use it"; the host runs only a picked one.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasDetectedBinary))] private string? detectedBinaryPath;
    public bool HasDetectedBinary => !string.IsNullOrWhiteSpace(DetectedBinaryPath);

    // Global settings inputs
    [ObservableProperty] private string serverBinaryPath = "";
    [ObservableProperty] private Choice evictionPolicy;
    [ObservableProperty] private string vramReserveText = "1024";
    [ObservableProperty] private string idleUnloadText = "0";
    [ObservableProperty] private string startupTimeoutText = "120";
    [ObservableProperty] private bool showGlobalSettings;

    public bool HasModels => Models.Count > 0;
    public bool HasLoadedModels => Models.Any(m => m.IsLoaded);
    public IReadOnlyList<GpuDeviceDto> KnownDevices => lastSnapshot?.Gpu.Devices ?? [];

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (!services.Host.IsConnected) return;
        Busy = true;
        Error = null;
        try
        {
            var snap = await services.Host.Desk.LocalModelsAsync().ConfigureAwait(true);
            Apply(snap);
            Loaded = true;
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
        finally { Busy = false; }
    }

    /// <summary>Called on a <c>local-llama</c> SSE event from the host.</summary>
    public async Task OnLocalLlamaChangedAsync()
    {
        if (!Loaded || !services.Host.IsConnected) return;
        if (Interlocked.Exchange(ref refreshQueued, 1) != 0) return;
        try
        {
            await Task.Delay(80).ConfigureAwait(true);
            var snap = await services.Host.Desk.LocalModelsAsync().ConfigureAwait(true);
            services.Ui.Post(() => Apply(snap));
        }
        catch (DurableApiException) { /* Next refresh updates. */ }
        catch (HttpRequestException) { /* Stream health handles host loss. */ }
        finally { Interlocked.Exchange(ref refreshQueued, 0); }
    }

    internal void Apply(LocalLlamaSnapshotDto snap)
    {
        lastSnapshot = snap;

        // Global settings
        ServerBinaryPath = snap.Settings.ServerBinaryPath ?? "";
        EvictionPolicy = EvictionPolicies.FirstOrDefault(c => c.Value == snap.Settings.EvictionPolicy) ?? EvictionPolicies[0];
        VramReserveText = snap.Settings.VramReserveMiB.ToString(CultureInfo.InvariantCulture);
        IdleUnloadText = snap.Settings.IdleUnloadMinutes.ToString(CultureInfo.InvariantCulture);
        StartupTimeoutText = snap.Settings.StartupTimeoutSeconds.ToString(CultureInfo.InvariantCulture);

        // Binary status
        BinaryFound = snap.Binary.Found;
        DetectedBinaryPath = snap.Binary.Found ? null : snap.Binary.Detected;
        BinaryBadge = snap.Binary.Found ? "Ready" : HasDetectedBinary ? "Not chosen" : "Missing";
        BinaryTone = snap.Binary.Found ? "ok" : "warn";
        BinarySummary = snap.Binary.Found
            ? string.IsNullOrWhiteSpace(snap.Binary.Version)
                ? $"llama-server found: {snap.Binary.Path}"
                : $"llama-server ready ({snap.Binary.Version}) · {snap.Binary.Path}"
            : snap.Binary.Error ?? "Pick llama-server.exe in Engine settings below. PiSharp only runs a llama-server you picked.";
        if (!snap.Binary.Found && !Loaded) ShowGlobalSettings = true;

        // GPU cards
        var managedPids = snap.Models
            .Where(m => m.Runtime.State == "loaded" && m.Runtime.Pid is > 0)
            .Select(m => m.Runtime.Pid!.Value)
            .ToHashSet();

        GpuCards.Clear();
        foreach (var dev in snap.Gpu.Devices)
        {
            var piSharpMiB = snap.Gpu.Processes
                .Where(p => p.GpuIndex == dev.Index && managedPids.Contains(p.Pid))
                .Sum(p => p.UsedMiB);
            if (piSharpMiB == 0 && snap.Gpu.Devices.Count == 1)
            {
                piSharpMiB = snap.Models
                    .Where(m => m.Runtime.State == "loaded")
                    .Sum(m => m.Runtime.ActualVramMiB ?? m.Estimate.TotalMiB);
            }
            GpuCards.Add(new GpuCardViewModel(dev, piSharpMiB, snap.Settings.VramReserveMiB));
        }
        HasGpu = GpuCards.Count > 0;
        GpuSourceSummary = HasGpu
            ? $"Telemetry: {snap.Gpu.Source.ToUpperInvariant()} · {GpuCards.Count} GPU{(GpuCards.Count == 1 ? "" : "s")}"
            : snap.Gpu.Error ?? "No dedicated GPU detected (CPU-only offloading available).";
        RamSummary = snap.Gpu.TotalRamMiB > 0
            ? $"System RAM: {GpuCardViewModel.FormatGiB(snap.Gpu.AvailableRamMiB)} free / {GpuCardViewModel.FormatGiB(snap.Gpu.TotalRamMiB)} total"
            : "";

        // Model cards
        Models.Clear();
        foreach (var item in snap.Models)
            Models.Add(new LocalModelCardViewModel(this, item));
        OnPropertyChanged(nameof(HasModels));
        OnPropertyChanged(nameof(HasLoadedModels));
    }

    [RelayCommand] private void DismissError() => Error = null;
    [RelayCommand] private void ToggleGlobalSettings() => ShowGlobalSettings = !ShowGlobalSettings;

    [RelayCommand]
    private void BrowseBinary()
    {
        var initialDir = !string.IsNullOrWhiteSpace(ServerBinaryPath) && File.Exists(ServerBinaryPath)
            ? Path.GetDirectoryName(ServerBinaryPath)
            : null;
        var picked = services.Shell.PickFile("Select llama-server executable", "llama-server (*.exe)|*.exe|All files (*.*)|*.*", initialDir);
        if (!string.IsNullOrWhiteSpace(picked)) ServerBinaryPath = picked;
    }

    /// <summary>Picks the llama-server the host found (shown in full in the status line) and saves it: from then on the host runs it.</summary>
    [RelayCommand]
    private async Task UseDetectedBinaryAsync()
    {
        if (DetectedBinaryPath is not { Length: > 0 } detected) return;
        ServerBinaryPath = detected;
        await SaveSettingsAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        Error = null;
        Notice = null;
        if (!long.TryParse(VramReserveText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var reserve) || reserve < 0 || reserve > 65536)
        {
            Error = "VRAM reserve must be an integer between 0 and 65536 MiB.";
            return;
        }
        if (!int.TryParse(IdleUnloadText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var idle) || idle < 0 || idle > 1440)
        {
            Error = "Idle auto-unload must be between 0 (disabled) and 1440 minutes.";
            return;
        }
        if (!int.TryParse(StartupTimeoutText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeout) || timeout < 10 || timeout > 600)
        {
            Error = "Startup timeout must be between 10 and 600 seconds.";
            return;
        }
        try
        {
            await services.Host.Desk.SaveLocalModelSettingsAsync(new LocalLlamaSettingsDto
            {
                ServerBinaryPath = ServerBinaryPath.Trim(),
                EvictionPolicy = EvictionPolicy.Value,
                VramReserveMiB = reserve,
                IdleUnloadMinutes = idle,
                StartupTimeoutSeconds = timeout,
            }).ConfigureAwait(true);
            Notice = "Local llama.cpp settings saved.";
            await LoadAsync().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
    }

    [RelayCommand]
    private void AddModel()
    {
        Error = null;
        var editor = new LocalModelEditorViewModel(services, null, KnownDevices, async () =>
        {
            await LoadAsync().ConfigureAwait(true);
            if (RefreshCatalog is not null) await RefreshCatalog().ConfigureAwait(true);
        });
        ShowDialog?.Invoke(editor);
    }

    internal void EditModel(LocalModelCardViewModel card)
    {
        Error = null;
        var editor = new LocalModelEditorViewModel(services, card.Config, KnownDevices, async () =>
        {
            await LoadAsync().ConfigureAwait(true);
            if (RefreshCatalog is not null) await RefreshCatalog().ConfigureAwait(true);
        });
        ShowDialog?.Invoke(editor);
    }

    internal void ShowLogs(LocalModelCardViewModel card)
    {
        var logs = new LocalModelLogsViewModel(services, card.Id, card.Name);
        ShowDialog?.Invoke(logs);
        _ = logs.LoadAsync();
    }

    internal async Task LoadModelAsync(LocalModelCardViewModel card)
    {
        Error = null;
        Notice = null;
        card.Busy = true;
        try
        {
            var result = await services.Host.Desk.LoadLocalModelAsync(card.Id).ConfigureAwait(true);
            Notice = result.EvictedModels.Count > 0
                ? $"Loaded {card.Name} (evicted idle: {string.Join(", ", result.EvictedModels)})."
                : $"Loaded {card.Name}.";
            await LoadAsync().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
        finally { card.Busy = false; }
    }

    internal async Task UnloadModelAsync(LocalModelCardViewModel card)
    {
        Error = null;
        Notice = null;
        card.Busy = true;
        try
        {
            await services.Host.Desk.UnloadLocalModelAsync(card.Id).ConfigureAwait(true);
            Notice = $"Unloaded {card.Name}.";
            await LoadAsync().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
        finally { card.Busy = false; }
    }

    internal async Task TogglePinAsync(LocalModelCardViewModel card)
    {
        Error = null;
        try
        {
            await services.Host.Desk.SetLocalModelPinnedAsync(card.Id, !card.Pinned).ConfigureAwait(true);
            await LoadAsync().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
    }

    internal async Task RemoveModelAsync(LocalModelCardViewModel card)
    {
        if (!services.Shell.Confirm("Remove local model", $"Remove \"{card.Name}\" from PiSharp? (Your .gguf file on disk is NOT deleted.)"))
            return;
        Error = null;
        Notice = null;
        try
        {
            await services.Host.Desk.RemoveLocalModelAsync(card.Id).ConfigureAwait(true);
            Notice = $"Removed {card.Name}.";
            await LoadAsync().ConfigureAwait(true);
            if (RefreshCatalog is not null) await RefreshCatalog().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
    }

    [RelayCommand]
    private async Task UnloadIdleAsync()
    {
        Error = null;
        Notice = null;
        try
        {
            var unloaded = await services.Host.Desk.UnloadIdleLocalModelsAsync().ConfigureAwait(true);
            Notice = unloaded.Count > 0
                ? $"Unloaded idle models: {string.Join(", ", unloaded)}."
                : "No idle unpinned models are loaded.";
            await LoadAsync().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
    }
}
