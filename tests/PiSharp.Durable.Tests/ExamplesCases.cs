using System.Text.RegularExpressions;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Chord.Delta;
using PiSharp.Durable.Examples;

// Milestone M0 (decision 0005): samples/Durable.Examples ports Pi packages/durable/test/examples 00-05; P8 adds 14-chat and
// 15-system-prompt, with a scripted model in place of pi-ai's faux provider. The printed values are the ones the pinned upstream prints
// under Node (node --conditions=source --experimental-strip-types test/examples/<name>.ts), as JSON in place of util.inspect; message
// timestamps come from the clock, so both sides compare them as <time>. The file backends also reopen each example's storage in a new
// Session and read it back. P9 adds 17-coding-tools, 29-sandbox-per-conversation and 30-tool-override, whose tools run over LocalExecutionEnv
// in temporary directories (Git Bash on Windows); 17's timing of `cat /tmp/1gb.txt` compares as <ms> and its storage directory as <dir>.
// P10 adds 20-inbox, whose held first answer is a ScriptedReply.Held (its lines are Pi v1.2.0's: the data-only note is appended at once). P12 adds 22-subagent-foreground, whose held child and parent answers
// keep Node's order of the UI attaching to the child and printing; its file backends read back the child conversation and both transcripts. P11 adds 06-harness through 13-recovery (11's faux provider is
// ScriptedModels; 13 keeps its storage in a temporary SQLite file on memory, as upstream does, and reopens the runner's storage otherwise),
// 25-compaction, whose model reports the faux provider's usage estimate (its file backends read back the stored entries and summaries),
// and 31-reload-and-restart, which restarts on its own storage the same way as 13, so it has no separate read-back.
// P13 adds the rest. 16-real-model runs with an environment without OPENAI_API_KEY and prints upstream's skip line. 18-print, 26-coding-agent
// (pwd compares as <workspace>), 27-plan-mode and 28-reviewer use ScriptedModels. 21-late-join, 23-subagent-background and 24-child-tasks run
// on an ExampleClock driven like Node's event loop (24 and 23 restart on their own storage, as 13 does). 19-json prints both modes; its
// lines are upstream's captured output (Fixtures/examples-19-json-*.upstream.jsonl, from one run of each mode under Node) and compare as
// text, key order included, with timestamps, durations, the faux API name and the provider session ID as placeholders: those are random
// or clock values. Both modes compare with Pi v1.2.0's capture (Fixtures/v1.2.0), which carries tool task v2's additions (the snapshot's
// `nestedTools`, the tool events' `taskId`) and read's description naming images, with the token counts it changes (work list area e).
// That capture's run committed the streaming answer's partial message once, because a progress tick (partialIntervalMs, 100 ms) fell
// inside its 200 tokens/s stream, which the v1.1.0 run and PiSharp's paced faux model do not: its ops have one line more (the
// docs.pi.live.generation.message progress commit), and its events' message_start carries the partial message (stopReason "pending").
// The comparison leaves out such ops lines (JsonModeOpsLines checks that the rest has as many lines as the v1.1.0 capture) and expects
// the message_start of a pending message to carry the message its message_end carries, as every completed message_start of both captures
// does (JsonModeEventsLines checks that identity on the capture's other assistant message_start lines).
// Work list area h ran every example of the pinned Pi v1.2.0 under Node without API keys: each prints what is pinned here, but for
// 23-subagent-background (see there).
// Pi v1.5.0 sync (area harness-options): 09-context's "request messages" line and the position of 25-compaction's "(system prompt)" lines
// are authored, not captured: under #10904 (5713c9507) the first pi.system entry after the head marker (or the transcript's first) is the
// baseline and leads the context past assistant messages, where Pi v1.2.0 printed it after them. The lines follow v1.5.0's context.ts and
// examples/24-compaction.ts's printing; no v1.5.0 run was captured. Area tools-schema: 19's lines declare the built-in tools with
// pi-schema's key order ("properties" before "required"), authored from the v1.2.0 capture (ToolsSchema150.cs), not captured.
// Area sleep: 24-child-tasks's tree lines print the charged payments as sleeping, authored from f75b3240a's 24-child-tasks.ts (v1.5.0's
// 23-child-tasks.ts, whose payments end their charge phase in runtime.sleepUntil), not captured; 13-recovery's lines are unchanged.
// Area watches: 04-chord-state is gone, as upstream deleted it with Session.documentState() (92ab53602). 21-late-join's view is a watch
// (Conversation.watch()), which makes no call at start, so the line the v1.2.0 state printed as it hydrated ("view output now" with the
// first five lines) is gone; authored from 92ab53602's 21-late-join.ts (v1.5.0's 20-late-join.ts), not captured.
// Area watch-folding: 05-watches runs v1.5.0's 04-watches.ts (d8d99950a): its first call stays busy while three commits land, which arrive
// folded into the second call (the three appends to `text` as one append op), and it prints each update's ops and the number of calls;
// authored from 04-watches.ts and Chord's PendingOps (appends at one path merge), not captured.
// Area view (f3255de76): 32-transcript is v1.5.0's 31-transcript.ts; its lines are authored from that example and the windowed view's
// rules (a watch starts with the newest min entries, a resume from the entry after the newest held), not captured. Its file backends count
// the stored chat entries.
// Area admission (cc9c52310): 35-submit-in-commit is v1.5.0's 34-submit-in-commit.ts; its lines are authored from that example, not
// captured: the submission ID is the one this port mints, and the recorded visitors print as JSON in place of util.inspect. Its file
// backends read the host's record back.
// Area live-turns (f6a9db1d8): 34-turn-limit-and-continue is v1.5.0's 33-turn-limit-and-continue.ts; its lines are authored from that
// example (console.log's arguments joined with spaces), not captured. Its file backends read the transcript's kinds back. 19-json's ops
// lines take LiveV3150.cs's authored form too (pi.live version 3): the run's set has turns 0, and the frame that starts the tool round
// sets run.turns 1 after its pi.live ops; its state lines, replayed from them, show the run's turns.
// Area run-end (7e15f9601): 33-tests-after-edits is v1.5.0's 32-tests-after-edits.ts; its lines are authored from that example
// (console.log's arguments joined with spaces), not captured. Its file backends read the transcript's kinds back. 19-json's ops lines
// take LiveV3150.cs's run-end form too: the run's set carries first, the entry its input appended.
// Area events (f3255de76): v1.5.0 removed watchEvents, and the examples that printed agent events print the view, as upstream's do. 19-json
// runs v1.5.0's two modes (18-json.ts), ops on the runner's storage and state on MemoryStorage: the ops lines stay the v1.2.0 capture's
// authored forms (JsonModeOpsLines), and the state lines are authored from them, not captured: JsonModeStateLines replays each frame's ops
// on the view and prints each value as 18-json.ts's --state mode does (the entries appended since the newest seen, and pi.live). The v1.2.0
// events capture (examples-19-json-events.upstream.jsonl) is no longer compared. 21-late-join is v1.5.0's 20-late-join.ts (view lines
// only: the tool's output while it runs, the answer's partial as its text changes, the entries once the run ended), and 22- and
// 23-subagent follow the view (v1.5.0's 21- and 22-subagent); their lines are authored from those examples and the v1.2.0 lines, which
// showed the same output and partial texts as events, not captured.
// Pi v1.5.0 sync (closeout, b9fb2b854): the examples carry v1.5.0's names, so each example's lines below start with its v1.5.0 name (04-watches
// through 34-submit-in-commit; 35-37 wait for phase 6's Chord host). The notes above, and those of earlier areas below, name the examples
// by the numbers they had when each area ported them: Pi v1.2.0's (05-watches through 31-reload-and-restart), and 32- through 35- for
// v1.5.0's 31- through 34-. The fixture file names (examples-19-json-*.upstream.jsonl) keep the v1.2.0 name they were captured under.
// Pi v1.6.0 sync (faac585884ae2c013a6b1400f3e9e77f10b34bac): 38-signals through 47-fit-images are v1.6.0's examples. Their lines are
// authored from those examples (console.log's arguments joined with spaces; a value that is not a string as JSON in place of
// util.inspect), not captured: the upstream checkout has no node_modules to run them under Node. Three values are placeholders: the model's
// tool call IDs (tool:<id>, random on both sides), 40's "wake while parked" deadline (the system clock plus two hours) and 41's count of
// onWake calls, which depends on how many wake values the scheduler reports between the host's reads (13 here). The lines a task or tool
// prints come in upstream's order relative to the host's lines where the example's gates fix it (samples/Durable.Examples, ExampleTurn);
// 38's "[greeter] woke" line for the first greeter is placed after the four deliveries, where upstream's task may have printed earlier.
// Their file backends read back the tasks' outcomes (38, 39) or the transcript's kinds.
internal static partial class Program
{
    private static readonly string[] CodingToolsTranscript =
    [
        "pi.user",
        "pi.system",
        "pi.assistant",
        "pi.tool-result read: \"hello world\\n\"",
        "pi.assistant",
        "pi.tool-result edit: \"Successfully replaced 1 block(s) in notes.txt.\"",
        "pi.assistant",
        "pi.tool-result bash: \"hello durable\\n\"",
        "pi.assistant",
        "pi.tool-result bash: \"cat: /tmp/1gb.txt: No such file or directory\\n<harness>\\n[error] Command exited with code 1\\n</harness>\"",
        "pi.assistant",
    ];

