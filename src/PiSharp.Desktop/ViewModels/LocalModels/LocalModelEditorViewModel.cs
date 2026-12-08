// Add/Edit Local GGUF Model modal dialog: file picker, GGUF header inspection, 64k/128k/256k/512k/1M context presets
// (automatically disabling presets above the model's GGUF max context length), GPU offload & KV cache tuning, live VRAM fit preview,
// and Save / Save & Load.
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.LocalModels;

/// <summary>One context-size quick preset button (64k, 128k, 256k, 512k, 1M) with model-max clamping.</summary>
public sealed partial class ContextPresetItem : ObservableObject
{
    public ContextPresetItem(string label, int tokens)
    {
        Label = label;
        Tokens = tokens;
        tooltip = $"Set context size to {label} ({tokens:N0} tokens).";
    }

    public string Label { get; }
    public int Tokens { get; }

    [ObservableProperty] private bool isEnabled = true;
    [ObservableProperty] private bool isSelected;
    [ObservableProperty] private string tooltip;
}

/// <summary>Add or edit a local GGUF model configuration.</summary>
public sealed partial class LocalModelEditorViewModel : OverlayViewModel
{
    /// <summary>Required context size quick presets: 64k, 128k, 256k, 512k, 1M.</summary>
    public static readonly (string Label, int Tokens)[] PresetDefinitions =
    [
        ("64k", 65536),
        ("128k", 131072),
        ("256k", 262144),
        ("512k", 524288),
        ("1M", 1048576),
    ];

    private readonly AppServices services;
    private readonly Func<Task> onSaved;
    private readonly string? originalId;
    private GgufMetadataDto? gguf;
    private CancellationTokenSource? debounceCts;
    private bool suppressRefresh;

    public LocalModelEditorViewModel(AppServices services, LocalLlamaModelConfigDto? existing, IReadOnlyList<GpuDeviceDto> devices, Func<Task> onSaved)
    {
        ArgumentNullException.ThrowIfNull(services);
        this.services = services;
        this.onSaved = onSaved;
        originalId = existing?.Id;
        IsEdit = existing is not null;
        Title = IsEdit ? $"Edit {existing!.Name}" : "Add local GGUF model";

        foreach (var (label, tokens) in PresetDefinitions)
            ContextPresets.Add(new ContextPresetItem(label, tokens));

        var gpuList = new List<Choice>
        {
            new("auto", "Auto (best free GPU)", "Let PiSharp pick the GPU with the most free memory."),
            new("split-layer", "Split across GPUs (layer)", "Distribute transformer layers across all GPUs (--split-mode layer)."),
            new("split-row", "Split across GPUs (row)", "Split tensor rows across GPUs (--split-mode row)."),
        };
        foreach (var dev in devices)
            gpuList.Add(new(dev.Index.ToString(CultureInfo.InvariantCulture), $"GPU {dev.Index}: {dev.Name} ({GpuCardViewModel.FormatGiB(dev.TotalMiB)})", ""));
        GpuDeviceChoices = gpuList;

        suppressRefresh = true;
        try
        {
            if (existing is not null)
            {
                modelPath = existing.ModelPath;
                mmprojPath = existing.MmprojPath ?? "";
                modelId = existing.Id;
                displayName = existing.Name;
                contextSizeText = existing.ContextSize.ToString(CultureInfo.InvariantCulture);
                allGpuLayers = existing.GpuLayers < 0;
                gpuLayers = existing.GpuLayers < 0 ? (existing.Gguf?.BlockCount > 0 ? existing.Gguf.BlockCount : 32) : existing.GpuLayers;
                flashAttention = existing.FlashAttention;
                kvCacheTypeK = existing.KvCacheTypeK;
                kvCacheTypeV = existing.KvCacheTypeV;
                parallelSlotsText = existing.ParallelSlots.ToString(CultureInfo.InvariantCulture);
                batchSizeText = existing.BatchSize.ToString(CultureInfo.InvariantCulture);
                ubatchSizeText = existing.UbatchSize.ToString(CultureInfo.InvariantCulture);
                threadsText = existing.Threads.ToString(CultureInfo.InvariantCulture);
                gpuDevice = GpuDeviceChoices.FirstOrDefault(c => c.Value == existing.GpuDevice) ?? GpuDeviceChoices[0];
                tensorSplit = existing.TensorSplit ?? "";
                jinja = existing.Jinja;
                reasoning = existing.Reasoning;
                reasoningFormat = existing.ReasoningFormat;
                chatTemplate = existing.ChatTemplate ?? "";
                mlock = existing.Mlock;
                noMmap = existing.NoMmap;
                extraArgs = existing.ExtraArgs ?? "";
                pinned = existing.Pinned;
                if (existing.Gguf is not null) ApplyGgufMetadata(existing.Gguf);
            }
            else
            {
                gpuDevice = GpuDeviceChoices[0];
            }
            UpdatePresetStates();
        }
        finally
        {
            suppressRefresh = false;
        }

        if (IsEdit && !string.IsNullOrWhiteSpace(modelPath))
            _ = RefreshEstimateAsync();
    }

