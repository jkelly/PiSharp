// Pi f9a26365568127461c47a07a37dcb42c140a3ac5 (MIT): packages/durable/src/harness/agent.ts. The stored agent (upstream AgentState) is the
// pi.agent document's JSON object, written with upstream's key order: fields appear in the order they were first set, as a JavaScript
// object's do. Composition uses OrderedDictionary, whose replacement keeps a key's position as a JavaScript Map's does. v1.2.0: the
// modelTools filter (an array, or {remove?, add?}), ToolRegistration.Callers and Deferred, Agent.Callable and Deferred, addTools extending
// modelTools, and settings.documentRetentionMs (area b). Pi v1.5.0 sync (area reports): agentHooks pairs each handler with its extension,
// sectionExtension and toolExtension name the extension whose code a section or tool runs, a wrapper's failure is reported with its
// extension's name, and settings.afterFailedRun (a30c2a81d, 5f312dac4, 91b33cab3). Pi v1.5.0 sync (area deferred-commits, 6c2fd73b0):
// settings.progress.persistWithinMs, the window a deferred progress commit waits at most before it is stored (ProgressPolicy.PersistWithinMs,
// default 1,000 ms; a value that is not a number of milliseconds, 0 or more, is the default). Pi v1.5.0 sync (area restarts, b3a29f111):
// settings.restartLimit (default 5; a number of restarts, 1 or more, rounded down, else the default). Pi v1.5.0 sync (area live-turns,
// f6a9db1d8): AgentState.maxTurns, the tool rounds one run takes at most: configure() stores it after cwd and throws
// ArgumentOutOfRangeException (upstream RangeError) unless it is an integer 1 or more within JavaScript's safe integers, Clear removes it,
// and resolveAgent passes it on (Agent.MaxTurns); task-owned children and forks inherit it with the rest of pi.agent. AgentChange.MaxTurns
// is a long, so upstream's non-integer values (1.5, NaN, Infinity) cannot be given. The file is v1.5.0's now.
using System.Collections.Immutable;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Chord.Delta;

namespace PiSharp.Durable;

/// <summary>The built-in agent document and agent resolution (upstream <c>agent.ts</c>).</summary>
public static class Agents
{
    /// <summary>Upstream <c>DEFAULT_RETRY_POLICY</c>.</summary>
    public static ConversationRetryPolicy DefaultRetryPolicy { get; } = new(true, 3, 2000, 60000);

    /// <summary>Upstream <c>DEFAULT_COMPACTION_POLICY</c>.</summary>
    public static CompactionPolicy DefaultCompactionPolicy { get; } = new(true, 16384, 20000, 32768);

    /// <summary>Upstream <c>DEFAULT_PROGRESS_POLICY</c>.</summary>
    public static ProgressPolicy DefaultProgressPolicy { get; } = new(100, 100, 1_000);

    /// <summary>The reserved section key of the agent's instructions (upstream <c>INSTRUCTIONS_KEY</c>).</summary>
    public const string InstructionsKey = "instructions";

    /// <summary>Default <c>settings.ContextRetentionMs</c>: ten minutes.</summary>
    private const double DefaultContextRetentionMs = 600_000;

    /// <summary>Built-in agent document; rewindable so forks start from the agent at their fork entry (upstream <c>AgentDoc</c>).</summary>
    public static RewindableConversationDocToken AgentDoc { get; } = Documents.DefineRewindableConversationDoc("pi.agent", 1, DocumentFork.AsOf,
        () => JsonObjectValue.Empty, checkpointWhen: (_, _, _) => true);