    // Declared before ExamplesUpstreamOutput, which spreads them. Pi v1.5.0 (area tools-schema): authored forms of the capture, with the
    // built-in tools declared in pi-schema's key order (ToolsSchema150.cs); (area model-requests) and with the thinking level each classified
    // message records (ModelRequests150.cs). (Area events) the state mode's lines are authored from the ops lines (JsonModeStateLines).
    // (Area live-turns) and with pi.live's run turns (LiveV3150.cs).
    private static readonly string[] JsonModeOps = LiveV3150.OpsLines(
        [.. JsonModeOpsLines(JsonModeFixture("ops", "v1.2.0"), JsonModeFixture("ops")).Select(line => JsonMode1120(ModelRequests150.AuthoredText(ToolsSchema150.AuthoredText(line))))]);

    // Pi v1.12.0: bash description ("The output you see is truncated...") adds 12 chars (+3 faux input/cacheWrite tokens on turn 1, +3 cacheRead on turn 2).
    private static string JsonMode1120(string line) => line
        .Replace("Output is truncated to last 2000 lines", "The output you see is truncated to last 2000 lines", StringComparison.Ordinal)
        .Replace("""{"input":315,"output":6,"cacheRead":0,"cacheWrite":315,"totalTokens":636""", """{"input":318,"output":6,"cacheRead":0,"cacheWrite":318,"totalTokens":642""", StringComparison.Ordinal)
        .Replace("""{"input":41,"output":17,"cacheRead":315,"cacheWrite":42,"totalTokens":415""", """{"input":41,"output":17,"cacheRead":318,"cacheWrite":42,"totalTokens":418""", StringComparison.Ordinal)
        .Replace("""["docs","pi.usage","models","faux/faux-1","input"],356]""", """["docs","pi.usage","models","faux/faux-1","input"],359]""", StringComparison.Ordinal)
        .Replace("""["docs","pi.usage","models","faux/faux-1","cacheRead"],315]""", """["docs","pi.usage","models","faux/faux-1","cacheRead"],318]""", StringComparison.Ordinal)
        .Replace("""["docs","pi.usage","models","faux/faux-1","cacheWrite"],357]""", """["docs","pi.usage","models","faux/faux-1","cacheWrite"],360]""", StringComparison.Ordinal)
        .Replace("""["docs","pi.usage","models","faux/faux-1","totalTokens"],1051]""", """["docs","pi.usage","models","faux/faux-1","totalTokens"],1060]""", StringComparison.Ordinal);
    private static readonly string[] JsonModeState = JsonModeStateLines(JsonModeOps);
    private static readonly string[] ReviewerTranscript =
    [
        "> Review user.ts.",
        "reviewer: 1. `name` does not handle a missing user.",
        "> Look again for anything you missed. Say \"No further findings.\" when there is nothing left.",
        "reviewer: 2. `user` has no type. No further findings.",
    ];

