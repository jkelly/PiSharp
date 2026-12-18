// Decision 0019 (PiSharp Desktop): provider → model selection over /v1/desk/models, shared by the composer, the new-thread dialog and the
// defaults in Settings, plus the thinking levels and access modes the composer's chips offer.
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using PiSharp.Desktop.Services;

namespace PiSharp.Desktop.ViewModels;

/// <summary>A choice with a label and an optional description.</summary>
public sealed record Choice(string Value, string Label, string Description = "");

/// <summary>The choices of the composer's effort and access chips.</summary>
public static class Choices
{
    /// <summary>All canonical reasoning/effort levels across PiSharp built-in models and external harnesses.</summary>
    public static IReadOnlyList<Choice> Thinking { get; } =
    [
        new("off", "Off"),
        new("minimal", "Minimal"),
        new("low", "Low"),
        new("medium", "Medium"),
        new("high", "High"),
        new("xhigh", "Extra high"),
        new("max", "Max"),
    ];

    private static readonly string[] CanonicalOrder = ["off", "minimal", "low", "medium", "high", "xhigh", "max", "ultra"];

    /// <summary>The access modes, as the Workbench approval modes: <c>ask</c>, <c>allowList</c>, <c>auto</c>.</summary>
    public static IReadOnlyList<Choice> Access { get; } =
    [
        new("ask", "Supervised", "Ask before commands and edits outside the allow list"),
        new("allowList", "Auto-edit", "Edits in the workspace run freely, commands ask"),
        new("auto", "Full access", "Nothing asks. The command guard catches common destructive commands, as a guard against accidents rather than a security boundary"),
    ];

    public static Choice ThinkingOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Thinking.First(c => c.Value == "medium");
        var normalized = value.Trim().ToLowerInvariant();
        if (Thinking.FirstOrDefault(choice => choice.Value == normalized) is { } known) return known;
        if (normalized == "none") return new("none", "None");
        return new(normalized, char.ToUpperInvariant(normalized[0]) + normalized[1..]);
    }

    /// <summary>Returns the exact effort choices supported by <paramref name="model"/> (empty when the model has no configurable effort).</summary>
    public static IReadOnlyList<Choice> ThinkingFor(DeskModel? model)
    {
        if (model is null) return Thinking;
        if (model.ThinkingLevels is { } levels)
            return [.. levels.Where(l => !string.IsNullOrWhiteSpace(l)).Select(ThinkingOf)];
        return model.Reasoning ? Thinking : [];
    }

    /// <summary>Clamps <paramref name="level"/> to <paramref name="available"/> following Pi's clampThinkingLevel rule: exact match,
    /// else nearest supported level above, else nearest below, else first available.</summary>
    public static Choice ClampThinking(string? level, IReadOnlyList<Choice> available)
    {
        if (available.Count == 0) return Thinking[0];
        if (level is not null && available.FirstOrDefault(c => string.Equals(c.Value, level, StringComparison.OrdinalIgnoreCase)) is { } exact)
            return exact;
        var requested = -1;
        if (level is not null)
        {
            for (var index = 0; index < CanonicalOrder.Length; index++)
                if (string.Equals(CanonicalOrder[index], level, StringComparison.OrdinalIgnoreCase)) { requested = index; break; }
        }
        if (requested < 0) return available[0];
        for (var index = requested; index < CanonicalOrder.Length; index++)
            if (available.FirstOrDefault(c => string.Equals(c.Value, CanonicalOrder[index], StringComparison.OrdinalIgnoreCase)) is { } above)
                return above;
        for (var index = requested - 1; index >= 0; index--)
            if (available.FirstOrDefault(c => string.Equals(c.Value, CanonicalOrder[index], StringComparison.OrdinalIgnoreCase)) is { } below)
                return below;
        return available[0];
    }

    /// <summary>Clamps <paramref name="current"/> to a level supported by <paramref name="model"/>.</summary>
    public static Choice ClampThinking(DeskModel? model, Choice? current)
    {
        var choices = ThinkingFor(model);
        if (choices.Count == 0) return ThinkingOf("off");
        if (current is not null && choices.FirstOrDefault(c => string.Equals(c.Value, current.Value, StringComparison.OrdinalIgnoreCase)) is { } match)
            return match;
        if (model?.DefaultThinkingLevel is { Length: > 0 } def &&
            choices.FirstOrDefault(c => string.Equals(c.Value, def, StringComparison.OrdinalIgnoreCase)) is { } defaultMatch)
            return defaultMatch;
        return ClampThinking(current?.Value ?? "medium", choices);
    }

    public static Choice AccessOf(string? value) => Access.FirstOrDefault(choice => choice.Value == value) ?? Access[0];
}

