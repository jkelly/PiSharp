// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): packages/coding-agent/src/extensions/llama/model-kind.ts.
using System.Collections.Immutable;

namespace PiSharp.Cli.Llama;

/// <summary>Where a router model comes from. A cache entry from a repository a preset loads is a second entry for the preset's
/// files: the same model without the preset's settings, or its draft model.</summary>
internal enum LlamaModelKindType { Preset, ModelsDir, Cache, PresetRepo, PresetDraft, Unknown }

internal readonly record struct LlamaModelKind(LlamaModelKindType Type, string? Preset = null);

/// <summary>A catalog entry with its kind.</summary>
internal sealed record LlamaCatalogEntry(LlamaModelInfo Model, LlamaModelKind Kind);

internal static class LlamaModelKindHelper
{
    private sealed record PresetRepo(string Preset, string Repo);

    /// <summary>Each catalog entry with its kind, in catalog order.</summary>
    internal static List<LlamaCatalogEntry> Classify(IReadOnlyList<LlamaModelInfo> catalog)
    {
        var repos = PresetRepos(catalog, "--hf-repo");
        var drafts = PresetRepos(catalog, "--hf-repo-draft");
        return [.. catalog.Select(model => new LlamaCatalogEntry(model, KindOf(model, repos, drafts)))];
    }

    private static List<PresetRepo> PresetRepos(IReadOnlyList<LlamaModelInfo> catalog, string flag)
    {
        var repos = new List<PresetRepo>();
        foreach (var model in catalog)
        {
            if (model.Source != "preset") continue;
            var args = model.Args;
            for (var index = 0; index < args.Length - 1; index++)
                if (args[index] == flag) repos.Add(new(model.Id, args[index + 1].ToLowerInvariant()));
        }
        return repos;
    }

    private static LlamaModelKind KindOf(LlamaModelInfo model, List<PresetRepo> repos, List<PresetRepo> drafts) => model.Source switch
    {
        "preset" => new(LlamaModelKindType.Preset),
        "models_dir" => new(LlamaModelKindType.ModelsDir),
        "cache" => repos.FirstOrDefault(entry => CacheEntryOf(model.Id, entry.Repo)) is { } repo
            ? new(LlamaModelKindType.PresetRepo, repo.Preset)
            : drafts.FirstOrDefault(entry => CacheEntryOf(model.Id, entry.Repo)) is { } draft
                ? new(LlamaModelKindType.PresetDraft, draft.Preset)
                : new(LlamaModelKindType.Cache),
        _ => new(LlamaModelKindType.Unknown)
    };

    private static bool CacheEntryOf(string id, string repo)
    {
        var lower = id.ToLowerInvariant();
        return repo.Contains(':', StringComparison.Ordinal) ? lower == repo : lower.StartsWith($"{repo}:", StringComparison.Ordinal);
    }

    /// <summary><c>Model.rank</c>: presets and own model files first, then cache entries, then the preset's second entries.</summary>
    internal static int Rank(LlamaModelKind kind) => kind.Type switch
    {
        LlamaModelKindType.Preset or LlamaModelKindType.ModelsDir or LlamaModelKindType.Unknown => 0,
        LlamaModelKindType.Cache => 1,
        LlamaModelKindType.PresetRepo => 2,
        LlamaModelKindType.PresetDraft => 3,
        _ => 0
    };

    /// <summary><c>Model.label</c>: the kind in a few words, naming the preset for its second entries.</summary>
    internal static string? Label(LlamaModelKind kind) => kind.Type switch
    {
        LlamaModelKindType.Preset => "preset",
        LlamaModelKindType.ModelsDir => "models-dir",
        LlamaModelKindType.Cache => "hf cache",
        LlamaModelKindType.PresetRepo => $"hf cache · same repo as {kind.Preset}",
        LlamaModelKindType.PresetDraft => $"hf cache · draft for {kind.Preset}",
        _ => null
    };

    /// <summary>Order of <c>/model</c> and <c>/llama</c>: loaded models first, then by rank, then by ID.</summary>
    internal static int CompareEntries(LlamaCatalogEntry left, LlamaCatalogEntry right)
    {
        var loaded = (IsLoaded(right.Model) ? 1 : 0) - (IsLoaded(left.Model) ? 1 : 0);
        if (loaded != 0) return loaded;
        var rank = Rank(left.Kind) - Rank(right.Kind);
        if (rank != 0) return rank;
        return string.Compare(left.Model.Id, right.Model.Id, StringComparison.InvariantCulture);
    }

    /// <summary>Loaded or sleeping (llama.cpp's idle state, which the next request wakes from).</summary>
    internal static bool IsLoaded(LlamaModelInfo model) => model.Status is "loaded" or "sleeping";
}