    private static readonly string[] ExamplesUpstreamOutput =
    [
        "== 00-conversation",
        "standalone conversation: {\"id\":2}",
        "== 01-documents",
        "latest notes: {\"text\":\"after goodbye\"}",
        "notes at first entry: {\"text\":\"after hello\"}",
        "notes at second entry: {\"text\":\"after goodbye\"}",
        "== 02-forks",
        "fork transcript: [\"hello\"]",
        "fork notes: {\"text\":\"after hello\"}",
        "fork notes after edit: {\"text\":\"changed only in the fork\"}",
        "parent notes after edit: {\"text\":\"after goodbye\"}",
        "== 03-owned-conversations",
        "supervisor task: 3",
        "child conversation: {\"id\":4,\"owner\":{\"conversationId\":2,\"taskId\":3}}",
        "registry: {\"agents\":{\"researcher\":{\"conversationId\":4,\"requestId\":\"researcher:first-message:3\"}}}",
        "== 04-watches",
        "watch baseline: {\"text\":\"first\"}",
        // Authored for Pi v1.5.0 (area watch-folding, see the header): the busy first call, then three commits folded into one append.
        "watch update: {\"text\":\"observed\"} [[\"s\",[\"text\"],\"observed\"]]",
        "watch update: {\"text\":\"observed asynchronously, folded!\"} [[\"a\",[\"text\"],\" asynchronously, folded!\"]]",
        "listener calls: 2",
        "== 05-harness",
        "root: 1 {\"text\":\"root notes\"}",
        "stored agent: {\"thinkingLevel\":\"low\"}",
        HarnessResolved,
        "== 06-configuration",
        """default tools: ["read","write","grep"]""",
        ConfigurationStored,
        """model: {"provider":"anthropic","modelId":"claude-sonnet-4-5"} thinking: high tools: ["write","read"]""",
        """without search: ["read","write"]""",
        """files uninstalled: ["grep"]""",
        ConfigurationReinstalled,
        "== 07-harness-conversations",
        "typed entry: true example",
        "helper thinking: minimal",
        "fork thinking: high",
        "lookup: true",
        "== 08-context",
        """raw active entries: ["message","message","message","message","pi.system","message","message","edit","note"]""",
        // Authored for Pi v1.5.0 (#10904, see the header): the baseline leads.
        """request messages: ["system: {\"cwd\":\"<cwd>/repo</cwd>\"}","user: read files a and b","assistant: reading call(a) call(b)","result(a)","result(b)","assistant: a and b look fine"]""",
        """fork messages: ["user: read a and b","assistant: reading call(a) call(b)","result(a) error","result(b) error"]""",
        """after summary: summary ["user: Summary: a and b are fine."]""",
        """newest stored entries: ["summary","note","edit"] more: true""",
        "== 09-registry-reload",
        """after reload: ["read: Read a file","grep: Search files, faster"]""",
        """with audit: ["read: Read a file (audited)","grep: Search files, faster"]""",
        """after uninstall: ["read: Read a file","grep: Search files, faster"]""",
        "== 10-extension-state",
        ExtensionStateTodos,
        ExtensionStateSystem,
        "== 11-tasks",
        PaymentOutcome,
        "== 12-recovery",
        "tick 1",
        "tick 2",
        """closed; saved checkpoint: {"status":"pending","checkpoint":{"phase":"tick","n":2},"wake":{"reason":"time"}} memos: {"printed-1":true,"printed-2":true}""",
        "tick 3",
        "tick 4",
        "tick 5",
        """after reopen: {"status":"completed","result":"counted to 5"}""",
        "== 13-chat",
        ChatAnswer,
        ChatTranscript,
        "== 14-system-prompt",
        "root system prompt: [" + RootPrompt + "]",
        """subagent system prompt: [{"role":"system","content":"","sections":{"preamble":"You are a coding agent. Be terse.","cwd":"<cwd>\n/repo\n</cwd>","instructions":"<instructions>\nOnly read; never edit files.\n</instructions>"},"timestamp":<time>}]""",
        RootAfterCwdChange,
        "== 15-real-model",
        // The tests run the examples with an environment that has no OPENAI_API_KEY.
        "skipped: OPENAI_API_KEY is not set",
        "== 16-coding-tools",
        "cat /tmp/1gb.txt took <ms> ms",
        "status: done",
        .. CodingToolsTranscript,
        "answer: [{\"type\":\"text\",\"text\":\"The file now greets durable.\"}]",
        "file: \"hello durable\\n\"",
        CodingToolsStorage,
        "== 17-print",
        PrintAnswer,
        "== 18-json",
        "mode: ops",
        .. JsonModeOps,
        "mode: state",
        .. JsonModeState,
        "== 19-inbox",
        "rejected: Conversation 1 is busy",
        "withdraw: aborted",
        // Pi v1.2.0 (#10407): the data-only note is appended at once, not queued.
        """inbox: ["10 followUp","11 steer"]""",
        // Upstream prints an empty reason after a settled done.
        "first: done ",
        "follow-up: done ",
        "steer: done ",
        "note: done ",
        "withdrawn: unanswered aborted",
        InboxTranscript,
        "== 20-late-join",
        // Upstream's util.inspect prints [ 'pi.user', 'pi.system', 'pi.assistant' ] and [ 'count running' ].
        """view entries: ["pi.user","pi.system","pi.assistant"]""",
        @"view tool slot: running ""1\n2\n3\n4\n5\n""",
        .. LateJoinOutput(6, "view output now: "),
        // The answer's committed partials: Pi v1.2.0's event lines here streamed them as message_start ("Counted to t") and the text deltas
        // "en, and this ans" and "wer streams slow".
        "view answer now: \"Counted to t\"",
        "view answer now: \"Counted to ten, and this ans\"",
        "view answer now: \"Counted to ten, and this answer streams slow\"",
        LateJoinLastLine,
        "== 21-subagent-foreground",
        "tool subagent({\"task\":\"Name three prime numbers.\"})",
        "  assistant: 2, 3, and 5.",
        SubagentAnswer,
        "== 22-subagent-background",
        // Pi v1.2.0's 23-subagent-background.ts, unchanged since v1.1.0, still returns its tool replies as `content`, which v1.2.0 renamed to
        // `output`, so under v1.2.0 every reply is empty (Node prints "  → " and "OK. "). The C# tool returns them as Output, as the example
        // means and as v1.1.0 ran it (an intentional difference, decision 0005).
        // Upstream prints a blank line before each message and the restart; the comparison skips blank lines.
        "> Start a subagent named reader that summarizes Moby Dick.",
        "  subagent spawn reader \"Summarize the plot of Moby Dick.\"",
        "  → Started reader.",
        "OK. Started reader.",
        "> reader: A whale, a captain, an obsession.",
        "Noted.",
        "> Ask reader to summarize every chapter.",
        "  subagent send reader \"Now go through all chapters in detail.\"",
        "  → Sent to reader.",
        "OK. Sent to reader.",
        "> Stop reader.",
        "  subagent stop reader",
        "  → Stopped reader.",
        "OK. Stopped reader.",
        "> What are my subagents doing?",
        "  subagent status",
        "  → reader: idle",
        "OK. reader: idle",
        "> Ask reader for the whale's name.",
        "  subagent send reader \"What is the whale called?\"",
        "  → Sent to reader.",
        "  (process restarts)",
        "OK. Sent to reader.",
        "> reader: Moby Dick.",
        "Noted.",
        "== 23-child-tasks",
        "One card is declined:",
        "  payment visa-1 aborted, refunded",
        "  payment visa-3 aborted, refunded",
        "  payment visa-4 aborted, refunded",
        "  payments: aborted, failed, aborted, aborted",
        "  checkout: failed",
        "The customer cancels:",
        "  example.checkout 12: waiting on 13, 14, 15, 16",
        "    example.payment 13: sleeping",
        "    example.payment 14: sleeping",
        "    example.payment 15: sleeping",
        "    example.payment 16: sleeping",
        "  payment visa-5 aborted, refunded",
        "  payment visa-6 aborted, refunded",
        "  payment visa-7 aborted, refunded",
        "  payment visa-8 aborted, refunded",
        "  checkout aborted",
        "  checkout: aborted",
        "The process stops while the payments run, and a new one continues:",
        "  payments: completed, completed, completed, completed",
        "  checkout: completed",
        "== 24-compaction",
        "after \"Where should we stay?\" (answered): 2 messages in context, 2 entries stored",
        "  user      Where should we stay?",
        "  assistant A detailed answer to \"Where should we stay?\": details details details ",
        "after \"What should we eat?\" (answered): 4 messages in context, 4 entries stored",
        "  user      Where should we stay?",
        "  assistant A detailed answer to \"Where should we stay?\": details details details ",
        "  user      What should we eat?",
        "  assistant A detailed answer to \"What should we eat?\": details details details de",
        "after \"Which day trips?\" (answered): 4 messages in context, 7 entries stored",
        "  (threshold compaction summary first)",
        "  user      The conversation history before this point was compacted into the foll",
        "  assistant A detailed answer to \"What should we eat?\": details details details de",
        "  user      Which day trips?",
        "  assistant A detailed answer to \"Which day trips?\": details details details detai",
        "after \"Any museums?\" (answered): 7 messages in context, 10 entries stored",
        "  (threshold compaction summary first)",
        "  system    (system prompt)",
        "  user      The conversation history before this point was compacted into the foll",
        "  assistant A detailed answer to \"What should we eat?\": details details details de",
        "  user      Which day trips?",
        "  assistant A detailed answer to \"Which day trips?\": details details details detai",
        "  user      Any museums?",
        "  assistant A detailed answer to \"Any museums?\": details details details details d",
        "after \"Nightlife?\" (answered): 5 messages in context, 14 entries stored",
        "  (threshold compaction summary first)",
        "  system    (system prompt)",
        "  user      The conversation history before this point was compacted into the foll",
        "  assistant A detailed answer to \"Any museums?\": details details details details d",
        "  user      Nightlife?",
        "  assistant A detailed answer to \"Nightlife?\": details details details details det",
        "manual compaction finished; its summary is queued",
        "after the answer, the summary is done",
        "after compact(): 4 messages in context, 17 entries stored",
        "  (manual compaction summary first)",
        "  user      The conversation history before this point was compacted into the foll",
        "  assistant A detailed answer to \"Nightlife?\": details details details details det",
        "  user      How do we get around?",
        "  assistant A detailed answer to \"How do we get around?\": details details details ",
        "after \"What should we pack?\" (answered): 7 messages in context, 20 entries stored",
        "  (manual compaction summary first)",
        "  system    (system prompt)",
        "  user      The conversation history before this point was compacted into the foll",
        "  assistant A detailed answer to \"Nightlife?\": details details details details det",
        "  user      How do we get around?",
        "  assistant A detailed answer to \"How do we get around?\": details details details ",
        "  user      What should we pack?",
        "  assistant A detailed answer to \"What should we pack?\": details details details d",
        "after \"Summarize the plan for my partner\" (model_error): 4 messages in context, 24 entries stored",
        "  (threshold compaction summary first)",
        "  system    (system prompt)",
        "  user      The conversation history before this point was compacted into the foll",
        "  assistant A detailed answer to \"What should we pack?\": details details details d",
        CompactionLastLine,
        "== 25-coding-agent",
        // pwd prints the temporary workspace; both sides compare it as <workspace>.
        "bash ran in: <workspace>",
        CodingAgentLastLine,
        "== 26-plan-mode",
        """tools: ["read","write","edit","bash"]""",
        """plan mode tools: ["read","submit_plan"]""",
        PlanSteps,
        """tools again: ["read","write","edit","bash"]""",
        // Upstream's util.inspect prints `removed: undefined`; JSON drops the undefined field.
        """system: {"sections":{"plan_mode":"<plan_mode>\nYou are in plan mode. Read the code, then call submit_plan. Change nothing.\n</plan_mode>"},"added":["read","submit_plan"]}""",
        PlanModeLastLine,
        "== 27-reviewer",
        """reviewer: small ["coding-tools","reviewer"] ["read"] true""",
        .. ReviewerTranscript,
        "== 28-sandbox-per-conversation",
        "alice's sandbox: from alice",
        BobsSandbox,
        "== 29-tool-override",
        "plain conversation: venv:",
        PythonConversation,
        TimedBashCalls,
        "== 30-reload-and-restart",
        "call running during the reload: v1",
        "next call: v2",
        "after restart, before install: []",
        // Upstream's util.inspect prints [ 'version' ].
        "after install: [\"version\"]",
        // Pi v1.5.0 sync (area view): v1.5.0's 31-transcript.ts, authored (see the file header).
        "== 31-transcript",
        "attach                       [load earlier] 191..200",
        "15 more, live                [load earlier] 191..215",
        "load earlier                 [load earlier] 171..215",
        "resume after 40 missed       [load earlier] 171..215 [load more] 246..255",
        "fill gap                     [load earlier] 171..235 [load more] 246..255",
        "fill gap                     [load earlier] 171..255",
        "resume after 3 missed        window: 3 entries",
        TranscriptLastLine,
        // Pi v1.5.0 sync (area run-end): v1.5.0's 32-tests-after-edits.ts, authored (see the file header).
        "== 32-tests-after-edits",
        "answered: done",
        "busy with after-run tasks: true",
        "  [tests, attempt 1] add(1, 2): expected 3, got -1",
        "  [tests, attempt 2] 1 passed",
        "> Clean up math.ts.",
        "agent: I cleaned up add.",
        "tests: add(1, 2): expected 3, got -1",
        "> Are the tests green now?",
        "agent: Not yet: add subtracts. The fix is queued next.",
        "> The tests failed: add(1, 2): expected 3, got -1. Fix it.",
        "agent: Fixed: add adds now.",
        TestsAfterEditsLastLine,
        // Pi v1.5.0 sync (area live-turns): v1.5.0's 33-turn-limit-and-continue.ts, authored (see the file header).
        "== 33-turn-limit-and-continue",
        "first run: unanswered turn_limit (2 turns)",
        "second continue while busy: ConversationBusy",
        "first continue: unanswered turn_limit",
        "second continue: done (runFailure cleared)",
        "> Do the four steps.",
        "  tool: step 1 done",
        "  tool: step 2 done",
        "  tool: step 3 done",
        "  tool: step 4 done",
        "agent: All four steps are done.",
        TurnLimitLastLine,
        // Pi v1.5.0 sync (area admission): v1.5.0's 34-submit-in-commit.ts, authored (see the file header).
        "== 34-submit-in-commit",
        "ana: the agent isn't working now",
        "ana's message is submission 14",
        "bob is muted",
        "> Build the project.",
        "> ana: Add a test for the build.",
        "agent: Built, and I added the test Ana asked for.",
        SubmitInCommitRecorded,
        // Pi v1.6.0 sync: v1.6.0's 38-signals.ts through 47-fit-images.ts, authored (see the file header).
        "== 38-signals",
        "early: delivered",
        "retry: duplicate",
        "bad value: invalid",
        "unknown task: not_found",
        """  [greeter] woke by {"reason":"signal","signal":"example.greeting","key":"hello"}, read "hi there""" + "\"",
        """result: {"status":"completed","result":"hi there"}""",
        "after the end: closed",
        """asleep, wake: {"active":false}""",
        "late: delivered",
        """  [greeter] woke by {"reason":"signal","signal":"example.greeting","key":"hello"}, read "good morning""" + "\"",
        SignalsLastLine,
        "== 39-ask-a-person",
        """inbox: ["Deploy to production?"]""",
        // Date.UTC(2026, 10, 9, 9) plus four hours.
        """wake while asleep: {"active":false,"at":1794229200000} deadline in 4 h""",
        "deliver: delivered",
        """  [ask] woke: signal, read: {"value":{"text":"yes"}}""",
        """result: {"status":"completed","result":{"answer":"yes"}}""",
        """inbox: ["Delete the staging database?"]""",
        """  [ask] woke: expired, read: {"expired":true}""",
        """result: {"status":"completed","result":{"answer":null}}""",
        "late deliver: closed",
        AskAPersonLastLine,
        "== 40-tool-waits-for-webhook",
        """builds after the first attempt: ["build-1"]""",
        """builds after the rerun: ["build-1"]""",
        """parked slot: {"callId":"tool:<id>","name":"run_ci","taskId":12,"status":"sleeping","details":{"buildId":"build-1"}}""",
        """wake while parked: {"active":false,"at":<time>} deadline in 2 h""",
        "webhook: delivered",
        "retry: duplicate",
        "result: CI passed: https://ci/1",
        "  [cancel] cancelling build-2",
        """builds: [{"id":"build-1","ref":"main","cancelled":false},{"id":"build-2","ref":"feature","cancelled":true}]""",
        "result: <harness>",
        "[error] Tool run_ci was aborted",
        WebhookLastLine,
        "== 41-tool-polls",
        "  [poll 1 at 0s] job-7 is running",
        """asleep until 1 s: {"active":false,"at":1000}""",
        "  [poll 2 at 1s] job-7 is running",
        """asleep until 3 s: {"active":false,"at":3000}""",
        "  [poll 3 at 3s] job-7 is running",
        """asleep until 7 s: {"active":false,"at":7000}""",
        "  [poll 4 at 7s] job-7 is done",
        "result: job-7 done after 4 polls",
        "durationMs (first run to result, on the Harness clock): 7000",
        ToolPollsLastLine,
        "== 42-parallel-children",
        "  [research_both] run with wake undefined, 0 of 2 done",
        """tool: ["research_both waiting"] nested: ["tool:<id>/a sleeping","tool:<id>/b sleeping"]""",
        """wake while everything is parked: {"active":false}""",
        "report b: delivered",
        """  [research_both] run with wake {"reason":"tasks","ended":[16]}, 1 of 2 done""",
        "report a: delivered",
        """  [research_both] run with wake {"reason":"tasks","ended":[14]}, 2 of 2 done""",
        "result:",
        "durable objects: one per object, with storage",
        ParallelChildrenLastLine,
        "== 43-subagent-waits",
        "parent call: subagent sleeping",
        """the person is asked: ["May we deploy today?"]""",
        """wake while everything waits for the person: {"active":false}""",
        "answer: delivered",
        "parent: done",
        SubagentWaitsLastLine,
        "== 44-approval-gate",
        // Date.UTC(2026, 10, 9, 9) plus a day: the deadline each question's first pass fixed.
        """asked to approve "rm -rf build"; the call is sleeping; wake: {"active":false,"at":1794301200000}""",
        "  approve: delivered",
        "  result: ran: rm -rf build (quiet-hours gate asked 2 times)",
        """asked to approve "rm -rf dist"; the call is sleeping; wake: {"active":false,"at":1794301200000}""",
        "  deny: delivered",
        "  result: <harness> [error] Tool call blocked: Not approved </harness> (quiet-hours gate asked 2 times)",
        """asked to approve "rm -rf cache"; the call is sleeping; wake: {"active":false,"at":1794301200000}""",
        ApprovalGateLastLine,
        "== 45-review-on-yield",
        "while reviewing, the input is: placed",
        """  [review] "Yes." -> {"continue":"Too short: explain your reasoning."}""",
        """  [review] "Yes: the build passed and the tests are green, so it can ship." -> {}""",
        "input: done",
        """["> Can we ship?","Yes.","> Too short: explain your reasoning.","Yes: the build passed and the tests are green, so it can ship."]""",
        """  [review] "No." -> {"continue":"Too short: explain your reasoning."}""",
        """  [review] "Answering the queued question instead." -> {}""",
        ReviewOnYieldLastLine,
        "== 46-after-tools-terminate",
        """round 1 done, asking the person; wake: {"active":false}""",
        "answer: delivered",
        """round 2 done, asking again; wake: {"active":false}""",
        "answer: delivered",
        "run: done with requests: 2",
        "> Do the work, step by step",
        "  tool: did step 1",
        "> The person says: go on.",
        AfterToolsTerminateLastLine,
        "== 47-fit-images",
        "status: done",
        """user: "Compare this photo with the screen.\nResized from 4000x3000 to 1000x750. Multiply coordinates by 4.00 to map them to the original.""" + "\"",
        "user: 1000x750 image/png",
        "tool result: 1000x333 image/png",
        FitImagesLastLine,
    ];