    public bool IsEdit { get; }
    public string Title { get; }
    public ObservableCollection<ContextPresetItem> ContextPresets { get; } = [];
    public IReadOnlyList<string> FlashAttentionChoices { get; } = ["on", "off", "auto"];
    public IReadOnlyList<string> KvCacheChoices { get; } = ["f16", "bf16", "q8_0", "q4_0", "q4_1", "q5_0", "q5_1"];
    public IReadOnlyList<string> ReasoningFormatChoices { get; } = ["auto", "deepseek", "none"];
    public IReadOnlyList<Choice> GpuDeviceChoices { get; }

    [ObservableProperty] private string modelPath = "";
    [ObservableProperty] private string mmprojPath = "";
    [ObservableProperty] private string modelId = "";
    [ObservableProperty] private string displayName = "";

    [ObservableProperty] private int modelMaxContext;
    [ObservableProperty] private string modelMaxContextText = "";
    [ObservableProperty] private int maxGpuLayers = 64;

    [ObservableProperty] private string contextSizeText = "65536";
    [ObservableProperty] private bool allGpuLayers = true;
    [ObservableProperty] private int gpuLayers = 32;
    [ObservableProperty] private string flashAttention = "on";
    [ObservableProperty] private string kvCacheTypeK = "f16";
    [ObservableProperty] private string kvCacheTypeV = "f16";
    [ObservableProperty] private string parallelSlotsText = "1";
    [ObservableProperty] private string batchSizeText = "2048";
    [ObservableProperty] private string ubatchSizeText = "512";
    [ObservableProperty] private string threadsText = "0";
    [ObservableProperty] private Choice gpuDevice;
    [ObservableProperty] private string tensorSplit = "";
    [ObservableProperty] private bool jinja = true;
    [ObservableProperty] private bool reasoning;
    [ObservableProperty] private string reasoningFormat = "auto";
    [ObservableProperty] private string chatTemplate = "";
    [ObservableProperty] private bool mlock;
    [ObservableProperty] private bool noMmap;
    [ObservableProperty] private string extraArgs = "";
    [ObservableProperty] private bool pinned;
    [ObservableProperty] private bool showAdvanced;

    // Inspection & live VRAM preview state
    [ObservableProperty] private bool hasInspected;
    [ObservableProperty] private bool inspecting;
    [ObservableProperty] private string ggufSummary = "";
    [ObservableProperty] private string vramBreakdown = "";
    [ObservableProperty] private string fitHeadline = "";
    [ObservableProperty] private string fitReason = "";
    [ObservableProperty] private string fitTone = "";

    [ObservableProperty] private bool saving;
    [ObservableProperty] private string? error;
    [ObservableProperty] private string? statusMessage;

    public string IdPrefixExample => $"local-llama/{(string.IsNullOrWhiteSpace(ModelId) ? "my-model" : ModelId.Trim())}";
    public bool CanConfigureManualLayers => !AllGpuLayers;
    public bool ShowTensorSplit => GpuDevice.Value is "split-layer" or "split-row";