    /// <summary>Resolves the host settings: every field over its built-in default, object fields merged (upstream
    /// <c>resolveSettings</c>).</summary>
    public static Settings ResolveSettings(HarnessSettings? settings)
    {
        var extensions = settings?.Extensions;
        var retry = settings?.Retry;
        var compaction = settings?.Compaction;
        var progress = settings?.Progress;
        return new Settings
        {
            Extensions = extensions,
            Stream = settings?.Stream ?? new ConversationStreamOptions(),
            Retry = new ConversationRetryPolicy(retry?.Enabled ?? DefaultRetryPolicy.Enabled, retry?.MaxRetries ?? DefaultRetryPolicy.MaxRetries,
                retry?.BaseDelayMs ?? DefaultRetryPolicy.BaseDelayMs, retry?.MaxAgentDelayMs ?? DefaultRetryPolicy.MaxAgentDelayMs),
            Compaction = new CompactionPolicy(compaction?.Enabled ?? DefaultCompactionPolicy.Enabled,
                compaction?.ReserveTokens ?? DefaultCompactionPolicy.ReserveTokens, compaction?.KeepRecentTokens ?? DefaultCompactionPolicy.KeepRecentTokens,
                compaction?.BackgroundTokens ?? DefaultCompactionPolicy.BackgroundTokens) { ModelOverrides = compaction?.ModelOverrides },
            // Field by field, so an unset interval keeps its default.
            Progress = new ProgressPolicy(progress?.PartialIntervalMs ?? DefaultProgressPolicy.PartialIntervalMs,
                progress?.OutputIntervalMs ?? DefaultProgressPolicy.OutputIntervalMs, Session.PersistWithin(progress?.PersistWithinMs)),
            ToolExecution = settings?.ToolExecution ?? ToolExecutionMode.Parallel,
            SteeringMode = settings?.SteeringMode ?? QueueMode.OneAtATime,
            FollowUpMode = settings?.FollowUpMode ?? QueueMode.OneAtATime,
            ContextRetentionMs = settings?.ContextRetentionMs ?? DefaultContextRetentionMs,
            DocumentRetentionMs = Session.DocumentRetention(settings?.DocumentRetentionMs),
            AfterFailedRun = settings?.AfterFailedRun ?? AfterFailedRun.Keep,
            RestartLimit = RestartLimit(settings?.RestartLimit),
        };
    }

    /// <summary>Default <see cref="HarnessSettings.RestartLimit"/> (upstream <c>DEFAULT_RESTART_LIMIT</c>).</summary>
    public const int DefaultRestartLimit = 5;

    /// <summary>A restart limit as given when it is a number of restarts, 1 or more, rounded down (<see cref="double.PositiveInfinity"/>: no
    /// task ends for restarts); else the default (upstream <c>restartLimit</c>).</summary>
    private static double RestartLimit(double? limit) => limit is >= 1 and var given ? Math.Floor(given) : DefaultRestartLimit;

    /// <summary>Applies one change to <c>pi.agent</c>: a given field replaces the stored one, a clear removes it, an absent field changes
    /// nothing (upstream <c>configure</c>).</summary>
    public static async Task ConfigureAsync(ITx tx, ConversationId conversationId, AgentChange change)
    {
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentNullException.ThrowIfNull(change);
        var state = await tx.DocAsync(AgentDoc, conversationId).ConfigureAwait(false);
        ApplyChange(state, change);
    }

    /// <summary>
    /// <c>addTools</c> of a tool round, applied to <c>tools</c> and <c>modelTools</c>, so the next request offers the tools (upstream
    /// <c>addTools</c>): an array gets each name it lacks appended, and <c>{remove}</c> loses the names. An unset <c>tools</c> already
    /// enables every tool, so nothing is written for it. An unset or object <c>modelTools</c> also gets each name appended to its <c>add</c>,
    /// which loads deferred tools and has no effect for others. By name, without the registry: a tool that is not registered now is offered
    /// once it is again.
    /// </summary>
    public static async Task AddToolsAsync(ITx tx, ConversationId conversationId, IReadOnlyList<string> added)
    {
        var state = await tx.DocAsync(AgentDoc, conversationId).ConfigureAwait(false);
        var tools = state.Get("tools");
        if (tools is JsonArrayValue)
        {
            var list = state.GetArray("tools");
            foreach (var name in added)
                if (!Enumerable.Range(0, list.Count).Any(index => list.Get(index) is JsonStringValue item && item.Value == name)) list.Add(name);
        }
        else if (tools is JsonObjectValue filter && filter.TryGetValue("remove", out var removeValue) && removeValue is JsonArrayValue remove)
        {
            if (remove.Any(name => name is JsonStringValue text && added.Contains(text.Value)))
            {
                var kept = remove.Where(name => name is not JsonStringValue text || !added.Contains(text.Value));
                state.Set("tools", JsonValue.Object([KeyValuePair.Create("remove", (JsonValue)JsonValue.Array(kept))]));
            }
        }
        var modelTools = state.Get("modelTools");
        if (modelTools is JsonArrayValue)
        {
            var list = state.GetArray("modelTools");
            foreach (var name in added)
                if (!Enumerable.Range(0, list.Count).Any(index => list.Get(index) is JsonStringValue item && item.Value == name)) list.Add(name);
            return;
        }
        // Assigned whole; a document write of an equal value records no change.
        var edit = modelTools as JsonObjectValue;
        var removed = Strings(Field(edit, "remove") as JsonArrayValue).Where(name => !added.Contains(name)).ToList();
        var add = Strings(Field(edit, "add") as JsonArrayValue).ToList();
        foreach (var name in added) if (!add.Contains(name)) add.Add(name);
        var next = removed.Count == 0
            ? JsonValue.Object([KeyValuePair.Create("add", (JsonValue)Names(add))])
            : JsonValue.Object([KeyValuePair.Create("remove", (JsonValue)Names(removed)), KeyValuePair.Create("add", (JsonValue)Names(add))]);
        if (modelTools is null || !JsonValue.DeepEquals(modelTools, next)) state.Set("modelTools", next);
    }