    private const string SignalsLastLine = """result: {"status":"completed","result":"good morning"}""";
    private const string AskAPersonLastLine = """last onWake: {"active":false}""";
    private const string WebhookLastLine = "</harness>";
    private const string ToolPollsLastLine = "onWake calls: <n>";
    private const string ParallelChildrenLastLine = "sqlite: embedded, single file";
    private const string SubagentWaitsLastLine = "subagent result: The person says yes, after 5 pm.";
    private const string ApprovalGateLastLine =
        "  result: <harness> [error] Tool call blocked: No approval within a day </harness> (quiet-hours gate asked 2 times)";
    private const string ReviewOnYieldLastLine = """["> Is it Friday?","No.","> Skip that: what is 2 + 2?","Answering the queued question instead."]""";
    private const string AfterToolsTerminateLastLine = "  tool: did step 2";
    private const string FitImagesLastLine =
        """tool result: "<harness>\n[info] Resized from 3000x1000 to 1000x333. Multiply coordinates by 3.00 to map them to the original.\n</harness>""" + "\"";
    private const string ToolRoundTranscript = """transcript: ["pi.user","pi.system","pi.assistant","pi.tool-result","pi.assistant"]""";

    private const string TurnLimitTranscript =
        """transcript: ["pi.user","pi.system","pi.assistant","pi.tool-result","pi.assistant","pi.tool-result","pi.assistant","pi.tool-result","pi.assistant","pi.tool-result","pi.assistant"]""";

