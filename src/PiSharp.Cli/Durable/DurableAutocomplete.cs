// PiSharp-only: the durable TUI editor's autocomplete, as pi's interactive mode sets it up (interactive-mode.ts
// createBaseAutocompleteProvider): pi-tui's CombinedAutocompleteProvider over the slash commands the durable TUI handles ('/') and the
// session's directory ('@' and Tab path completion). /model completes provider/model from the runtime's models, with interactive mode's
// fuzzy match and search text.
using PiSharp.Cli.Interactive.Mode;
using PiSharp.Tui.Pi;

namespace PiSharp.Cli.Durable;

internal static class DurableAutocomplete
{
    /// <summary>The slash commands DurableTui's submit handler takes, in the popup's order.</summary>
    internal static IReadOnlyList<SlashCommand> Commands(Func<DurableView> current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return
        [
            new SlashCommand("model", "Select model (opens selector UI)", "[provider/model]", prefix => Task.FromResult(ModelCompletions(current(), prefix))),
            new SlashCommand("agents", "Switch the shown conversation"),
            new SlashCommand("tasks", "Show or hide the task panel"),
            new SlashCommand("tier", "Show or set the service tier (none clears it)", "[tier|none]"),
            new SlashCommand("plan", "Toggle plan mode, or enter it and submit a prompt", "[prompt]"),
            new SlashCommand("compact", "Compact the conversation", "[instructions]"),
            new SlashCommand("signal", "Deliver a signal to a task", "<taskId> <signal> <key> [json]"),
        ];
    }

    /// <summary>The editor's provider: the durable slash commands, and paths under <paramref name="cwd"/> (fuzzy search with fd when
    /// <paramref name="fdPath"/> is set).</summary>
    internal static IAutocompleteProvider Create(string cwd, Func<DurableView> current, string? fdPath) =>
        new CombinedAutocompleteProvider(Commands(current), cwd, fdPath);

    private static List<AutocompleteItem>? ModelCompletions(DurableView view, string prefix)
    {
        var items = view.Models.Select(model => new ModelSearchItem(model.ModelId, model.Provider, model.Name)).ToList();
        if (items.Count == 0) return null;
        var filtered = Fuzzy.Filter(items, prefix, ModelSearch.GetModelSearchText);
        return filtered.Count == 0 ? null : [.. filtered.Select(item => new AutocompleteItem($"{item.Provider}/{item.Id}", item.Id, item.Provider))];
    }
}