    private static void ApplyChange(DraftObject state, AgentChange change)
    {
        void Set<T>(string key, Patch<T>? patch, Func<T, JsonValue> write) where T : notnull
        {
            if (patch is not { } given) return;
            if (given.IsClear) state.Delete(key);
            else state.Set(key, write(given.Value));
        }
        Set("model", change.Model, model => model.ToJson());
        Set("thinkingLevel", change.ThinkingLevel, level => level);
        Set("extensions", change.Extensions, selection => selection.Exactly is { } exactly
            ? Names(exactly.Select(extension => extension.Name))
            : JsonValue.Object(Fields(("add", selection.Add?.Select(extension => extension.Name)), ("remove", selection.Remove?.Select(extension => extension.Name)))));
        Set("tools", change.Tools, selection => selection.Exactly is { } exactly
            ? Names(exactly.Select(tool => tool.Name))
            : JsonValue.Object(Fields(("remove", selection.Remove!.Value.Select(tool => tool.Name)))));
        Set("modelTools", change.ModelTools, selection => selection.Exactly is { } exactly
            ? Names(exactly.Select(tool => tool.Name))
            : JsonValue.Object(Fields(("remove", selection.Remove?.Select(tool => tool.Name)), ("add", selection.Add?.Select(tool => tool.Name)))));
        Set("instructions", change.Instructions, text => text);
        Set("cwd", change.Cwd, text => text);
        if (change.MaxTurns is { IsClear: false } limit && limit.Value is var maxTurns && !(maxTurns >= 1 && maxTurns <= MaxSafeInteger))
            throw new ArgumentOutOfRangeException(nameof(change), maxTurns,
                $"maxTurns must be an integer 1 or more, got {maxTurns.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        Set("maxTurns", change.MaxTurns, turns => JsonValue.Number(turns));
        Set("compaction", change.Compaction, CompactionJson);
        Set("serviceTier", change.ServiceTier, text => text);
    }

    private static JsonObjectValue CompactionFields(bool? enabled, double? reserve, double? keep, double? background)
    {
        foreach (var (name, value) in new[] { ("reserveTokens", reserve), ("keepRecentTokens", keep), ("backgroundTokens", background) })
            if (value is { } count && (!double.IsFinite(count) || count < 0 || count > MaxSafeInteger || Math.Floor(count) != count))
                throw new ArgumentOutOfRangeException(nameof(value), count, $"compaction.{name} must be an integer 0 or more");
        return new Internal.RecordJson.Writer().Add("enabled", enabled is { } flag ? JsonValue.Boolean(flag) : null).Number("reserveTokens", reserve)
            .Number("keepRecentTokens", keep).Number("backgroundTokens", background).Build();
    }

    private static JsonObjectValue CompactionJson(CompactionSettings settings)
    {
        var fields = CompactionFields(settings.Enabled, settings.ReserveTokens, settings.KeepRecentTokens, settings.BackgroundTokens);
        return settings.ModelOverrides is not { } overrides ? fields : fields.SetItem("modelOverrides", JsonValue.Object(overrides.Select(pair =>
            KeyValuePair.Create(pair.Key, (JsonValue)CompactionFields(pair.Value.Enabled, pair.Value.ReserveTokens,
                pair.Value.KeepRecentTokens, pair.Value.BackgroundTokens)))));
    }

    private static CompactionSettings? ReadCompaction(JsonValue? value)
    {
        if (value is not JsonObjectValue data) return null;
        double? Number(JsonObjectValue source, string key) => Field(source, key) is JsonNumberValue number ? number.Value : null;
        bool? Enabled(JsonObjectValue source) => Field(source, "enabled") is JsonBooleanValue flag ? flag.Value : null;
        return new CompactionSettings
        {
            Enabled = Enabled(data), ReserveTokens = Number(data, "reserveTokens"), KeepRecentTokens = Number(data, "keepRecentTokens"),
            BackgroundTokens = Number(data, "backgroundTokens"),
            ModelOverrides = Field(data, "modelOverrides") is JsonObjectValue overrides ? overrides.ToDictionary(pair => pair.Key, pair =>
            {
                var entry = (JsonObjectValue)pair.Value;
                return new CompactionOverride { Enabled = Enabled(entry), ReserveTokens = Number(entry, "reserveTokens"),
                    KeepRecentTokens = Number(entry, "keepRecentTokens"), BackgroundTokens = Number(entry, "backgroundTokens") };
            }, StringComparer.Ordinal) : null,
        };
    }

    /// <summary>JavaScript's <c>Number.MAX_SAFE_INTEGER</c>: <c>Number.isSafeInteger</c> bounds a turn limit.</summary>
    private const long MaxSafeInteger = 9_007_199_254_740_991;

    private static JsonArrayValue Names(IEnumerable<string> names) => JsonValue.Array(names.Select(name => (JsonValue)name));

    private static IEnumerable<KeyValuePair<string, JsonValue>> Fields(params (string Key, IEnumerable<string>? Names)[] fields) =>
        fields.Where(field => field.Names is not null).Select(field => KeyValuePair.Create(field.Key, (JsonValue)Names(field.Names!)));

    /// <summary>
    /// Built-in part of every Harness commit that creates or forks a conversation, for <c>pi.agent</c> (upstream <c>createAgent</c>): a fork
    /// keeps its <c>asOf</c> copy; a new task-owned conversation copies the stored agent of its owner task's conversation; a new ownerless one
    /// starts empty.
    /// </summary>
    public static async Task CreateAgentAsync(ITx tx, ConversationRecord conversation)
    {
        if (conversation.Parent is not null) return;
        var agent = await tx.DocAsync(AgentDoc, conversation.Id).ConfigureAwait(false);
        if (conversation.Owner is null) return;
        var owner = await tx.DocAsync(AgentDoc, conversation.Owner.ConversationId).ConfigureAwait(false);
        foreach (var (key, value) in (JsonObjectValue)owner.ToValue()) agent.Set(key, value);
    }

    /// <summary>Handlers of the selected extensions' hooks for a task name, each with its extension's name, in extension order (upstream
    /// <c>agentHooks</c>).</summary>
    public static IReadOnlyList<(string Extension, object Handlers)> AgentHooks(Agent agent, string taskName) =>
        AgentHooks((agent ?? throw new ArgumentNullException(nameof(agent))).Extensions, taskName);

    /// <summary>Handlers of extensions' hooks for a task name, each with its extension's name, in extension order.</summary>
    internal static IReadOnlyList<(string Extension, object Handlers)> AgentHooks(IEnumerable<Extension> extensions, string taskName)
    {
        ArgumentNullException.ThrowIfNull(extensions);
        var handlers = new List<(string Extension, object Handlers)>();
        foreach (var extension in extensions)
            foreach (var hook in extension.Hooks ?? [])
                if (hook.Task == taskName) handlers.Add((extension.Name, hook.Handlers));
        return handlers;
    }

    internal static IReadOnlyList<Extension> Select(JsonValue? stored, IRegistrySnapshot snapshot, Settings settings) =>
        SelectExtensions(stored, snapshot, settings);

    /// <summary>The extension whose code a section of <paramref name="agent"/> runs: the last selected one that provides or wraps it
    /// (upstream <c>sectionExtension</c>).</summary>
    public static string? SectionExtension(Agent agent, string key)
    {
        ArgumentNullException.ThrowIfNull(agent);
        string? found = null;
        foreach (var extension in agent.Extensions)
        {
            var provides = extension.Sections?.Any(section => section.Key == key) == true;
            var wraps = extension.Wraps?.Any(wrap => wrap is SectionWrap section && section.Section == key) == true;
            if (provides || wraps) found = extension.Name;
        }
        return found;
    }

    /// <summary>The extension whose code a tool of <paramref name="agent"/> runs: the last selected one that provides or wraps it (upstream
    /// <c>toolExtension</c>).</summary>
    public static string? ToolExtension(Agent agent, string name)
    {
        ArgumentNullException.ThrowIfNull(agent);
        string? found = null;
        foreach (var extension in agent.Extensions)
        {
            var provides = extension.Tools?.Any(tool => tool.Name == name) == true;
            var wraps = extension.Wraps?.Any(wrap => wrap is ToolWrap tool && tool.Tool == name) == true;
            if (provides || wraps) found = extension.Name;
        }
        return found;
    }

    /// <summary>
    /// Resolves an agent from its stored state (null: every field unset), a registry snapshot and resolved settings (upstream
    /// <c>resolveAgent</c>). A wrapper that throws or renames drops its target and is reported to <paramref name="report"/> with the name of
    /// the wrapper's extension; a wrapper without a target does nothing.
    /// </summary>
    public static Agent ResolveAgent(JsonObjectValue? state, IRegistrySnapshot snapshot, Settings settings, Action<Exception, string> report)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(report);
        var extensions = SelectExtensions(Field(state, "extensions"), snapshot, settings);

        var composed = new OrderedDictionary<string, ToolRegistration>(StringComparer.Ordinal);
        foreach (var extension in extensions) foreach (var tool in extension.Tools ?? []) composed[tool.Name] = tool;
        var sections = new OrderedDictionary<string, PromptSection>(StringComparer.Ordinal);
        foreach (var extension in extensions) foreach (var section in extension.Sections ?? []) sections[section.Key] = section;
        foreach (var extension in extensions)
        {
            foreach (var wrap in extension.Wraps ?? [])
            {
                void WrapReport(Exception error) => report(error, extension.Name);
                // Pi v1.6.0: the wrapped base records the parks it returns, so a composite's own park is told apart (Parks.WrapComposite).
                if (wrap is ToolWrap tool)
                    ApplyWrap(composed, tool.Tool, item => Parks.WrapComposite(item, tool.Apply), item => item.Name, WrapReport);
                else if (wrap is SectionWrap section) ApplyWrap(sections, section.Section, section.Apply, item => item.Key, WrapReport);
            }
        }

        var enabled = FilterTools([.. composed.Values], Field(state, "tools"));
        Func<ToolRegistration, bool> CallableBy(ToolCaller caller) => tool => tool.Callers is not { } callers || callers.Contains(caller);
        var modelCallable = enabled.Where(CallableBy(ToolCaller.Model)).ToList();
        var tools = OfferedTools(modelCallable, Field(state, "modelTools"));
        var offered = new HashSet<ToolRegistration>(tools, ReferenceEqualityComparer.Instance);
        var deferred = modelCallable.Where(tool => tool.Deferred && !offered.Contains(tool)).ToList();
        var callable = enabled.Where(CallableBy(ToolCaller.Tools)).ToList();

        var instructions = (Field(state, "instructions") as JsonStringValue)?.Value;
        var agentSections = sections.Values.ToList();
        if (instructions is not null)
            agentSections.Add(new PromptSection { Key = InstructionsKey, Render = (_, _) => ValueTask.FromResult<string?>(instructions) });

        return new Agent
        {
            Model = ModelRef.FromJson(Field(state, "model")),
            ThinkingLevel = (Field(state, "thinkingLevel") as JsonStringValue)?.Value ?? "off",
            Extensions = [.. extensions],
            Tools = [.. tools],
            Callable = [.. callable],
            Deferred = [.. deferred],
            Sections = [.. agentSections],
            Instructions = instructions,
            Cwd = (Field(state, "cwd") as JsonStringValue)?.Value,
            MaxTurns = Field(state, "maxTurns") is JsonNumberValue maxTurns ? (long)maxTurns.Value : null,
            ServiceTier = (Field(state, "serviceTier") as JsonStringValue)?.Value,
            Compaction = ReadCompaction(Field(state, "compaction")),
        };
    }