    private const string SubmitInCommitRecorded = """recorded: [{"from":"ana","text":"Add a test for the build."}]""";

    private const string TestsAfterEditsLastLine = "tests: 1 passed";

    private const string TestsAfterEditsTranscript =
        """transcript: ["pi.user","pi.system","pi.assistant","pi.tool-result","pi.assistant","app.tests","pi.user","pi.assistant","pi.user","pi.assistant","pi.tool-result","pi.assistant","app.tests"]""";

    private const string TurnLimitLastLine = "continue after the answer: unanswered nothing_to_answer";

    private const string TranscriptLastLine = "                             [load earlier] 171..258";

    private const string HarnessResolved = """resolved: low ["files"] ["read"]""";
    private const string ConfigurationStored =
        """stored: {"model":{"provider":"anthropic","modelId":"claude-sonnet-4-5"},"thinkingLevel":"high","tools":["write","read"]}""";
    private const string ConfigurationReinstalled = """files reinstalled: ["read","write","grep"]""";
    private const string ExtensionStateTodos = """todos: {"items":["fix the build"]}""";
    private const string ExtensionStateSystem =
        """system messages: [{"toolsAdded":["todo"]},{"sections":{"todos":"<todos>\nfix the build\n</todos>"}}]""";
    private const string PaymentOutcome = """payment outcome: {"status":"completed","result":{"receipt":500}}""";
    private const string CodingToolsStorage = "storage: <dir>";
    private const string SubagentAnswer = "assistant: The subagent says: 2, 3, and 5.";
    private const string InboxTranscript = """transcript: ["pi.user","app.note","pi.assistant","pi.user","pi.user","pi.assistant"]""";
    // 25-compaction's last line; the read-back follows it. Pi v1.5.0 sync (area harness-options): the system prompt that ended the example
    // under Pi v1.2.0 now leads its context (#10904, see the header).
    private const string CompactionLastLine = "  user      Summarize the plan for my partner";
    private const string BobsSandbox = "bob's sandbox: from bob";
    private const string PythonConversation = "python conversation: venv: <project>/.venv";
    private const string TimedBashCalls = "timed bash calls: 2";

