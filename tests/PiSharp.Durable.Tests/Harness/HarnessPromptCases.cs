// Pi f9a26365568127461c47a07a37dcb42c140a3ac5 (MIT): packages/durable/test/harness-prompt.test.ts (describes "system prompt preparation" and
// "tool loadout preparation"). Verbatim apart from the adaptations in HarnessSupport.cs, and these:
// - Backends. Upstream runs these on MemoryStorage. harness.prompt.* does the same; harness.prompt.jsonl.* and harness.prompt.sqlite.* rerun
//   the cases that plan against a stored conversation on a fresh JSONL directory and a fresh SQLite file. The three cases that use no
//   storage run once. Each case closes its Harness at the end.
// - Section maps are ordered (key, text) pairs: `[...map]` and `Object.entries(desired)` compare as sequences of pairs.
// - pi-schema's `obj({})` is its JSON Schema `{"type":"object","properties":{},"additionalProperties":false}`.
using PiSharp.Durable;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Internal.PiAi;
using PiSharp.Durable.Sqlite;
using PiSharp.Durable.Storage;
using PiSharp.Durable.Storage.Jsonl;
using static HarnessTests;
using static Program;
using static SessionTests;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> HarnessPromptCases() =>
    [
        .. PromptTests.StorageFreeCases("harness.prompt."),
        .. PromptTests.StorageCases("harness.prompt.", () => new MemoryStorage()),
        .. PromptTests.StorageCases("harness.prompt.jsonl.",
            () => JsonlStorage.OpenAsync(Temp("prompt-jsonl"), DurableContext.Background).GetAwaiter().GetResult()),
        .. PromptTests.StorageCases("harness.prompt.sqlite.",
            () => SqliteStorage.OpenAsync(Path.Combine(Temp("prompt-sqlite"), "session.sqlite")).GetAwaiter().GetResult()),
    ];
}

/// <summary>The harness.prompt.* cases (upstream harness-prompt.test.ts).</summary>
internal static class PromptTests
{
    private static readonly DurableContext Context = DurableContext.Background;

    private static readonly PromptInput Input = new()
    {
        ConversationId = new ConversationId(1),
        Agent = new Agent { ThinkingLevel = "off", Extensions = [], Tools = [], Callable = [], Deferred = [], Sections = [] },
        Env = null,
        Shown = new Dictionary<string, string>(),
        Read = NullReader.Instance,
    };

    private static KeyValuePair<string, string> Pair(string key, string value) => KeyValuePair.Create(key, value);

    private static string PairsText(IEnumerable<KeyValuePair<string, string>> pairs) => string.Join(", ", pairs.Select(pair => $"[{pair.Key}, {pair.Value}]"));

    private static void SamePairs(IEnumerable<KeyValuePair<string, string>> expected, IEnumerable<KeyValuePair<string, string>> actual, string what) =>
        Check(expected.SequenceEqual(actual), $"{what}: expected {PairsText(expected)}, actual {PairsText(actual)}");

    /// <summary>The sections the model has now, in the order it has them: the conversation's system messages replayed.</summary>
    private static async Task<string[]> ShownOrder(IConversation conversation) =>
        [.. HarnessPrompt.ReplaySections((await conversation.ContextAsync(Context)).Messages).Select(pair => pair.Key)];

    /// <summary>Whether planning against <paramref name="view"/> writes a baseline: a head marker with no <c>pi.system</c> entry after it.</summary>
    private static bool Rebaselines(ContextView view) =>
        view.Head is { } head && !view.Entries.Any(entry => entry.Kind == "pi.system" && entry.Id.Value > head.Id.Value);

    /// <summary>Plans against <paramref name="conversation"/>'s context and appends the entry, if any.</summary>
    private static async Task<(ContextView View, TypedEntryDraft? Draft)> PlanAndAppend(
        IConversation conversation, KeyValuePair<string, string>[] desired, IReadOnlyList<JsonObjectValue> tools)
    {
        var view = await conversation.ContextAsync(Context);
        var draft = HarnessPrompt.PlanSystemEntry(view, desired, tools, 7);
        if (draft is not null)
            await conversation.CommitAsync(tx => tx.AppendEntryAsync(Entries.SystemEntry, conversation.Id, draft), Context);
        return (view, draft);
    }