    /// <summary>The tools offered to the model, as <c>AgentState.modelTools</c> describes (upstream <c>offeredTools</c>).</summary>
    private static List<ToolRegistration> OfferedTools(List<ToolRegistration> tools, JsonValue? filter)
    {
        if (filter is JsonArrayValue) return FilterTools(tools, filter);
        var edit = filter as JsonObjectValue;
        var removed = Strings(Field(edit, "remove") as JsonArrayValue).ToHashSet(StringComparer.Ordinal);
        var kept = tools.Where(tool => !tool.Deferred && !removed.Contains(tool.Name));
        // Loaded deferred tools follow in load order, so loading one appends to the declared tools.
        var byName = new Dictionary<string, ToolRegistration>(StringComparer.Ordinal);
        foreach (var tool in tools) byName[tool.Name] = tool;
        var loaded = Strings(Field(edit, "add") as JsonArrayValue).Distinct(StringComparer.Ordinal)
            .SelectMany(name => byName.TryGetValue(name, out var tool) && tool.Deferred && !removed.Contains(name) ? [tool] : Array.Empty<ToolRegistration>());
        return [.. kept, .. loaded];
    }

    /// <summary><paramref name="tools"/> through a stored filter: an array selects exactly its names, in its order; <c>{remove}</c> drops
    /// names (upstream <c>filterTools</c>).</summary>
    private static List<ToolRegistration> FilterTools(List<ToolRegistration> tools, JsonValue? filter)
    {
        if (filter is null) return tools;
        if (filter is JsonArrayValue names)
        {
            var byName = new Dictionary<string, ToolRegistration>(StringComparer.Ordinal);
            foreach (var tool in tools) byName[tool.Name] = tool;
            return [.. Strings(names).Distinct(StringComparer.Ordinal).SelectMany(name =>
                byName.TryGetValue(name, out var tool) ? [tool] : Array.Empty<ToolRegistration>())];
        }
        var removed = Strings(Field(filter as JsonObjectValue, "remove") as JsonArrayValue).ToHashSet(StringComparer.Ordinal);
        return [.. tools.Where(tool => !removed.Contains(tool.Name))];
    }