/// <summary>Provider, then model.</summary>
public sealed partial class ModelPicker : ObservableObject
{
    private bool loading;

    public ObservableCollection<DeskProvider> Providers { get; } = [];
    public ObservableCollection<DeskModel> Models { get; } = [];
    public ObservableCollection<Choice> ThinkingChoices { get; } = [];

    [ObservableProperty] private DeskProvider? provider;
    [ObservableProperty] private DeskModel? model;

    /// <summary>True when the selected model offers at least two effort/thinking levels.</summary>
    public bool HasThinkingChoices => ThinkingChoices.Count > 1;

    /// <summary>Raised when the person picks another model (not when <see cref="Load"/> sets one).</summary>
    public event Action<ModelRef>? Changed;

    /// <summary>The selection, or null.</summary>
    public ModelRef? Selected => Provider is { } p && Model is { } m ? new ModelRef(p.Id, m.Id) : null;

    /// <summary>"Claude Opus 5.5", or "Choose a model".</summary>
    public string Label => Model is { } m ? (m.Name.Length > 0 ? m.Name : m.Id) : "Choose a model";

    public string? LogoKey => Provider?.EffectiveLogoKey;
    public bool HasProviders => Providers.Count > 0;
    public bool IsExternalHarness => Provider?.IsExternalHarness ?? false;

    /// <summary>"$5 / $25" per million tokens, or empty for free/local/unpriced models.</summary>
    public static string Price(DeskModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return model.InputPrice is { } input && model.OutputPrice is { } output && (input > 0 || output > 0)
            ? $"${input.ToString("0.##", CultureInfo.InvariantCulture)} / ${output.ToString("0.##", CultureInfo.InvariantCulture)}"
            : "";
    }

    /// <summary>Reloads <paramref name="catalog"/> while keeping the current selection when still available.</summary>
    public void Reload(DeskModelCatalog catalog, bool includeExternalHarnesses = true) => Load(catalog, Selected, includeExternalHarnesses);

    /// <summary>Fills the lists with connected providers only (preserving <paramref name="current"/> if it was disconnected) and selects
    /// <paramref name="current"/>, else the catalog's default, else the first connected model.</summary>
    public void Load(DeskModelCatalog catalog, ModelRef? current, bool includeExternalHarnesses = true)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        loading = true;
        try
        {
            Providers.Clear();
            var visible = catalog.Providers
                .Where(p => p.Connected && p.Models.Count > 0 && (includeExternalHarnesses || !p.IsExternalHarness))
                .ToList();
            if (current is not null && !visible.Any(p => p.Id == current.Provider))
            {
                var existing = catalog.Providers.FirstOrDefault(p => p.Id == current.Provider && p.Models.Count > 0 && (includeExternalHarnesses || !p.IsExternalHarness));
                if (existing is not null) visible.Insert(0, existing);
            }
            foreach (var each in visible) Providers.Add(each);

            var want = current ?? catalog.Default;
            var pick = visible.FirstOrDefault(p => p.Id == want?.Provider)
                ?? visible.FirstOrDefault();
            Provider = pick;
            Model = pick?.Models.FirstOrDefault(m => m.Id == want?.ModelId) ?? pick?.Models.FirstOrDefault();
            RefreshThinkingChoices();
        }
        finally { loading = false; }
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(HasProviders));
        OnPropertyChanged(nameof(IsExternalHarness));
        OnPropertyChanged(nameof(HasThinkingChoices));
    }

    /// <summary>Picks a provider and model (a menu item).</summary>
    public void Pick(DeskProvider pickedProvider, DeskModel pickedModel)
    {
        loading = true;
        try { Provider = pickedProvider; }
        finally { loading = false; }
        Model = pickedModel;
    }

    partial void OnProviderChanged(DeskProvider? value)
    {
        Models.Clear();
        foreach (var each in value?.Models ?? []) Models.Add(each);
        if (!loading && (Model is null || !Models.Contains(Model))) Model = Models.FirstOrDefault();
        OnPropertyChanged(nameof(LogoKey));
        OnPropertyChanged(nameof(IsExternalHarness));
    }

    partial void OnModelChanged(DeskModel? value)
    {
        RefreshThinkingChoices();
        OnPropertyChanged(nameof(Label));
        if (!loading && Selected is { } selected) Changed?.Invoke(selected);
    }

    private void RefreshThinkingChoices()
    {
        var next = Choices.ThinkingFor(Model);
        ThinkingChoices.Clear();
        foreach (var choice in next) ThinkingChoices.Add(choice);
        OnPropertyChanged(nameof(HasThinkingChoices));
    }
}