    /// <summary>
    /// Plans against the current context, appends the plan, and checks that replay then yields <paramref name="desired"/>'s values:
    /// after a head cut in <paramref name="desired"/>'s order, otherwise with the sections shown before keeping their places and the new ones
    /// after them (upstream <c>apply</c>). Returns the planned entry as a list (none or one).
    /// </summary>
    private static async Task<JsonArrayValue> Apply(IConversation conversation, params KeyValuePair<string, string>[] desired)
    {
        var (view, draft) = await PlanAndAppend(conversation, desired, Array.Empty<JsonObjectValue>());
        var replayed = HarnessPrompt.ReplaySections((await conversation.ContextAsync(Context)).Messages);
        Equal(desired.Length, replayed.Count, "replayed section count");
        foreach (var pair in desired) Equal(pair.Value, replayed.First(item => item.Key == pair.Key).Value, $"replayed section {pair.Key}");
        var replayedKeys = replayed.Select(item => item.Key).ToArray();
        if (Rebaselines(view))
            Seq(desired.Select(item => item.Key), replayedKeys, "replayed sections order");
        else
        {
            var desiredSet = desired.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
            var kept = HarnessPrompt.ReplaySections(view.Messages).Select(item => item.Key).Where(desiredSet.Contains).ToArray();
            Seq(kept, replayedKeys.Take(kept.Length), "kept sections keep their places");
        }
        if (draft is null) return JsonValue.Array();
        var message = (JsonObjectValue)draft.Model![0];
        ChatTests.MatchJson("""{"role":"system","content":"","timestamp":7}""", message, "planned message");
        var sections = message["sections"];
        if (draft.Edits is not { } edits) return JsonValue.Array(Obj(("sections", sections)));
        foreach (var edit in edits) Equal(ContextEditAction.Omit, edit.Action, "edit action");
        return JsonValue.Array(Obj(("sections", sections), ("omit", JsonValue.Array(edits.Select(edit => (JsonValue)edit.Target.ToJson())))));
    }

    private static async Task<(IHarness Harness, IConversation Root)> Root(Func<IStorage> fresh)
    {
        var (harness, _) = await OpenHarness(fresh());
        return (harness, await harness.RootAsync(Context));
    }

    private static async Task<EntryId> LastSystemId(IConversation conversation)
    {
        var page = await conversation.EntriesAsync(new EntryQueryBounds(), 100, null, Context);
        return page.Items.First(entry => entry.Kind == "pi.system").Id;
    }

    private static Task<EntryId> Marker(IConversation conversation, EntryHead head) =>
        conversation.CommitAsync(async tx => (await tx.AppendEntryAsync(conversation.Id,
            new EntryDraft { Kind = "summary", Head = head, Model = JsonValue.Array(User("summary")) })).Id, Context);

    private static PromptSection Section(string key, PromptRender render, bool? tag = null) => new() { Key = key, Render = render, Tag = tag };

    private static ValueTask<string?> Text(string? text) => ValueTask.FromResult(text);

    /// <summary>A pi-ai tool declaration (upstream <c>declaration</c>).</summary>
    private static JsonObjectValue Declaration(string name, string? description = null) =>
        Obj(("name", name), ("description", description ?? name), ("parameters", O("""{"type":"object","properties":{},"additionalProperties":false}""")));

    /// <summary>The tools the model is offered now, by name, in the order it has them.</summary>
    private static async Task<string[]> OfferedOrder(IConversation conversation) =>
        [.. PiAiTranscript.GetCurrentTools((await conversation.ContextAsync(Context)).Messages).Select(tool => ((JsonStringValue)tool["name"]).Value)];

