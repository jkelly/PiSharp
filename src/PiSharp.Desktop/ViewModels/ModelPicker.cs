// Decision 0019 (PiSharp Desktop): provider → model selection over /v1/desk/models, shared by the composer, the new-thread dialog and the
// defaults in Settings, plus the thinking levels and access modes the composer's chips offer.
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using PiSharp.Desktop.Services;

namespace PiSharp.Desktop.ViewModels;

/// <summary>A choice with a label and an optional description.</summary>
public sealed record Choice(string Value, string Label, string Description = "");

/// <summary>The fixed choices of the composer's chips.</summary>
public static class Choices
{
    public static IReadOnlyList<Choice> Thinking { get; } =
    [
        new("off", "Off"), new("low", "Low"), new("medium", "Medium"), new("high", "High"),
    ];

    /// <summary>The access modes, as the Workbench approval modes: <c>ask</c>, <c>allowList</c>, <c>auto</c>.</summary>
    public static IReadOnlyList<Choice> Access { get; } =
    [
        new("ask", "Supervised", "Ask before commands and edits outside the allow list"),
        new("allowList", "Auto-edit", "Edits in the workspace run freely, commands ask"),
        new("auto", "Full access", "Nothing asks. The command guard still blocks destructive commands"),
    ];

    public static Choice ThinkingOf(string? value) => Thinking.FirstOrDefault(choice => choice.Value == value) ?? Thinking[2];

    public static Choice AccessOf(string? value) => Access.FirstOrDefault(choice => choice.Value == value) ?? Access[0];
}

/// <summary>Provider, then model.</summary>
public sealed partial class ModelPicker : ObservableObject
{
    private bool loading;

    public ObservableCollection<DeskProvider> Providers { get; } = [];
    public ObservableCollection<DeskModel> Models { get; } = [];

    [ObservableProperty] private DeskProvider? provider;
    [ObservableProperty] private DeskModel? model;

    /// <summary>Raised when the person picks another model (not when <see cref="Load"/> sets one).</summary>
    public event Action<ModelRef>? Changed;

    /// <summary>The selection, or null.</summary>
    public ModelRef? Selected => Provider is { } p && Model is { } m ? new ModelRef(p.Id, m.Id) : null;

    /// <summary>"Claude Opus 5.5", or "Choose a model".</summary>
    public string Label => Model is { } m ? (m.Name.Length > 0 ? m.Name : m.Id) : "Choose a model";

    public string? LogoKey => Provider?.LogoKey ?? Provider?.Id;

    /// <summary>"$5 / $25" per million tokens, or empty.</summary>
    public static string Price(DeskModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return model.InputPrice is { } input && model.OutputPrice is { } output
            ? $"${input.ToString("0.##", CultureInfo.InvariantCulture)} / ${output.ToString("0.##", CultureInfo.InvariantCulture)}"
            : "";
    }

    /// <summary>Fills the lists and selects <paramref name="current"/>, else the catalog's default, else the first connected model.</summary>
    public void Load(DeskModelCatalog catalog, ModelRef? current)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        loading = true;
        try
        {
            Providers.Clear();
            foreach (var each in catalog.Providers) Providers.Add(each);
            var want = current ?? catalog.Default;
            var pick = catalog.Providers.FirstOrDefault(p => p.Id == want?.Provider)
                ?? catalog.Providers.FirstOrDefault(p => p.Connected && p.Models.Count > 0)
                ?? catalog.Providers.FirstOrDefault();
            Provider = pick;
            Model = pick?.Models.FirstOrDefault(m => m.Id == want?.ModelId) ?? pick?.Models.FirstOrDefault();
        }
        finally { loading = false; }
        OnPropertyChanged(nameof(Label));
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
    }

    partial void OnModelChanged(DeskModel? value)
    {
        OnPropertyChanged(nameof(Label));
        if (!loading && Selected is { } selected) Changed?.Invoke(selected);
    }
}