    private static string[] JsonModeFixture(string mode, string? version = null) => File.ReadAllLines(Path.Combine(
        [RepositoryRoot(), "tests", "PiSharp.Durable.Tests", "Fixtures", .. version is null ? Array.Empty<string>() : [version],
            $"examples-19-json-{mode}.upstream.jsonl"]));

    /// <summary>
    /// The state mode's lines of 19 (v1.5.0's 18-json.ts --state, area events), authored from the ops lines (see the file header): the first
    /// view's entries and pi.live, then for each frame the view its ops rebuild, as the entries appended since the newest seen (left out
    /// when none were) and its pi.live (left out when it has none, as JSON.stringify leaves out undefined).
    /// </summary>
    private static string[] JsonModeStateLines(string[] ops)
    {
        static JsonArrayValue EntriesOf(JsonObjectValue view) => (JsonArrayValue)view["entries"];
        static long IdOf(JsonValue entry) => (long)((JsonNumberValue)((JsonObjectValue)entry)["id"]).Value;
        static string Line(JsonValue? entries, JsonObjectValue view)
        {
            var properties = new List<KeyValuePair<string, JsonValue>>();
            if (entries is not null) properties.Add(new("entries", entries));
            if (((JsonObjectValue)view["docs"]).TryGetValue("pi.live", out var live)) properties.Add(new("live", live));
            return JsonValue.Object(properties).ToJson();
        }
        var view = (JsonObjectValue)((JsonObjectValue)JsonValue.Parse(ops[0]))["view"];
        var newest = EntriesOf(view) is { Count: > 0 } first ? IdOf(first[^1]) : 0;
        var lines = new List<string> { Line(EntriesOf(view), view) };
        foreach (var line in ops.Skip(1))
        {
            var frame = (JsonArrayValue)((JsonObjectValue)JsonValue.Parse(line))["ops"];
            view = (JsonObjectValue)DeltaApply.Apply(view, frame.Select(Op.FromJson));
            var appended = EntriesOf(view).Where(entry => IdOf(entry) > newest).ToList();
            if (EntriesOf(view) is { Count: > 0 } entries) newest = IdOf(entries[^1]);
            lines.Add(Line(appended.Count == 0 ? null : JsonValue.Array(appended), view));
        }
        return [.. lines];
    }