    /// <summary>Plans tools only, appends the plan, checks that replay offers <paramref name="tools"/>' declarations, and returns the planned
    /// entry's changes as a list (none or one) (upstream <c>applyTools</c>).</summary>
    private static async Task<JsonArrayValue> ApplyTools(IConversation conversation, IReadOnlyList<JsonObjectValue> tools,
        params KeyValuePair<string, string>[] sections)
    {
        var (view, draft) = await PlanAndAppend(conversation, sections, tools);
        var offered = PiAiTranscript.GetCurrentTools((await conversation.ContextAsync(Context)).Messages);
        var expectedByName = tools.Select(tool => (JsonObjectValue)PiAiTranscript.ToToolDeclaration(tool))
            .ToDictionary(tool => ((JsonStringValue)tool["name"]).Value, StringComparer.Ordinal);
        Equal(expectedByName.Count, offered.Count, "offered tools count");
        foreach (var actual in offered)
        {
            var name = ((JsonStringValue)actual["name"]).Value;
            Check(expectedByName.TryGetValue(name, out var expected), $"unexpected offered tool {name}");
            SameJson(expected!.ToJson(), actual, $"offered declaration {name}");
        }
        var offeredNames = offered.Select(tool => ((JsonStringValue)tool["name"]).Value).ToArray();
        if (Rebaselines(view))
            Seq(tools.Select(tool => ((JsonStringValue)tool["name"]).Value), offeredNames, "offered order after baseline");
        else
        {
            var nextByName = tools.ToDictionary(tool => ((JsonStringValue)tool["name"]).Value, StringComparer.Ordinal);
            var unchanged = PiAiTranscript.GetCurrentTools(view.Messages)
                .Where(tool => nextByName.TryGetValue(((JsonStringValue)tool["name"]).Value, out var next) &&
                    PiAiTranscript.DeclarationsEqual(next, tool))
                .Select(tool => ((JsonStringValue)tool["name"]).Value)
                .ToArray();
            Seq(unchanged, offeredNames.Take(unchanged.Length), "unchanged tools keep their places");
        }
        if (draft is null) return JsonValue.Array();
        var message = (JsonObjectValue)draft.Model![0];
        var changes = new List<(string, JsonValue)>();
        if (message.TryGetValue("toolsRemoved", out var removed))
            changes.Add(("removed", JsonValue.Array(((JsonArrayValue)removed).Select(tool => ((JsonObjectValue)tool)["name"]))));
        if (message.TryGetValue("toolsAdded", out var added))
            changes.Add(("added", JsonValue.Array(((JsonArrayValue)added).Select(tool => ((JsonObjectValue)tool)["name"]))));
        if (message.TryGetValue("sections", out var planned)) changes.Add(("sections", planned));
        return JsonValue.Array(Obj([.. changes]));
    }

    internal static IEnumerable<(string, Func<Task>)> StorageFreeCases(string prefix)
    {
        yield return Case(prefix + "renders-sections-in-order-with-tags-omissions-wrappers-and-failures", async () =>
        {
            var registry = PiSharp.Durable.Registry.Create();
            AddSection(registry, "preamble", (_, _) => Text("You are helpful."), tag: false);
            AddSection(registry, "cwd", async (_, _) => { await Task.Yield(); return "/repo"; });
            AddSection(registry, "skipped", (_, _) => Text(null));
            AddSection(registry, "failing", (_, _) => throw new InvalidOperationException("render failed"));
            AddSection(registry, "new-failing", (_, _) => throw new InvalidOperationException("also failed"));
            registry.Install(Define.Extension(new Extension
            {
                Name = "git",
                Wraps = [Define.WrapSection("cwd", inner => inner with
                {
                    Render = async (value, ctx) => $"{await inner.Render(value, ctx)} (git)",
                })],
            }));
            var reports = new List<Exception>();
            var shown = new Dictionary<string, string> { ["failing"] = "<failing>\nold\n</failing>", ["cwd"] = "stale" };
            var agent = Agents.ResolveAgent(null, registry.Snapshot(), Agents.ResolveSettings(null), (error, _) => throw error);
            var desired = await HarnessPrompt.RenderSectionsAsync(agent.Sections, Input, shown, (error, _) => reports.Add(error), Context);
            SamePairs([Pair("preamble", "You are helpful."), Pair("cwd", "<cwd>\n/repo (git)\n</cwd>"), Pair("failing", "<failing>\nold\n</failing>")],
                desired, "desired");
            Seq(["render failed", "also failed"], reports.Select(error => error.Message), "reports");
        });

        yield return Case(prefix + "propagates-section-errors-after-cancellation", async () =>
        {
            var controller = Context.WithCancel();
            controller.Cancel(new InvalidOperationException("cancelled"));
            var failing = Section("a", (_, _) => throw new InvalidOperationException("cancelled"));
            await RejectsAsync(() => HarnessPrompt.RenderSectionsAsync([failing], Input, new Dictionary<string, string>(), (_, _) => { }, controller.Context),
                "cancelled", "render");
        });

        yield return Case(prefix + "replays-sections-in-place-deletes-on-null-and-appends-re-additions", () =>
        {
            static JsonObjectValue System(params (string Key, string? Text)[] sections) => Obj(("role", "system"), ("content", ""),
                ("sections", JsonValue.Object(sections.Select(section => KeyValuePair.Create(section.Key, section.Text is null ? (JsonValue)JsonValue.Null : section.Text)))),
                ("timestamp", 1));
            var shown = HarnessPrompt.ReplaySections([System(("a", "1"), ("b", "2"), ("c", "3")), User("x"), System(("b", "20"), ("a", null)), System(("a", "10"))]);
            SamePairs([Pair("b", "20"), Pair("c", "3"), Pair("a", "10")], shown, "shown");
        });
    }