    partial void OnModelIdChanged(string value) => OnPropertyChanged(nameof(IdPrefixExample));
    partial void OnAllGpuLayersChanged(bool value) { OnPropertyChanged(nameof(CanConfigureManualLayers)); ScheduleEstimateRefresh(); }
    partial void OnGpuLayersChanged(int value) => ScheduleEstimateRefresh();
    partial void OnFlashAttentionChanged(string value) => ScheduleEstimateRefresh();
    partial void OnKvCacheTypeKChanged(string value) => ScheduleEstimateRefresh();
    partial void OnKvCacheTypeVChanged(string value) => ScheduleEstimateRefresh();
    partial void OnParallelSlotsTextChanged(string value) => ScheduleEstimateRefresh();
    partial void OnBatchSizeTextChanged(string value) => ScheduleEstimateRefresh();
    partial void OnUbatchSizeTextChanged(string value) => ScheduleEstimateRefresh();
    partial void OnMmprojPathChanged(string value) => ScheduleEstimateRefresh();
    partial void OnGpuDeviceChanged(Choice value) { OnPropertyChanged(nameof(ShowTensorSplit)); ScheduleEstimateRefresh(); }

    partial void OnContextSizeTextChanged(string value)
    {
        UpdatePresetStates();
        ScheduleEstimateRefresh();
    }

    partial void OnModelMaxContextChanged(int value)
    {
        ModelMaxContextText = value > 0
            ? $"Max allowed by model: {FormatContext(value)} ({value:N0} tokens)"
            : "";
        UpdatePresetStates();
    }

    [RelayCommand] private void ToggleAdvanced() => ShowAdvanced = !ShowAdvanced;

    [RelayCommand]
    private void SelectContextPreset(ContextPresetItem? preset)
    {
        if (preset is null || !preset.IsEnabled) return;
        suppressRefresh = true;
        try
        {
            ContextSizeText = preset.Tokens.ToString(CultureInfo.InvariantCulture);
            UpdatePresetStates();
        }
        finally { suppressRefresh = false; }
        _ = RefreshEstimateAsync();
    }

    [RelayCommand]
    private async Task BrowseModelAsync()
    {
        var initial = !string.IsNullOrWhiteSpace(ModelPath) && File.Exists(ModelPath) ? Path.GetDirectoryName(ModelPath) : null;
        var picked = services.Shell.PickFile("Select GGUF model file", "GGUF models (*.gguf)|*.gguf|All files (*.*)|*.*", initial);
        if (string.IsNullOrWhiteSpace(picked)) return;
        ModelPath = picked;
        await InspectFileAsync(populateDefaults: true).ConfigureAwait(true);
    }

    [RelayCommand]
    private void BrowseMmproj()
    {
        var initial = !string.IsNullOrWhiteSpace(MmprojPath) && File.Exists(MmprojPath)
            ? Path.GetDirectoryName(MmprojPath)
            : !string.IsNullOrWhiteSpace(ModelPath) && File.Exists(ModelPath)
                ? Path.GetDirectoryName(ModelPath)
                : null;
        var picked = services.Shell.PickFile("Select multimodal projector (mmproj.gguf)", "GGUF projector (*.gguf)|*.gguf|All files (*.*)|*.*", initial);
        if (!string.IsNullOrWhiteSpace(picked)) MmprojPath = picked;
    }

    [RelayCommand]
    private void ClearMmproj() => MmprojPath = "";

    [RelayCommand]
    public Task InspectAsync() => InspectFileAsync(populateDefaults: !HasInspected && !IsEdit);