    /// <summary>The v1.2.0 ops of 19 without the progress commits of a partial streaming message (see the file header); what remains has as many
    /// lines as the v1.1.0 capture, which had none.</summary>
    private static string[] JsonModeOpsLines(string[] v120, string[] v110)
    {
        static bool StreamingProgress(string line)
        {
            using var document = System.Text.Json.JsonDocument.Parse(line);
            return document.RootElement.TryGetProperty("ops", out var ops) && ops.EnumerateArray().All(op =>
                op[0].GetString() == "s" && op[1].GetRawText() == "[\"docs\",\"pi.live\",\"generation\",\"message\"]");
        }
        var lines = v120.Where(line => !StreamingProgress(line)).ToArray();
        Equal(v110.Length, lines.Length, "example 19 ops: lines apart from streaming progress");
        return lines;
    }

    // 21-late-join's last line: the view's entries once the run ended (v1.5.0's 20-late-join.ts, area events).
    private const string LateJoinLastLine = """view entries: ["pi.user","pi.system","pi.assistant","pi.tool-result","pi.assistant"]""";

    // The output lines 21-late-join prints once the client joined: each committed line, from the view.
    private static IEnumerable<string> LateJoinOutput(int from, string view)
    {
        for (var n = from; n <= 10; n++)
        {
            var text = string.Concat(Enumerable.Range(1, n).Select(line => line + @"\n"));
            yield return $"{view}\"{text}\"";
        }
    }

    private const string PrintAnswer = "This directory holds the durable package sources, tests, and docs.";
    private const string CodingAgentLastLine = "bash ran in: <workspace>/app";
    private const string PlanSteps = """plan: ["Read PORT from the environment","Default to 3000"]""";
    private const string PlanModeLastLine = """system: {"sections":{"plan_mode":null},"added":["write","edit","bash"],"removed":["submit_plan"]}""";

    private const string ChatAnswer = """answer: [{"type":"text","text":"Paris."}]""";
    private const string ChatTranscript = """transcript: ["pi.user","pi.system","pi.assistant"]""";
    private const string RootPrompt =
        """{"role":"system","content":"","sections":{"preamble":"You are a coding agent. Be terse.","cwd":"<cwd>\n/repo\n</cwd>","agents_md":"<agents_md>\nRun npm run check after changes.\n</agents_md>"},"timestamp":<time>}""";
    private const string RootAfterCwdChange = "root system entries after cwd change: [" + RootPrompt +
        """,{"role":"system","content":"","sections":{"cwd":"<cwd>\n/repo/packages\n</cwd>"},"timestamp":<time>}]""";

    // What each example reads back after reopen, keyed by the example's last upstream line.
    private static readonly Dictionary<string, string[]> ExamplesReopened = new(StringComparer.Ordinal)
    {
        ["standalone conversation: {\"id\":2}"] = ["standalone conversation: {\"id\":2}"],
        ["notes at second entry: {\"text\":\"after goodbye\"}"] =
        [
            "latest notes: {\"text\":\"after goodbye\"}",
            "notes at first entry: {\"text\":\"after hello\"}",
            "notes at second entry: {\"text\":\"after goodbye\"}",
        ],
        ["parent notes after edit: {\"text\":\"after goodbye\"}"] =
        [
            "fork transcript: [\"hello\"]",
            "fork notes after edit: {\"text\":\"changed only in the fork\"}",
            "parent notes after edit: {\"text\":\"after goodbye\"}",
        ],
        ["registry: {\"agents\":{\"researcher\":{\"conversationId\":4,\"requestId\":\"researcher:first-message:3\"}}}"] =
        [
            "supervisor task: 3 example.supervisor",
            "child conversation: {\"id\":4,\"owner\":{\"conversationId\":2,\"taskId\":3}}",
            "registry: {\"agents\":{\"researcher\":{\"conversationId\":4,\"requestId\":\"researcher:first-message:3\"}}}",
        ],
        ["listener calls: 2"] = ["watch baseline: {\"text\":\"observed asynchronously, folded!\"}"],
        [HarnessResolved] = ["root: 1 {\"text\":\"root notes\"}", "stored agent: {\"thinkingLevel\":\"low\"}"],
        // The last configure call selected exactly files and search, and cleared the tool selection.
        [ConfigurationReinstalled] =
            ["""stored: {"model":{"provider":"anthropic","modelId":"claude-sonnet-4-5"},"thinkingLevel":"high","extensions":["files","search"]}"""],
        [ExtensionStateSystem] = [ExtensionStateTodos],
        [PaymentOutcome] = [PaymentOutcome],
        [ChatTranscript] = [ChatTranscript, ChatAnswer],
        [RootAfterCwdChange] = [RootAfterCwdChange],
        [CodingToolsStorage] = CodingToolsTranscript,
        [InboxTranscript] = [InboxTranscript, "inbox: []"],
        [SubagentAnswer] =
        [
            """child conversation: {"id":13,"owner":{"conversationId":1,"taskId":12}}""",
            """parent transcript: ["pi.user","pi.system","pi.assistant","pi.tool-result","pi.assistant"]""",
            """child transcript: ["pi.user","pi.assistant"]""",
        ],
        [CompactionLastLine] = ["24 entries stored, summaries: [\"threshold\",\"threshold\",\"manual\",\"threshold\"]"],
        [BobsSandbox] = ["alice's write: Successfully wrote to note.txt", "bob's write: Successfully wrote to note.txt"],
        [TimedBashCalls] = [PythonConversation],
        [PrintAnswer] = [PrintAnswer],
        [JsonModeState[^1]] = ["""transcript: ["pi.user","pi.system","pi.assistant","pi.tool-result","pi.assistant"]"""],
        [LateJoinLastLine] = ["""transcript: ["pi.user","pi.system","pi.assistant","pi.tool-result","pi.assistant"]"""],
        [CodingAgentLastLine] = ["bash ran in: <workspace>", CodingAgentLastLine],
        [PlanModeLastLine] = [PlanSteps],
        [ReviewerTranscript[^1]] = ReviewerTranscript,
        [TranscriptLastLine] = ["stored: 258 chat entries, the newest \"line 258\""],
        [SubmitInCommitRecorded] = [SubmitInCommitRecorded],
        [TurnLimitLastLine] = [TurnLimitTranscript],
        [TestsAfterEditsLastLine] = [TestsAfterEditsTranscript],
        // Pi v1.6.0 sync: 38 through 47.
        [SignalsLastLine] = ["""task 7: {"status":"completed","result":"hi there"}""", """task 8: {"status":"completed","result":"good morning"}"""],
        [AskAPersonLastLine] =
            ["""task 7: {"status":"completed","result":{"answer":"yes"}}""", """task 8: {"status":"completed","result":{"answer":null}}"""],
        // The second run was stopped while its call was parked: it ends with the aborted call's result.
        [WebhookLastLine] =
            ["""transcript: ["pi.user","pi.system","pi.assistant","pi.tool-result","pi.assistant","pi.user","pi.assistant","pi.tool-result"]"""],
        [ToolPollsLastLine] = [ToolRoundTranscript],
        [ParallelChildrenLastLine] = [ToolRoundTranscript],
        [SubagentWaitsLastLine] = [ToolRoundTranscript],
        [ApprovalGateLastLine] =
        [
            """transcript: ["pi.user","pi.system","pi.assistant","pi.tool-result","pi.assistant","pi.user","pi.assistant","pi.tool-result","pi.assistant","pi.user","pi.assistant","pi.tool-result","pi.assistant"]""",
        ],
        [ReviewOnYieldLastLine] = ["""transcript: ["pi.user","pi.assistant","pi.user","pi.assistant","pi.user","pi.assistant","pi.user","pi.assistant"]"""],
        // The person's "stop" ended the run after the second round: no answer follows its result.
        [AfterToolsTerminateLastLine] =
            ["""transcript: ["pi.user","pi.system","pi.assistant","pi.tool-result","pi.user","pi.assistant","pi.tool-result"]"""],
        [FitImagesLastLine] = [ToolRoundTranscript],
    };