    internal static IEnumerable<(string, Func<Task>)> StorageCases(string prefix, Func<IStorage> fresh)
    {
        yield return Case(prefix + "emits-minimal-value-patches-removals-and-additions", async () =>
        {
            var (harness, conversation) = await Root(fresh);
            SameJson("""[{"sections":{"a":"1","b":"2","c":"3"}}]""", await Apply(conversation, Pair("a", "1"), Pair("b", "2"), Pair("c", "3")), "first");
            SameJson("""[{"sections":{"b":"20","d":"4"}}]""", await Apply(conversation, Pair("a", "1"), Pair("b", "20"), Pair("c", "3"), Pair("d", "4")), "patch");
            SameJson("""[{"sections":{"b":null}}]""", await Apply(conversation, Pair("a", "1"), Pair("c", "3"), Pair("d", "4")), "removal");
            SameJson("[]", await Apply(conversation, Pair("a", "1"), Pair("c", "3"), Pair("d", "4")), "unchanged");
            SameJson("""[{"sections":{"a":null,"c":null,"d":null}}]""", await Apply(conversation), "all removed");
            await harness.CloseAsync(Context);
        });

        yield return Case(prefix + "sends-nothing-for-order-only-changes-and-patches-new-and-returning-sections-as-one-key-each-keeping-the-shown-order", async () =>
        {
            var (harness, conversation) = await Root(fresh);
            await Apply(conversation, Pair("a", "1"), Pair("b", "2"));
            SameJson("[]", await Apply(conversation, Pair("b", "2"), Pair("a", "1")), "reorder");
            Seq(["a", "b"], await ShownOrder(conversation), "shown order preserved");
            SameJson("""[{"sections":{"x":"9"}}]""", await Apply(conversation, Pair("a", "1"), Pair("x", "9"), Pair("b", "2")), "inserted appends");
            Seq(["a", "b", "x"], await ShownOrder(conversation), "inserted order");
            await harness.CloseAsync(Context);
            var (other, readded) = await Root(fresh);
            await Apply(readded, Pair("a", "1"), Pair("b", "2"), Pair("c", "3"));
            SameJson("""[{"sections":{"b":null}}]""", await Apply(readded, Pair("a", "1"), Pair("c", "3")), "removal");
            SameJson("""[{"sections":{"b":"2"}}]""", await Apply(readded, Pair("a", "1"), Pair("b", "2"), Pair("c", "3")), "re-addition");
            Seq(["a", "c", "b"], await ShownOrder(readded), "re-added appends after c");
            await Marker(readded, EntryHead.Self);
            SameJson("""[{"sections":{"a":"1","b":"2","c":"3"}}]""", await Apply(readded, Pair("a", "1"), Pair("b", "2"), Pair("c", "3")), "baseline restores order");
            Seq(["a", "b", "c"], await ShownOrder(readded), "baseline order");
            await other.CloseAsync(Context);
        });

        yield return Case(prefix + "rebaselines-after-a-head-marker-omitting-retained-deltas-on-both-sides-of-it", async () =>
        {
            var (harness, conversation) = await Root(fresh);
            await Apply(conversation, Pair("a", "1"), Pair("b", "2"));
            await conversation.CommitAsync(tx => tx.AppendEntryAsync(conversation.Id, new EntryDraft { Kind = "pi.user", Model = JsonValue.Array(User("hi")) }),
                Context);
            await Apply(conversation, Pair("a", "1"), Pair("b", "20"));
            var delta = await LastSystemId(conversation);
            // The head keeps the delta but cuts its baseline: replay alone would show only `b`.
            await Marker(conversation, delta);
            SameJson($$"""[{"sections":{"a":"1","b":"20"},"omit":[{{delta}}]}]""", await Apply(conversation, Pair("a", "1"), Pair("b", "20")), "rebaseline");
            var baseline = await LastSystemId(conversation);
            // A system entry follows the marker now, so later changes are ordinary patches.
            SameJson("""[{"sections":{"b":"21"}}]""", await Apply(conversation, Pair("a", "1"), Pair("b", "21")), "patch");
            var after = await LastSystemId(conversation);
            // A second marker keeps deltas from both sides of the first one.
            await Marker(conversation, delta);
            SameJson($$"""[{"sections":{"a":"1","b":"21"},"omit":[{{delta}},{{baseline}},{{after}}]}]""",
                await Apply(conversation, Pair("a", "1"), Pair("b", "21")), "second rebaseline");
            await harness.CloseAsync(Context);
        });

        yield return Case(prefix + "writes-a-complete-post-head-baseline-even-when-replay-already-matches", async () =>
        {
            var (harness, conversation) = await Root(fresh);
            await Apply(conversation, Pair("a", "1"));
            var baseline = await LastSystemId(conversation);
            await Marker(conversation, baseline);
            SameJson($$"""[{"sections":{"a":"1"},"omit":[{{baseline}}]}]""", await Apply(conversation, Pair("a", "1")), "rebaseline");
            await Marker(conversation, EntryHead.Self);
            SameJson("""[{"sections":{}}]""", await Apply(conversation), "empty baseline");
            SameJson("[]", await Apply(conversation), "unchanged");
            await harness.CloseAsync(Context);
        });

        yield return Case(prefix + "adds-removes-and-replaces-changed-declarations-keeping-the-offered-order", async () =>
        {
            var (harness, conversation) = await Root(fresh);
            var (a, b, c) = (Declaration("a"), Declaration("b"), Declaration("c"));
            SameJson("""[{"added":["a","b"]}]""", await ApplyTools(conversation, [a, b]), "add");
            SameJson("[]", await ApplyTools(conversation, [a, b]), "unchanged");
            SameJson("""[{"added":["c"]}]""", await ApplyTools(conversation, [a, b, c]), "append");
            SameJson("""[{"removed":["b"]}]""", await ApplyTools(conversation, [a, c]), "remove");
            var a2 = Declaration("a", "changed");
            SameJson("""[{"removed":["a"],"added":["a"]}]""", await ApplyTools(conversation, [a2, c]), "replace first");
            Seq(["c", "a"], await OfferedOrder(conversation), "replaced moves to end");
            SameJson("[]", await ApplyTools(conversation, [a2, c]), "same order unchanged");
            SameJson("""[{"added":["b"]}]""", await ApplyTools(conversation, [b, a2, c]), "new appends");
            Seq(["c", "a", "b"], await OfferedOrder(conversation), "new appended order");
            SameJson("""[{"removed":["c","a","b"]}]""", await ApplyTools(conversation, []), "remove all");
            await harness.CloseAsync(Context);
        });

        yield return Case(prefix + "puts-tool-changes-on-the-section-entry-and-re-declares-every-tool-in-order-after-a-head-cut", async () =>
        {
            var (harness, conversation) = await Root(fresh);
            var (a, b, c) = (Declaration("a"), Declaration("b"), Declaration("c"));
            SameJson("""[{"added":["a"],"sections":{"x":"1","y":"2"}}]""", await ApplyTools(conversation, [a], Pair("x", "1"), Pair("y", "2")), "first");
            var kept = await conversation.CommitAsync(tx => tx.AppendEntryAsync(conversation.Id,
                new EntryDraft { Kind = "pi.user", Model = JsonValue.Array(User("keep")) }), Context);
            SameJson("""[{"added":["b"]}]""", await ApplyTools(conversation, [a, b], Pair("y", "2"), Pair("x", "1")), "section reorder ignored");
            SameJson("""[{"added":["c"],"sections":{"x":"10"}}]""", await ApplyTools(conversation, [a, b, c], Pair("y", "2"), Pair("x", "10")), "shared entry");
            SameJson("[]", await ApplyTools(conversation, [c, b, a], Pair("y", "2"), Pair("x", "10")), "tool reorder ignored");
            await Marker(conversation, kept.Id);
            SameJson("""[{"added":["c","b","a"],"sections":{"y":"2","x":"10"}}]""", await ApplyTools(conversation, [c, b, a], Pair("y", "2"), Pair("x", "10")), "after kept cut");
            Seq(["c", "b", "a"], await OfferedOrder(conversation), "order after kept cut");
            await Marker(conversation, EntryHead.Self);
            SameJson("""[{"added":["c","b","a"],"sections":{"y":"2","x":"10"}}]""", await ApplyTools(conversation, [c, b, a], Pair("y", "2"), Pair("x", "10")), "after cut");
            await harness.CloseAsync(Context);
        });
    }
}