    /// <summary>Inspects the chosen .gguf file header and refreshes live VRAM estimates and context preset bounds.</summary>
    public async Task InspectFileAsync(bool populateDefaults)
    {
        if (string.IsNullOrWhiteSpace(ModelPath))
        {
            Error = "Pick a .gguf model file first.";
            return;
        }
        Error = null;
        Inspecting = true;
        try
        {
            var overrides = populateDefaults ? null : BuildConfigDraft();
            var mmprojArg = populateDefaults ? null : MmprojPath.Trim();
            var result = await services.Host.Desk.InspectLocalModelAsync(ModelPath.Trim(), mmprojArg, overrides).ConfigureAwait(true);
            ApplyInspectResult(result, populateDefaults);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
        finally { Inspecting = false; }
    }

    /// <summary>Recalculates VRAM estimate and fit against the host's live GPU snapshot without overwriting user inputs.</summary>
    public async Task RefreshEstimateAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ModelPath) || !services.Host.IsConnected) return;
        try
        {
            var result = await services.Host.Desk.InspectLocalModelAsync(ModelPath.Trim(), MmprojPath.Trim(), BuildConfigDraft(), cancellationToken)
                .ConfigureAwait(true);
            ApplyInspectResult(result, populateDefaults: false);
        }
        catch (OperationCanceledException) { /* Superseded by newer edit. */ }
        catch (DurableApiException) { /* Keep last preview until explicit inspect/save. */ }
        catch (HttpRequestException) { /* Keep last preview. */ }
    }

    /// <summary>Applies a GGUF inspection result to the editor state, clamping context presets to the model's max context.</summary>
    internal void ApplyInspectResult(LocalLlamaInspectDto result, bool populateDefaults)
    {
        suppressRefresh = true;
        try
        {
            ApplyGgufMetadata(result.Gguf);
            if (populateDefaults)
            {
                if (string.IsNullOrWhiteSpace(ModelId) || !IsEdit) ModelId = result.SuggestedId;
                if (string.IsNullOrWhiteSpace(DisplayName) || !IsEdit) DisplayName = result.SuggestedName;
                ContextSizeText = result.DefaultContextSize.ToString(CultureInfo.InvariantCulture);
                Reasoning = result.Gguf.DetectedReasoning;
                if (string.IsNullOrWhiteSpace(MmprojPath) && !string.IsNullOrWhiteSpace(result.Gguf.SuggestedMmprojPath))
                    MmprojPath = result.Gguf.SuggestedMmprojPath;
                if (AllGpuLayers && result.Gguf.BlockCount > 0) GpuLayers = result.Gguf.BlockCount;
            }
            else if (result.Gguf.ContextLength > 0 && TryParsePositive(ContextSizeText, out var currentCtx) && currentCtx > result.Gguf.ContextLength)
            {
                ContextSizeText = result.Gguf.ContextLength.ToString(CultureInfo.InvariantCulture);
            }

            UpdatePresetStates();
            ApplyEstimateAndFit(result.Estimate, result.Fit);
        }
        finally
        {
            suppressRefresh = false;
        }
    }

    private void ApplyGgufMetadata(GgufMetadataDto meta)
    {
        gguf = meta;
        HasInspected = true;
        ModelMaxContext = meta.ContextLength;
        MaxGpuLayers = meta.BlockCount > 0 ? meta.BlockCount : 64;

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(meta.Architecture)) parts.Add(meta.Architecture);
        if (!string.IsNullOrWhiteSpace(meta.Quantization)) parts.Add(meta.Quantization);
        if (meta.TotalFileBytes > 0)
        {
            var gb = meta.TotalFileBytes / (1024.0 * 1024.0 * 1024.0);
            var sizeStr = string.Format(CultureInfo.InvariantCulture, "{0:0.00} GB", gb);
            parts.Add(meta.ShardCount > 1 ? $"{sizeStr} ({meta.ShardCount} shards)" : sizeStr);
        }
        if (meta.BlockCount > 0) parts.Add($"{meta.BlockCount} layers");
        if (meta.ContextLength > 0) parts.Add($"max ctx {FormatContext(meta.ContextLength)}");
        if (meta.DetectedReasoning) parts.Add("reasoning detected");
        GgufSummary = string.Join(" · ", parts);
    }

    private void ApplyEstimateAndFit(VramEstimateDto estimate, VramFitDto fit)
    {
        if (estimate.CpuOnly)
        {
            VramBreakdown = $"CPU-only offload: 0 MiB GPU VRAM · ~{GpuCardViewModel.FormatGiB(estimate.WeightsMiB)} system RAM";
        }
        else
        {
            var parts = new List<string>
            {
                $"Weights {GpuCardViewModel.FormatGiB(estimate.WeightsMiB)}",
                $"KV cache {GpuCardViewModel.FormatGiB(estimate.KvCacheMiB)}",
                $"Overhead {GpuCardViewModel.FormatGiB(estimate.ComputeOverheadMiB)}",
            };
            if (estimate.MmprojMiB > 0) parts.Insert(1, $"Vision {GpuCardViewModel.FormatGiB(estimate.MmprojMiB)}");
            var label = estimate.Source == "measured" ? "Measured total" : "Estimated total";
            VramBreakdown = $"{label}: {GpuCardViewModel.FormatGiB(estimate.TotalMiB)} ({string.Join(" + ", parts)})";
        }

        FitTone = fit.Status switch
        {
            "loaded" or "fits" => "ok",
            "fits_with_eviction" or "busy" => "warn",
            "insufficient" => "danger",
            _ => "",
        };
        FitHeadline = fit.Status switch
        {
            "loaded" => "Currently loaded in GPU memory",
            "fits" => $"Fits in available GPU memory ({GpuCardViewModel.FormatGiB(fit.FreeMiB)} free)",
            "fits_with_eviction" => fit.WouldEvict.Count > 0
                ? $"Fits after evicting idle: {string.Join(", ", fit.WouldEvict)}"
                : "Fits after evicting idle models",
            "busy" => "Blocked while active/pinned model holds GPU VRAM",
            "insufficient" => "Exceeds available GPU VRAM",
            _ => "",
        };
        FitReason = fit.Reason;
    }

    private void UpdatePresetStates()
    {
        var hasCtx = TryParsePositive(ContextSizeText, out var currentCtx);
        foreach (var preset in ContextPresets)
        {
            var allowed = ModelMaxContext <= 0 || preset.Tokens <= ModelMaxContext;
            preset.IsEnabled = allowed;
            preset.IsSelected = hasCtx && currentCtx == preset.Tokens;
            preset.Tooltip = allowed
                ? $"Set context size to {preset.Label} ({preset.Tokens:N0} tokens)."
                : $"Disabled: exceeds this model's maximum allowed context ({FormatContext(ModelMaxContext)} / {ModelMaxContext:N0} tokens).";
        }
    }

    private void ScheduleEstimateRefresh()
    {
        if (suppressRefresh || !HasInspected || string.IsNullOrWhiteSpace(ModelPath)) return;
        debounceCts?.Cancel();
        debounceCts?.Dispose();
        var cts = debounceCts = new CancellationTokenSource();
        _ = RunDebouncedRefreshAsync(cts.Token);
    }

    private async Task RunDebouncedRefreshAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(160, token).ConfigureAwait(true);
            await RefreshEstimateAsync(token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) { /* Superseded. */ }
    }

    [RelayCommand]
    private Task SaveAsync() => SaveCoreAsync(loadAfter: false);

    [RelayCommand]
    private Task SaveAndLoadAsync() => SaveCoreAsync(loadAfter: true);

    private async Task SaveCoreAsync(bool loadAfter)
    {
        Error = null;
        StatusMessage = null;
        var config = ValidateAndBuild(out var validationError);
        if (config is null)
        {
            Error = validationError;
            return;
        }

        Saving = true;
        try
        {
            StatusMessage = "Saving model configuration…";
            var saved = await services.Host.Desk.SaveLocalModelAsync(config, originalId).ConfigureAwait(true);
            if (loadAfter)
            {
                StatusMessage = "Loading model into GPU memory…";
                await services.Host.Desk.LoadLocalModelAsync(saved.Config.Id).ConfigureAwait(true);
            }
            await onSaved().ConfigureAwait(true);
            Close?.Invoke();
        }
        catch (DurableApiException failure)
        {
            Error = failure.Message;
            // If Save succeeded before Load failed, still refresh the page list so the user sees their saved model.
            if (loadAfter) await onSaved().ConfigureAwait(true);
        }
        catch (HttpRequestException failure) { Error = failure.Message; }
        finally
        {
            Saving = false;
            StatusMessage = null;
        }
    }

    private LocalLlamaModelConfigDto? ValidateAndBuild(out string? validationError)
    {
        validationError = null;
        if (string.IsNullOrWhiteSpace(ModelPath))
        {
            validationError = "Pick a .gguf model file first.";
            return null;
        }
        if (string.IsNullOrWhiteSpace(ModelId))
        {
            validationError = "Model ID is required (lowercase letters, digits, dashes).";
            return null;
        }
        if (!TryParsePositive(ContextSizeText, out var ctx) || ctx < 512)
        {
            validationError = "Context size must be an integer of at least 512 tokens.";
            return null;
        }
        if (ModelMaxContext > 0 && ctx > ModelMaxContext)
        {
            validationError = $"Context size ({ctx:N0}) exceeds this model's maximum allowed context ({ModelMaxContext:N0}).";
            return null;
        }
        return BuildConfigDraft();
    }

    private LocalLlamaModelConfigDto BuildConfigDraft()
    {
        _ = TryParsePositive(ContextSizeText, out var ctx);
        if (ctx < 512) ctx = 65536;
        if (ModelMaxContext > 0 && ctx > ModelMaxContext) ctx = ModelMaxContext;
        _ = int.TryParse(ParallelSlotsText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parallel);
        _ = int.TryParse(BatchSizeText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var batch);
        _ = int.TryParse(UbatchSizeText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ubatch);
        _ = int.TryParse(ThreadsText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var threads);

        return new LocalLlamaModelConfigDto
        {
            Id = ModelId.Trim().ToLowerInvariant(),
            Name = string.IsNullOrWhiteSpace(DisplayName) ? ModelId.Trim() : DisplayName.Trim(),
            ModelPath = ModelPath.Trim(),
            MmprojPath = string.IsNullOrWhiteSpace(MmprojPath) ? null : MmprojPath.Trim(),
            Gguf = gguf,
            ContextSize = ctx,
            GpuLayers = AllGpuLayers ? -1 : Math.Max(0, GpuLayers),
            FlashAttention = FlashAttention,
            KvCacheTypeK = KvCacheTypeK,
            KvCacheTypeV = KvCacheTypeV,
            ParallelSlots = Math.Clamp(parallel <= 0 ? 1 : parallel, 1, 16),
            BatchSize = Math.Clamp(batch <= 0 ? 2048 : batch, 64, 16384),
            UbatchSize = Math.Clamp(ubatch <= 0 ? 512 : ubatch, 64, 8192),
            Threads = Math.Max(0, threads),
            GpuDevice = GpuDevice.Value,
            TensorSplit = string.IsNullOrWhiteSpace(TensorSplit) ? null : TensorSplit.Trim(),
            Jinja = Jinja,
            Reasoning = Reasoning,
            ReasoningFormat = ReasoningFormat,
            ChatTemplate = string.IsNullOrWhiteSpace(ChatTemplate) ? null : ChatTemplate.Trim(),
            Mlock = Mlock,
            NoMmap = NoMmap,
            ExtraArgs = string.IsNullOrWhiteSpace(ExtraArgs) ? null : ExtraArgs.Trim(),
            Pinned = Pinned,
        };
    }

    private static bool TryParsePositive(string? text, out int value) =>
        int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value > 0;

    public static string FormatContext(int tokens) => tokens switch
    {
        >= 1048576 when tokens % 1048576 == 0 => $"{tokens / 1048576}M",
        >= 1048576 => string.Format(CultureInfo.InvariantCulture, "{0:0.#}M", tokens / 1048576.0),
        >= 1024 when tokens % 1024 == 0 => $"{tokens / 1024}k",
        >= 1024 => string.Format(CultureInfo.InvariantCulture, "{0:0.#}k", tokens / 1024.0),
        _ => tokens.ToString(CultureInfo.InvariantCulture),
    };
}