    /// <summary>Selected installed extensions: the stored array, or the default selection edited by <c>{add, remove}</c>.</summary>
    private static List<Extension> SelectExtensions(JsonValue? stored, IRegistrySnapshot snapshot, Settings settings)
    {
        List<string> selected;
        if (stored is JsonArrayValue array) selected = [.. Strings(array)];
        else
        {
            var defaults = settings.Extensions?.Select(extension => extension.Name) ?? snapshot.Installed().Select(extension => extension.Name);
            var edit = stored as JsonObjectValue;
            var removed = Strings(Field(edit, "remove") as JsonArrayValue).ToHashSet(StringComparer.Ordinal);
            selected = [.. defaults.Concat(Strings(Field(edit, "add") as JsonArrayValue)).Where(name => !removed.Contains(name))];
        }
        var extensions = new List<Extension>();
        foreach (var name in selected.Distinct(StringComparer.Ordinal))
            if (snapshot.GetExtension(name) is { } extension) extensions.Add(extension);
        return extensions;
    }

    private static void ApplyWrap<T>(OrderedDictionary<string, T> items, string target, Func<T, T> wrap, Func<T, string> nameOf,
        Action<Exception> report)
    {
        if (!items.TryGetValue(target, out var item)) return;
        try
        {
            var wrapped = wrap(item);
            if (nameOf(wrapped) != target) throw new InvalidOperationException($"Wrapper renamed {target} to {nameOf(wrapped)}");
            items[target] = wrapped;
        }
        catch (Exception error)
        {
            items.Remove(target);
            report(error);
        }
    }

    private static JsonValue? Field(JsonObjectValue? value, string key) => value is not null && value.TryGetValue(key, out var field) ? field : null;

    private static IEnumerable<string> Strings(JsonArrayValue? array) =>
        array is null ? [] : array.OfType<JsonStringValue>().Select(item => item.Value);
}