    private static IEnumerable<(string, Func<Task>)> ExamplesCases()
    {
        yield return Case("examples.memory.upstream-output", async () => Lines(await RunExamplesAsync(ExampleStorage.Memory, null), ExamplesUpstreamOutput));
        foreach (var storage in new[] { ExampleStorage.Jsonl, ExampleStorage.Sqlite })
            yield return Case($"examples.{storage.ToString().ToLowerInvariant()}.reopen", async () =>
            {
                var expected = new List<string>();
                for (var index = 0; index < ExamplesUpstreamOutput.Length; index++)
                {
                    var line = ExamplesUpstreamOutput[index];
                    expected.Add(line);
                    // An example reads back after its last line.
                    var last = index + 1 == ExamplesUpstreamOutput.Length || ExamplesUpstreamOutput[index + 1].StartsWith("== ", StringComparison.Ordinal);
                    if (last && ExamplesReopened.TryGetValue(line, out var reopened)) { expected.Add("-- reopened"); expected.AddRange(reopened); }
                }
                Lines(await RunExamplesAsync(storage, Temp("examples-" + storage)), expected);
            });
        yield return Case("examples.select-by-number", async () =>
        {
            Lines(await RunExamplesAsync(ExampleStorage.Memory, null, "02"), ExamplesUpstreamOutput[6..11]);
            await ThrowsAsync<ArgumentException>(() => RunExamplesAsync(ExampleStorage.Memory, null, "99"), "unknown example");
        });
    }

    private static async Task<string> RunExamplesAsync(ExampleStorage storage, string? root, params string[] only)
    {
        var output = new StringWriter();
        await Examples.RunAsync(storage, root, output, only, environment: _ => null);
        return output.ToString();
    }

    private static void Lines(string output, IReadOnlyList<string> expected)
    {
        var actual = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(Normalize).ToArray();
        for (var index = 0; index < Math.Max(actual.Length, expected.Count); index++)
            Equal(index < expected.Count ? Normalize(expected[index]) : "<end>", index < actual.Length ? actual[index] : "<end>", "line " + (index + 1));
    }

    // Clock and random values as placeholders. Expected lines go through the same steps, which leave the placeholders already in them alone.
    private static string Normalize(string line)
    {
        line = line.TrimEnd('\r');
        line = Regex.Replace(line, "\"timestamp\":[0-9]+", "\"timestamp\":<time>");
        line = Regex.Replace(line, "\"durationMs\":[0-9]+", "\"durationMs\":<ms>");
        line = Regex.Replace(line, "\"faux:[0-9]+:[a-z0-9]+\"", "\"faux:<api>\"");
        line = Regex.Replace(line, "\"sessionId\":\"[^\"]+\"", "\"sessionId\":\"<session>\"");
        line = Regex.Replace(line, "^cat /tmp/1gb.txt took [0-9]+ ms$", "cat /tmp/1gb.txt took <ms> ms");
        line = Regex.Replace(line, "^storage: .+$", "storage: <dir>");
        // Pi v1.6.0 sync (38 through 47): the model's tool call IDs, 40's deadline on the system clock, 41's count of wake reports.
        line = Regex.Replace(line, "tool:[0-9a-f]{12}", "tool:<id>");
        line = Regex.Replace(line, "^(wake while parked: \\{\"active\":false,\"at\":)[0-9]+", "$1<time>");
        line = Regex.Replace(line, "^onWake calls: [1-9][0-9]*$", "onWake calls: <n>");
        return Regex.Replace(line, "^bash ran in: .*/pi-durable-agent-[A-Za-z0-9]+", "bash ran in: <workspace>");
    }
}
