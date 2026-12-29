# Changelog

## [1.12.0] - 2026-12-29

Syncs PiSharp to upstream Pi and Pi Durable 1.12.0 (`v1.9.1`..`v1.12.0`).

- **Provider catalogs, protocols & `PiSharp.AI`:** Updated embedded model catalogs (`src/PiSharp.AI/Catalogs/Releases/1.12.0/`, 44 providers: 1,767 chat, 92 image, 122 classifier entries), added `BedrockServiceTier` (`flex`, `priority`), Google `SchemaEnforcementFailed` / `StrictToolSchemaUnsupported` handling and `SupportsStrictToolSchema`, OpenAI/OpenRouter/Zen/XAI/Mistral/Bedrock `compat` & reasoning/tool-call updates, `SystemOne` classifier `MaxPerRequest`, Radius (`gateway` / `defaultModel` / `credit-pool`), and `ClientIdentity` (first-party `pi.dev`/`*.pi.dev` only, preserving decisions 0004 and 0013). Updated pinned Node bridge runtime fixture (`tools/NodeBridge/runtime-fixture-1120`, `@earendil-works/pi-coding-agent@1.12.0`).
- **Model runtime, tools, CLI, TUI & Interactive:** Updated `models.json` classifier/image entries and request-header precedence, `PathInputOptions` and literal `@` paths, offline session profiles and `--offline`, Radius billing/model ranking, TUI scroll anchor and `@`-less completion, `CompactedHistoryNotice`, `ResolveLinkUrl` / `ShowLinkUrls`, adaptive render interval, and `(sub)`/`(payg)` footer. Preserved `#102`, `#104`, and `#105` security and local-model fixes.
- **Pi Durable & Env:** Updated `PiSharp.Durable*`, `PiSharp.Durable.Tools`, `PiSharp.Env`, and `PiSharp.Env.Daemon`: session commit notes (`Transaction.Note` / `Session.FollowNotes`), `GenerationHooks.OnRunEnd`, `AbortAsync` `WithdrawnInput` results, `ConversationTranscript` `Missing` gap preservation, `ToolRegistration.Subject`, `read`/`bash`/`powershell`/`createCodingTools` output limits and 1 MiB program output spill reads, `resolveWriteToolPath`/`resolveReadToolPath` (`file://` URL segments), codemode `MaxOutputTokens`, `scriptOnlyHint`, deadline task and nested call parking (`NestedStatusWatch`), untagged section key validation, `EnvPaths`, `stagedWrite`, timeout exit reporting (`ExecutionExited`), and discriminated `TerminalForeground`. Preserved the Chord v1 peer protocol (decision 0024).

## [1.9.0.3] - 2026-12-18

Fixes the 35 findings of a whole-project security review of 1.9.0.2 ([#102](https://github.com/jkelly/PiSharp/pull/102), [#104](https://github.com/jkelly/PiSharp/pull/104)). The compatibility baseline remains Pi 1.9.0.

- Command allow-lists read bash and PowerShell quoting. A command with anything the parser does not model, such as a redirection, a comment or a substitution, matches only an exact rule. Windows command lookup searches PATH only, never the current folder.
- PiSharp Desktop asks every time before a tool reaches its data folder, in every access mode. An app session key gates approvals, looser access modes, trust, MCP and provider settings, and sending work to threads that run without asking. Pairing moves to v2 over HTTPS only, and peers decide only in sessions they started.
- PiSharp Desktop runs only a llama-server whose full path you chose. One found on PATH is offered with a **Use it** button and never run. NVIDIA GPU tools load only from the driver's folders.
- The Web Agent and Durable Web listen on loopback only and need a per-start access code: open them with `--open` or the printed link.
- The Pi runtime installs from an embedded lockfile with install scripts off. ripgrep and fd downloads are checked against pinned SHA-256 hashes. Agent and session folders are owner-only on Unix.
- Releases carry an SBOM, `SHA256SUMS` and signed build provenance.

**Upgrading:** older versions can't pair with this one. Scripts and outside MCP clients can no longer drive Full-access or allow-list Desktop threads. If you left the llama-server path blank, click **Use it** once on the Local models page.

## [1.9.0.2] - 2026-12-11

- Backported llama.cpp thinking levels and pending tool namespaces from [Pi 1.10.0](https://github.com/earendil-works/pi/tree/23b38e60d3506a7fefc2b31db65e680f4d7a8350). The overall compatibility baseline remains Pi 1.9.0.
- Loaded and sleeping models advertise their template efforts. Unloaded presets keep the last known mapping without loading the model. Older templates retain the on/off switch.
- Code mode can call a tool while its MCP server connects. Named lookups wait for the relevant namespace for up to one minute. Broad searches report which namespaces are still connecting.
- Durable records pending namespaces and structured results across registry changes. Tool task records migrate to version 5. Finish in-flight code mode scripts before upgrading because the sandbox replay format advances to version 3.

## [1.9.0.1] - 2026-12-11

Adds OpenAI **GPT-6.3 Astra** (`gpt-6.3-astra`) to PiSharp's reviewed model catalog across all 9 supporting providers while preserving the byte-pinned `1.9.0` upstream catalog shards.

- Added post-1.9.0 reviewed catalog bundle `src/PiSharp.AI/Catalogs/reviewed-2026-12-11.json` layered in `ReviewedModelCatalog` over `CurrentModelCatalog`, making `GPT-6.3 Astra` available across `openai`, `openai-codex`, `azure`, `openrouter`, `github-copilot`, `cloudflare-ai-gateway`, `opencode`, `amazon-bedrock` (`global`, regional, and `us`), and `vercel-ai-gateway`.
- Configured `GPT-6.3 Astra` with its 1.05M context window (272k short-context default on `openai` and `openai-codex` with `>272k` long-context tier), 128k max output, and `$8`/`$40` per million input/output pricing (`$0.40` cache read, `$10` cache write; `$16`/`$60`/`$0.80`/`$20` above 272k).
- Updated `CopilotCatalog` to include reviewed `github-copilot` chat models so `gpt-6.3-astra` is recognized by Copilot login and catalog filtering.

## [1.9.0] - 2026-12-10

Syncs PiSharp to upstream Pi and Pi Durable 1.9.0.

- Updates embedded model catalogs (`PiSharp.AI/Catalogs/Releases/1.9.0/`) to `@earendil-works/pi-ai@1.9.0`, adds the Google Interactions SSE transport & error classifier (`PiSharp.AI.Protocols.GoogleInteractions`), permanent retry policy entries, and updates the pinned extension runtime fixture (`tools/NodeBridge/runtime-fixture-190`). Google AI Ultra plan (`google-ai-ultra`) authentication is blocked and marked as not approved by Google (only Google-approved harnesses are permitted, and PiSharp is not approved by Google).
- Adds model `rank` and `label` fuzzy-search penalty sorting across `ModelResolver`, `ModelListing`, `ModelSelector`, and `ScopedModelsSelector`, `LLAMA_BASE_URL`/`LLAMA_API_KEY` environment fallback and `LlamaModelKindHelper` preset/cache/draft classification, malformed `keybindings.json` load error reporting, package autoload delta update skipping, unified `api()` discovery in `codemode` with `DefaultInlineBudget = 0`, `ReferenceError` / dotted-call / loose member resolution hints in `codemode-prelude.js`, non-declarable MCP tool demotion, `ServerSummary` heading line skipping, and `400 Bad request` callback handling.
- Updates Pi Durable (`PiSharp.Durable*`, `PiSharp.Durable.Tools`, `PiSharp.Chord`, `PiSharp.Env`) to upstream `pi-durable@1.9.0`: `LiveDoc` v4 (`StartRetry` migration `from = at`), minimal slot-preserving `PlanSystemEntry` & `PiAiTranscript.GetToolStateChanges`, `pi.*` caller input entries, built-in task identity refusal in `PrepareHookTasks`, `bool` secondary indexes in `PiSharp.Chord`, and `IdentityAgent` / `ControlPath` / strict host-key flags in `PiSharp.Env.Ssh`.

## [1.8.0] - 2026-12-09

Syncs PiSharp to upstream Pi and Pi Durable 1.8.0.

- Updates the embedded model catalogs and provider protocols (`PiSharp.AI`) to the `1.8.0` baseline, adds Bedrock throttling retry classification and OpenAI Completions indexed `reasoning_details` separation, and adds the pinned `@earendil-works/pi-coding-agent@1.8.0` extension runtime fixture (`tools/NodeBridge/runtime-fixture-180`).
- Updates CLI, TUI, MCP 2026-07-28 parity, and codemode bindings (`mcp.schema.json`, keybindings defaults inventory, `let tools` and `sessionId` host bindings, and `terminal-lost` crash reporting).
- Updates Pi Durable (`PiSharp.Durable*`, `PiSharp.Env`) to upstream `pi-durable@1.8.0`: SQLite schema v3 JSON/indexed columns and migrations, `JsonlStorage` buffered writes with `flushDir`, session view sliding window cleanup and child session ID propagation, and local/SSH filesystem/watch/terminal alignment while preserving the Chord v1 peer protocol.
- Adds an Inno Setup 6 Windows installer (`PiSharp.Desktop-win-x64-<version>-setup.exe`, alongside the portable zip) and embedded multi-resolution application icon (`PiSharp.ico`) for **PiSharp Desktop**, with per-user default installation (optional all-users mode), Start Menu and Desktop shortcuts, Apps & Features uninstaller with autostart cleanup, and end-to-end CI install/smoke/uninstall verification.

## [1.7.0.7] - 2026-12-09

Adds external coding-agent harnesses (Google Antigravity ACP, OpenAI Codex `app-server`, and Anthropic Claude Code `stream-json`), connected-only scrollable model pickers with live model & per-model effort discovery, Claude Code plan-review and permission approval bridging, and updated PiSharp Desktop website documentation ([#93](https://github.com/jkelly/PiSharp/pull/93)).

- Added `PiSharp.Harnesses` (decision 0022) and **Settings › Harnesses** in PiSharp Desktop to run interactive threads on locally installed, unmodified `agy acp` (ACP v2 preview with v1 fallback), `codex app-server` (JSON-RPC 2.0), and `claude` (`stream-json` NDJSON) CLIs with persisted transcripts, session resume, git worktrees, and right-hand Diff/Terminal/Git panels.
- Updated the **Provider | Model** picker in the composer and **New thread** dialog to list only connected built-in providers and available external harnesses, added bounded scrolling, and automatically discovered live model catalogs and per-model effort levels (`off`, `minimal`, `low`, `medium`, `high`, `xhigh`, `max`, `ultra`) from each CLI.
- Fixed Claude Code permission prompting (`--permission-prompt-tool stdio` always enabled), synced thread Access and Plan mode changes live with running harness sessions, and bridged Claude Code's `ExitPlanMode` and `AskUserQuestion` control requests to PiSharp Desktop's native **Plan ready for review** and **Question** cards via `POST /v1/desk/threads/{sessionId}/interactions/{taskId}`.
- Added the [Desktop external harnesses](https://pisharp.ai/docs/guides/desktop-harnesses/) website guide and updated the Desktop documentation to cover external harnesses, custom providers, local GGUF GPU models, and networked peers.

## [1.7.0.6] - 2026-12-07

Adds custom provider management, a local GGUF runner with GPU memory management, networked PiSharp instance peering with remote GPU sharing, and full per-model effort/thinking levels (`off` through `max`) ([#91](https://github.com/jkelly/PiSharp/pull/91)).

- Added **Settings › Custom providers** and `/v1/desk/custom-providers/*` routes in PiSharp Desktop with presets for OpenAI Chat Completions, OpenAI Responses, Azure OpenAI Responses, Azure Foundry Chat, and llama.cpp, plus built-in Azure account settings and `apiKeyHeader` support.
- Added **Settings › Local models** with pure-C# GGUF v2/v3 inspection, NVML / `nvidia-smi` / DXGI GPU telemetry, VRAM estimation & self-calibration, managed `llama-server` co-residency, LRU idle eviction & pin protection, `64k`–`1M` context presets gated by model max context, and auto-allowed `desk_gpu_status` / `desk_llama_*` tools.
- Added **Settings › Network** and title-bar Host Switcher with opt-in pinned HTTPS peering, single-use 6-digit pairing codes, scoped per-client tokens, UDP multicast LAN discovery, multi-host proxy, headless `pisharp durable serve` support, shared remote GPU models (`peer-<slug>`), and `peer_*` tools.
- Enabled all 7 canonical thinking levels (`off`, `minimal`, `low`, `medium`, `high`, `xhigh`, `max`) end-to-end across `PiSharp.Durable.Client`, `PiSharp.Durable.Hosting`, `GET /v1/desk/models`, local/remote GGUF `reasoning_effort`, and dynamic per-model Desktop pickers with automatic clamping.

## [1.7.0.5] - 2026-12-05

Omits `max_completion_tokens` / `max_tokens` / `max_output_tokens` on custom `models.json` OpenAI models when `maxTokens` is unset and honors `compat.supportsMaxOutputTokens` on `openai-completions` ([#89](https://github.com/jkelly/PiSharp/pull/89)).

- Added `compat.supportsMaxOutputTokens` support to `CompletionsKeyAuthRequestOptions` and `CompletionsKeyAuthRequestFactory` so setting `compat.supportsMaxOutputTokens: false` omits `max_completion_tokens` / `max_tokens` across regular, compaction summary, and Simple `openai-completions` requests.
- Automatically synthesized `compat.supportsMaxOutputTokens = false` for custom `models.json` `openai-completions` and `openai-responses` entries that omit `maxTokens` (while retaining the `16384` metadata default for catalog and compaction calculations).
- Preserved explicit output limits when `maxTokens` is configured directly or via `modelOverrides`, when `compat.supportsMaxOutputTokens: true` is specified, and for built-in catalog models and `anthropic-messages`.

## [1.7.0.4] - 2026-12-04

Fixes `openai-completions` turns terminating mid-stream past 4,096 streamed chunks and preserves transport retry classification across compaction summarization calls ([#86](https://github.com/jkelly/PiSharp/pull/86)).

- Raised `OpenAICompletionsWireOptions` defaults to `MaximumChunks = int.MaxValue` and `MaximumChunkCharacters = PiRequestBudget.StreamCharacters`, matching all other native protocols so long reasoning, text, and tool-call turns no longer stop with `"Completions stream did not complete."`.
- Preserved `IsRetryableTransportFailure` across `NativeDurableModels.CompleteSimpleAsync` and durable `Compaction.SummarizeAsync` so transient sanitized connection drops retry cleanly.
- Carried `IsRetryableTransportFailure` through `TransportSessionSummaryGenerator` and `PersistentAgentSession.RetrySummaryAsync` so classic compaction retries transient sanitized transport drops as well.

## [1.7.0.3] - 2026-12-04

Fixes unsupported thinking-level crashes on custom `openai-completions` models and improves `RpcHostFailed` crash diagnostics ([#83](https://github.com/jkelly/PiSharp/issues/83)).

- Custom `models.json` `openai-completions` models with conflicting `thinkingLevelMap` metadata (such as `off: null` with `compat.supportsReasoningEffort: false`) degrade cleanly instead of crashing startup with `RpcHostFailed`.
- Lazy, deferred, summary, and resolved live transports clamp requested thinking levels to the bound transport's supported capabilities.
- Configuring thinking levels or reloading catalogs over a diverged branch model or narrowed model capabilities keeps the active model and clamps smoothly instead of failing.
- Unhandled `RpcHostFailed` and `CleanupFailed` errors now record entries in `crashes.json` for `/bug`, and interactive mode flushes early startup host diagnostics to `stderr`.

## [1.7.0.2] - 2026-11-30

PiSharp Desktop, an experimental Windows app for running agent threads and scheduled Agent Tasks on Pi Durable, ships as `PiSharp.Desktop-win-x64-1.7.0.2.zip` on the GitHub release. It is not a NuGet package. See the [desktop guide](https://pisharp.ai/docs/guides/desktop/).

- `pisharp durable tasks` lists, creates, previews, runs, pauses and cancels scheduled Agent Tasks on a durable device.
- ChatGPT (Codex) replies over WebSocket that call a tool now continue the turn.
- The durable server and web relays no longer stall a stream when a single event is larger than the backlog limit.

## [1.7.0.1] - 2026-11-28

The `pisharp durable` editor now has the same autocomplete popup as interactive mode. Type `/` to list its commands and `@` to complete file paths. `/model <provider/model>` sets the model directly. Like interactive mode, `@` uses fd and downloads it unless `PI_OFFLINE` is set.

## [1.7.0] - 2026-11-28

Synced to Pi and Pi Durable 1.7.0.

- Terminals supporting OSC 7577 can resume a session with its agent directory and startup restrictions. Use `--agent-dir <directory>` to select a profile.
- The CLI now uses the 1.7.0 model catalog and extension runtime. Image generation accepts aspect ratio and size options. Image and classifier usage can include reasoning and image output tokens.
- The experimental Durable API exposes tagged tool parks, hook results, storage commit results and signal states. Inside a transaction, use `AdmitAsync(tx, draft)`. Ordinary submissions still use `SubmitAsync(draft, context)`.
- Transcript notices can be configured separately for cache misses, cache warming, compaction costs and dropped reasoning. The CLI no longer sends install telemetry.

## [1.6.0.2] - 2026-11-27

Fixed interactive startup on Apple Silicon by reading the terminal dimensions through .NET.

## [1.6.0.1] - 2026-11-23

PiSharp 1.6.0.1 is a C#-only patch release on the unchanged Pi v1.6.0 and Pi Durable 1.6.0 baseline. All 31 packages (29 libraries, `PiSharp.Cli`, and `PiSharp.Templates`) are available on NuGet. It graduates seven Tier-1 `[Experimental]` diagnostic IDs to stable, completes Durable 1.6.0 host/workflow wiring and storage indexing, fixes transport retry classification, and trims the CLI tool archive. See the [release notes](https://github.com/jkelly/PiSharp/blob/main/docs/release-notes/1.6.0.1.md) and [publication evidence](https://github.com/jkelly/PiSharp/blob/main/AI_DOCS/release-1.6.0.1-publication-results.md) for full details and validation boundaries.

### Ecosystem, telemetry, and API graduation

- **`PiSharp.Extensions.AI`:** new library bridging PiSharp transports and embeddings with `Microsoft.Extensions.AI` (`PiChatClient : IChatClient`, `PiEmbeddingGenerator`, `ChatClientTransportAdapter : IChatTransport`, and DI helpers). See [Microsoft.Extensions.AI](https://pisharp.ai/docs/embed/extensions-ai/).
- **`PiSharp.Templates`:** new `dotnet new` template package providing `pisharp-agent`, `pisharp-extension`, and `pisharp-workflow`. See [Project templates](https://pisharp.ai/docs/embed/sdk/#project-templates).
- **`DiagnosticsTelemetry`:** zero-dependency opt-in `ActivitySource` and `Meter` adapter in `PiSharp.Telemetry` passing all 11 conformance groups. See [Telemetry](https://pisharp.ai/docs/embed/telemetry/).
- **Tier-1 `[Experimental]` graduation:** removes `[Experimental]` from `PISHARP_SCHEMA001`, `PISHARP_IDENTITY001`, `PISHARP_TIERS001`, `PISHARP_AI001`, `PISHARP_AUTH001`, `PISHARP_EXEC001`, and `PISHARP_TOOLSEARCH001` ([Decision 0017](https://github.com/jkelly/PiSharp/blob/main/docs/decisions/0017-experimental-graduation-tier1.md)).

### Durable, runtime parity, and packaging

- **Durable 1.6.0 end-to-end wiring:** adds HTTP/device/web signal delivery, `SubmissionDraft.Notify` and `OnAbort: keep`, opt-in `FitImages`, `imageUnsupportedByModel` and `YieldAnswer` rendering, and signal-based `WaitForSignal` workflow pauses in `PiSharp.CustomAgents`.
- **Storage performance:** adds byte-offset indexing with a bounded LRU cache to `JsonlStorage` and SQLite group commit coalescing to `ChordStore`.
- **Transport retries and tools:** retries transient connection drops across OpenAI Completions, Anthropic Messages, Google Generative AI / Vertex, and Mistral Conversations while keeping sanitized error messages unchanged ([Decision 0016](https://github.com/jkelly/PiSharp/blob/main/docs/decisions/0016-transport-retry-classification.md)); adds a native PowerShell tool, brings `FindTool` anchoring into parity with `PiFindTool`, and wires native C# extension overrides (`omitReplacedExtensions`) plus `/reload` diagnostics.
- **Packaging and release tooling:** strips native `.pdb` files and unused RID native assets from `PiSharp.Cli` (enforced under an 80 MiB budget), adds standalone archive + Homebrew/Scoop/Winget manifest builders, and adds automated post-publish verification for all 31 packages.

## [1.6.0] - 2026-11-23

PiSharp 1.6.0 ports Pi v1.6.0 and Pi Durable 1.6.0. All 28 libraries and the CLI are available on NuGet. See the [release notes](https://github.com/jkelly/PiSharp/blob/main/docs/release-notes/1.6.0.md), [source applicability map](https://github.com/jkelly/PiSharp/blob/main/compatibility/sync-1.6.0-applicability.json) and [publication evidence](https://github.com/jkelly/PiSharp/blob/main/AI_DOCS/release-1.6.0-publication-results.md) for validation scope and limitations.

### Changes by area

- **Models:** the complete exact Pi 1.6.0 catalog: 43 providers and 1,853 entries (1,698 chat, 74 image, 81 classifier), with 129 additions, 49 removals and 651 changes. It adds GPT-6.2 Astra and GPT-6.2 Sol. The four Qwen Token Plan providers use the current gateways, the Team names and a key variable per plan.
- **Providers:** retries for socket error codes, closed connections and the Codex 60-minute connection limit; strict tool schemas only where they are safe (untyped schema nodes, Mistral, GitHub Copilot); the Codex request shape of Pi 1.6.0; `openai_input_transformations` diagnostics; Anthropic message threads by endpoint; a Google `CONTINUATION` finish ends the turn as `length`.
- **Tools and exports:** `find` path patterns anchored at the search directory, `read` image and cancellation fixes, the end of an over-long last line of `bash` output, `pi.exec` exit codes for commands ended by a signal, and clickable terminal hyperlinks in the HTML export.
- **CLI sessions:** problems found at startup and when a session is replaced are reported once, in every mode; package installs no longer draw over the terminal UI; MCP tools loaded by `tool_search` survive resume and `/reload`; `/copy` and RPC `get_last_assistant_text` skip aborted and failed replies; a tool batch interrupted by Esc gets an `Operation aborted` result for every call.
- **Terminal UI:** read-only render output that containers reuse across frames, fullscreen scrolling that reuses earlier frames, a suspend handler for `SIGTSTP`, image fixes for overlays, Kitty redraws and Markdown, search fixes in the selectors, and a transcript notice when OpenAI drops reasoning items.
- **Durable:** signals, sleeps that wait for signals, tools that park, gates in `beforeTool`, hooks that start tasks, code-mode namespaces declared by extensions, image fitting, and examples 38 to 47.
- **Chord:** event members, call windows by trust, shared holds, column sets, named queries, lists, a commit that re-runs a live query only when it can change it, the app kit's sign-ins, client and sync fixes, and delete host data by plugin.
- **Chord admission and workers:** admission for remote contracts and routes with the `denied` failure cause, and the workers component's `Store`, `Admit`, `Incarnation`, exit ordering and `TerminalScope.On`.
- **Env, MCP and agent:** remote directory listings leave out vanished entries, the daemon keeps reading a program's output after exit while the link is backed up, and `McpCatalogPlanner.ServerSummary` gives a server's one-line summary.
- **Node extensions:** exact Pi 1.6.0 runtime packages in a version-isolated cache with `undici` 8.12.4, and fallback modules regenerated from the pinned source. Earlier caches, locks and release evidence are preserved.

### Breaking changes for C# users

- **`PiSharp.Tui`:** `IComponent.Render` returns `IReadOnlyList<string>`. Change the return type of every component, and copy render output before you change it: a `Container` returns the same list while its children are unchanged. `ITui` gains `SetSuspendSignalHandler(Action?)`, so an `ITui` implementation of your own must add it. `LayoutFrame` gains the positional member `RenderCache`, `LayoutBox.Lines` and `LayoutBox.ScrollContentLines` are `IReadOnlyList<string>`, and `TuiBase.ResolveFakeCursors` takes one.
- **Durable hooks:** `RunEndTask` and `Define.RunEndTask` are renamed `HookTask` and `Define.HookTask`, with no alias. `GenerationHooks.AfterTools` returns `Task<IReadOnlyList<HookTask>?>` and `GenerationHooks.OnYield` returns `Task<OnYieldResult?>`.
- **Durable tasks:** `SleepingTaskState.Until` and `TaskGraphState.Until` are nullable, because a sleep may wait for signals only. `Now()` is declared on `IHookApi`; `ITaskRuntime` inherits it. `Inbox.WithdrawQueuedInputsAsync` has no default reason. `IToolExecutionApi`, `IHookApi`, `ITx` and `IHarness` gain members.
- **Durable code mode:** `CodemodeNamespace` and `CodemodeToolOptions.Namespaces` are removed. Declare `Extension.Namespace` on the extension that brings the tools.
- **Durable storage:** `pi.tool` is version 4 and `pi.generation` version 3. A database written by 1.6.0 is not meant to be opened by PiSharp 1.5.2.
- **Chord app kit:** `Sessions` is renamed `SignIns`, with `EphemeralSignIns`, `SignInKind`, `SignInInfo` and `IssuedSignIn`. The cookie, contract and stored document names changed with it and there is no migration: everyone signs in again and paired devices pair again.
- **Chord options:** `TelemetryIngestOptions.Admit` is required. `ChordHttpOptions.LinksOpened` takes a third argument that closes the link. `HostError.Table` is `HostError.Query`. `IStore` gains `OnCommitted`. `Client.StartAsync` completes before the server's first script set is applied. `UploadOptions.Store` is an `ISessionSyncUploader`.
- **Chord wire:** the protocol version stays 1, but 1.5.x and 1.6.0 hosts do not interoperate over trusted links (workers and host-to-host routes), and a 1.5.x sync client refuses a remote that holds an archive slot written by 1.6.0. Update hosts and devices that share a link or a remote together.
- **Chord workers:** `ProcessWorkerOptions.Store` is required (null only for a host without a store; a store not opened by `Tables.OpenStoreAsync` is refused). `ProcessWorkerState` gains the trailing parameter `Incarnation`, which is binary-breaking. A worker's fatal error, a link lost before it was ready and a closed control pipe now show in `State` with the worker's exit, not at once, and a worker whose control pipe closes while its process lives on is killed after `CloseTimeout`.
- **`PiSharp.Tools`:** `read` no longer adds a note for a model without image input. It names the model in `details.imageUnsupportedByModel`; `ReadWriteTools.NonVisionImageNote` is obsolete.

### Behavior changes

- The default model for `openai`, `azure` and `openai-codex` is `gpt-6.2-sol`.
- A `find` path pattern is relative to the search directory: `src/*.ts` finds `src/a.ts` and no longer `pkg/src/a.ts`. Use `**/src/*.ts` to match at any depth.
- `pi.exec` reports 128 plus the signal number for a command ended by a signal, not 0. For C# extensions, a command stopped by a timeout, an abort or the output cap reads 143 on Windows, where it read 1, and 137 on Linux and macOS, where Pi reads 143. TypeScript extensions report what Pi reports.
- The llama.cpp extension connects to `http://127.0.0.1:9931` by default, not port 8080.
- The PiSharp-only ceiling of 1,000,000 output tokens is lifted, so models whose catalog limit is higher can be requested.
- `Could not restore model ...` and other problems found when a session starts or is replaced are written to stderr in print, JSON and RPC modes.
- Reasoning models on OpenAI-compatible hosts other than `api.openai.com` receive the system prompt with the `system` role.
- Mistral models receive strict tools only when `compat.supportsStrictMode` is set.
- The shared `QWEN_TOKEN_PLAN_API_KEY` and `QWEN_TOKEN_PLAN_CN_API_KEY` still work; each plan's own variable is read first.

Source changes do not establish complete upstream or all-platform parity. Most work packages ran on Windows only. Browser DOM and React, upstream applications, build tooling and example-only changes have explicit applicability dispositions.

## [1.5.2] - 2026-11-12

PiSharp 1.5.2 ports Pi v1.5.2, including v1.5.1. All 28 libraries and the CLI are available on NuGet. See the [release notes](https://github.com/jkelly/PiSharp/blob/main/docs/release-notes/1.5.2.md), [source applicability map](https://github.com/jkelly/PiSharp/blob/main/compatibility/sync-1.5.2-applicability.json) and [publication evidence](https://github.com/jkelly/PiSharp/blob/main/AI_DOCS/release-1.5.2-publication-results.md) for validation scope and limitations.

- Provider/session strict-tool fallback state, model refresh, prompt-cache settings and CLI session/input behavior.
- The complete exact Pi 1.5.2 catalog: 43 providers and 1,773 entries, with 82 additions, 21 removals and 104 changes.
- MCP OAuth/transports, schema and codemode updates, Markdown/terminal rendering and telemetry.
- Durable JSONL read-only recovery, SQLite batching, compaction and scheduler behavior.
- Chord runtime, wire protocol, host data/live queries/sync, application/hosting and publication contracts.
- Exact 1.5.2 Node extension runtime and source pins, with earlier caches, locks and release evidence preserved.

Source changes do not establish complete upstream or all-platform parity. Browser DOM/React, downloaded JavaScript execution, upstream applications and build/example-only changes have explicit applicability dispositions.

## [1.5.0.1] - 2026-11-09

PiSharp 1.5.0.1 keeps the Pi 1.5.0 baseline and adds reviewed backports and native implementations. Update with `dotnet tool update -g PiSharp.Cli --version 1.5.0.1`. See the [release](https://github.com/jkelly/PiSharp/releases/tag/v1.5.0.1), [updates guide](https://pisharp.ai/docs/guides/gap-updates/) and [full notes](https://github.com/jkelly/PiSharp/blob/main/docs/release-notes/1.5.0.1.md).

### New experimental source libraries

- Chord v2 host, reload, jobs, links and remote routes, plus a distinct legacy protocol-4 runtime
- Native Chord hosting: plugin generations, HTTP and process workers
- Durable.Store with real-host examples 35–37, shared storage, followed views and registry composition
- Env.Protocol and Env: framed remote filesystem/process/watch adapters, SSH bootstrap and a separately packaged native daemon; Windows PTY remains `ENOTSUP`
- Published inventory: 28 libraries plus the CLI (29 packages), including five added experimental libraries

### Corrections and tooling

- Provider schemas, histories, headers, retries, output budgets, catalog/configuration and classifier routing
- Bounded Anthropic threads and UTF-16 prepared payloads, hooks and optional captures
- Durable compaction/transaction lookup, model request options, SQLite bulk execution/telemetry and delta tracking
- Mixed-line-ending edits, bounded reads/searches, Unicode/argument handling, persisted thinking, MCP/RPC shutdown/order and hosted settings
- Shell authentication, accurate update results, macOS modifier queries and Node overlay lifecycle
- Repository evaluations, package-only consumer checks and required regression/native validation workflows

### Release preparation corrections

- Classify the awaited primary plugin-loader failure before aggregating additional fault evidence, preserving initialization versus load diagnostics
- Patch strict tools in Responses/Codex initial and incremental developer `additional_tools` declarations, rejecting malformed or ambiguous targets
- Correct Unix hosting mutex cancellation and HTTP request-target routing, and use private Unix pipe paths for native process transports
- Derive the daemon handshake version from its build so a 1.5.0.1 artifact agrees with the SSH trusted-artifact version check
- Preserve file-URL query and hash components in the Node compatibility loader so reloads retain their fresh module identity; reproduced with real Node
- Repair CI prerequisites and evidence parsing: actual strict result statuses, resolved SDK executable, integrity-pinned historical archive and required `fd` setup. These controls do not establish hosted or upstream parity

Historical pins and capture evidence remain separate from current source mappings. The [four release gates](https://pisharp.ai/docs/contribute/releasing/#four-required-validation-gates) passed for immutable release source `8144e3ea`, with additional Web and macOS checks. Qualified native daemon ZIPs are attached to the release. Explicit platform skips, experimental APIs and live-provider/SSH/physical-key limitations remain; no complete upstream or all-platform parity is claimed.

## [1.5.0] - 2026-11-05

PiSharp moves from Pi v1.2.0 to Pi v1.5.0, with the changes of Pi 1.3.0 and 1.4.0. pi-env, the rest of Chord and pi-evals follow in experimental 1.5.0.x patches. Durable sessions that 1.5.0 has opened can't go back to 1.2.0.x, so copy them first if you may need to. Update the CLI with `dotnet tool update -g PiSharp.Cli`. Full notes are in the [release notes](https://github.com/jkelly/PiSharp/blob/main/docs/release-notes/1.5.0.md).

### Breaking changes

- Every PiSharp package depends on the other PiSharp packages at exactly its own version (`[1.5.0]`), so reference them all at the same version
- Tool arguments are validated as JSON Schema with pi-schema, not with TypeBox, and error texts follow pi-schema's
- `CompletionsSimpleOptions.TelemetryContext` is replaced by `Telemetry`, and `SessionSummaryRequest.MaximumOutputTokens` is `double?`
- The model catalog is pi-ai 1.5.0's. When no model is selected, `openai` and `github-copilot` default to `gpt-6.1-sol`
- Resuming a session restores its active tools, and code mode runs at most two workers per process (`PI_CODEMODE_MAX_WORKERS`)
- The durable packages follow `pi-durable` v1.5.0: getters became watches, agent events are gone and custom storages commit batches. SQLite stores move to schema version 2 and records to new versions, which 1.2.0.x can't continue

### New (experimental)

- `PiSharp.Telemetry` (`PISHARP_TELEMETRY001`), a port of pi-telemetry. It has no exporter, and nothing is recorded unless you pass a telemetry context
- The pi-schema port, `PiSharp.Contracts.Schema` (`PISHARP_SCHEMA001`)
- Durable: sleep and wake, group commit, read caches, `GenerationHooks.BeforeProviderRequest` and turn limits
- New APIs for client identity, streaming tool-call arguments, `pi.exec()` output limits, extension UI, code mode workers, `tool_search` and the TUI, each under its own experimental id

### New features

- GPT-6.1 Terra in the `openai`, `azure` and `openai-codex` catalogs
- `pisharp update` can run your own update command (`selfUpdateCommand`, `PI_SELF_UPDATE_COMMAND`); it checks NuGet, never pi.dev
- `sessionShareDestination` chooses where `/share` uploads, and `pisharp mcp login -l` and `logout -l` act on a project server
- Requests carry Pi 1.5.0's user agent and attribute nothing to Pi; MCP's `auto` client registration registers dynamically and never presents a Client ID Metadata Document
- TypeScript extensions still run against the Pi 1.2.0 packages, with `undici` overridden to 8.12.3

### Fixed

- A deferred MCP server reached through `tool_search` no longer hangs a prompt
- On Linux and macOS, a missing executable or working directory fails with `ENOENT` before launch, as on Windows
- A durable sleep that came due between a scheduler pass and its wake no longer sleeps forever
- Nested durable tool calls abandoned at a restart settle in call order
- A durable host observer's commit at a child task's end is stored before its parent's end, even on a busy thread pool
- An `ask_user_question` retired before its wait starts ends as retired instead of failing

## [1.2.0.2] - 2026-11-01

A C#-only release on the Pi v1.2.0 baseline. It releases PiSharp's media tools, service tiers and custom agents as experimental, and fixes bugs in `pisharp`. Update the CLI with `dotnet tool update -g PiSharp.Cli`. Full notes are in the [release notes](https://github.com/jkelly/PiSharp/blob/main/docs/release-notes/1.2.0.2.md).

### New (experimental)

- Media: generate images, video, speech and music, transcribe audio, embed and rerank text, and ask decision models. The library is `PiSharp.AI.Media` (`PISHARP_MEDIA001`), and the tools are in `pisharp durable`. Paid results are saved, so a crash never pays twice
- Service tiers: `--tier`, `/tier` and the `serviceTier` setting choose `auto`, `normal`, `economy`, `priority`, `fast` or `ultrafast` capacity on OpenAI, OpenRouter, Anthropic, Codex and Google (`PISHARP_TIERS001`). Without a tier, nothing changes
- Custom agents: three new packages, `PiSharp.CustomAgents`, `PiSharp.CustomAgents.JavaScript` and `PiSharp.CustomAgents.Scripting`, for typed workflows, agent teams, subagents and dynamic tools on the durable harness (`PISHARP_AGENTS001`)
- `pisharp durable`: the `ask_user_question` tool, plan mode (`/plan`), `--help`, and `pisharp durable serve`, which runs this machine as a durable device on `127.0.0.1:4780`, with device commands listed by `pisharp durable help`
- The tool now needs the ASP.NET Core runtime, which the .NET SDK includes
- Everything here may change in any release

### Fixed

- `write` is no longer capped at 64 KiB
- Codemode scripts no longer see model `headers`, which can hold API keys
- Closing an MCP server no longer fails another server, a prompt or an `/mcp` action at the same moment, and a session that ends while a stdio server starts exits cleanly
- The first key after `/new` reaches the editor, and print and RPC mode no longer hang at exit when an extension command starts a run
- `pisharp session --help`, `pisharp durable --help` and `--service-tier` in the help

## [1.2.0.1] - 2026-10-16

A C#-only release on the Pi v1.2.0 baseline that adds the experimental durable port. Update the CLI with `dotnet tool update -g PiSharp.Cli`. Full notes are in the [release notes](https://github.com/jkelly/PiSharp/blob/main/docs/release-notes/1.2.0.1.md).

### New (experimental)

- `pisharp durable [--continue]`: an agent whose sessions survive a crash. Every step is saved to SQLite before it is shown, and reopening a session finishes the interrupted turn. Listed in `pisharp --help` as experimental; its sessions are separate from ordinary ones
- `PiSharp.Durable`, `PiSharp.Durable.Tools` and `PiSharp.Durable.Sqlite` on NuGet, a port of Pi's `pi-durable` v1.2.0. Their API is marked `[Experimental("PISHARP_DURABLE001")]`; suppress that diagnostic to use them
- If a durable session's lock is lost (removed, or taken over by another process), the session fails at once and saves nothing more
- The command, the session format and the library API may change in any release

## [1.2.0] - 2026-10-15

PiSharp moves to Pi v1.2.0. Update the CLI with `dotnet tool update -g PiSharp.Cli`. The full notes are in the [release notes](https://github.com/jkelly/PiSharp/blob/main/docs/release-notes/1.2.0.md).

### Breaking changes

- `before_agent_start` also fires for runs started by `pi.sendMessage(..., { triggerTurn: true })`; check the event's `messageType` (`user` or `custom`).
- While a run starts the session is busy: `pi.sendUserMessage()` needs `deliverAs`, and the native `sendUserMessage` without `DeliverAs` fails instead of steering.
- `models.json`, keybindings and themes are validated with Pi's published schemas; themes are validated strictly at startup too.
- `pisharp mcp list --json` reports `resources: true` instead of resource counts.
- A codemode `// @options:` line must be the first line of the script.
- `claude-sonnet-4-5` has a 200,000-token context window in the model catalog.

### New features

- Per-key OpenRouter model lists, with the key's context size, max output and prices
- `$schema` in `settings.json`, `models.json`, `keybindings.json` and themes
- Tools declare which tools they reach; MCP waits only for the servers a call may reach, and namespaces have aliases
- Codemode declarations show input constraints, and codemode rows show elapsed and total time
- `PI_CLIPBOARD_OSC52=1` sends copies to remote clipboards
- TypeScript extensions run against the Pi 1.2.0 packages

### Fixed

- Mistral long streams, Anthropic strict-tool rejections, OpenRouter router-model prices and "The upstream provider returned an error" retries
- Print mode warns and exits 1 on a truncated response, and no longer exits 1 when a command's triggered run is still starting at exit
- Symlinked `AGENTS.md` in worktrees, `~` in resource patterns, and `auth.json` locks on Windows
- MCP structured content, resources at connect, calls after an OAuth refresh and the `iss` check
- Terminal wheel scrolling over overlays, colour replies, Herdr images and shifted-symbol bindings
- `tool_search` ranks words with a dotted capital I (`İstanbul`) as Pi does

## [1.1.0.7] - 2026-10-14

A C#-only patch on the Pi v1.1.0 baseline. Update the CLI with `dotnet tool update -g PiSharp.Cli`. Full notes are in the [release notes](https://github.com/jkelly/PiSharp/blob/main/docs/release-notes/1.1.0.7.md).

### Fixed

- On Apple Silicon Macs, a command given standard input (such as `bash -s`) no longer hangs waiting for input that never ends
- Two PiSharp processes can no longer both take the lock on `settings.json` or `trust.json` and overwrite each other's changes; the lock also works in folders whose path is longer than 260 characters on Windows

## [1.1.0.6] - 2026-10-11

A C#-only patch on the Pi v1.1.0 baseline. Update the CLI with `dotnet tool update -g PiSharp.Cli`. Full notes are in the [release notes](https://github.com/jkelly/PiSharp/blob/main/docs/release-notes/1.1.0.6.md).

### Fixed

- On macOS, a bash command that timed out or was aborted while it had background children no longer fails the whole run with "RPC host cleanup failed"
- A prompt sent while the previous turn is still settling waits for it and then runs, as in Pi, instead of failing with "Session is settling"
- A codemode script could finish and never return its result (about one run in ten on Linux); it now always settles
- An MCP server still connecting when a session ends is no longer reported as a failed connection

### Performance

- Streaming long responses from OpenAI-compatible and Mistral providers uses roughly 40% less peak memory in offline benchmarks, and sessions and the interactive view do less repeated work per update

### Other

- PiSharp is now tested on macOS arm64 (Apple Silicon) in CI, alongside Linux and Windows

## [1.1.0.5] - 2026-10-10

A C#-only patch on the Pi v1.1.0 baseline. 1.1.0.4 was tagged but never published; its changes ship here. Update the CLI with `dotnet tool update -g PiSharp.Cli`. Full notes are in the [release notes](https://github.com/jkelly/PiSharp/blob/main/docs/release-notes/1.1.0.5.md).

### Fixed

- The interactive startup header says PiSharp and shows PiSharp's own version (for example `v1.1.0.5`) instead of Pi's package version, and the onboarding line names PiSharp
- A session whose messages hold a lone UTF-16 surrogate (from a prompt or a tool result) no longer fails its run when auto-compaction checks the context size; the estimate counts it as Pi's `text.length` does
- Extensions receive `agent_settled` before RPC and JSON clients do, as in Pi, so a client that exits on `agent_settled` no longer races the extensions' handlers
- Settings reloads read `settings.json` under its lock, so a reload during a settings write no longer sees an empty file and falls back to default settings

## [1.1.0.3] - 2026-10-10

A C#-only patch on the Pi v1.1.0 baseline that fixes the `/clear` crash ([#5](https://github.com/jkelly/PiSharp/issues/5)) and closes most of the differences 1.1.0.2 left open. Update the CLI with `dotnet tool update -g PiSharp.Cli`. Full notes are in the [release notes](https://github.com/jkelly/PiSharp/blob/main/docs/release-notes/1.1.0.3.md).

### Behaviour changes

- Auto-compaction is on by default in every mode, read from the `compaction` settings, as in Pi.
- OpenAI Codex tries a WebSocket first and compresses server-sent-event requests with zstd, as in Pi. Set `transport` to `sse` to stay on server-sent events.
- Print mode recovers from "prompt is too long" by compacting, and exits 0.
- RPC and print setters (`set_auto_compaction`, `set_auto_retry`, `set_steering_mode`, `set_follow_up_mode`) save to the global `settings.json`, as Pi does.
- `AZURE_OPENAI_RESOURCE_NAME` is taken as Pi takes it: any name, read as part of a URL.

### Fixed

- `/clear` and `/new` no longer crash on models whose thinking can't be turned off; thinking levels are clamped everywhere Pi clamps them ([#5](https://github.com/jkelly/PiSharp/issues/5))
- Failed RPC commands answer with the real error message instead of "RPC command failed."
- The interactive footer's cost, tokens and context usage update after every turn
- `agent_settled` arrives before the command's response, and an extension's `triggerTurn` starts its turn at once
- Shell start failures report Node's spawn errors; `bash` stays registered without a shell, as in Pi
- Compaction, fork and tree-navigation failures carry Pi's texts

### New features

- Built-in extensions (`mcp`, `llama.cpp`, `codemode`, `tool-search`) can be turned on and off: `builtin:` entries in `extensions`, `pisharp config`, `-e builtin:<name>`
- The llama.cpp provider, `/llama` and Pi's [llama.cpp guide](https://pisharp.ai/docs/guides/llama-cpp/)
- Native C# extensions can register classifier and image providers
- `ctx.ui.setTheme` switches the theme
- Packages loaded with `-e` add their skills, prompt templates and themes
- The OpenAI Codex WebSocket transport and zstd request compression
- Pasting from the X11 clipboard without `xclip` or `xsel`
- Lone surrogates, fractional token counts and 1,000 levels of JSON nesting are carried as Pi carries them, and the Pi command line's size bounds are JavaScript's string limit

### Known differences

- See [Parity](https://pisharp.ai/parity/) for what still differs from Pi.

## [1.1.0.2] - 2026-10-09

A C#-only patch on the Pi v1.1.0 baseline that ports the rest of Pi v1.1.0. Update the CLI with `dotnet tool update -g PiSharp.Cli`. Full notes are in the [release notes](https://github.com/jkelly/PiSharp/blob/main/docs/release-notes/1.1.0.2.md).

### Breaking changes

- `pisharp` takes Pi's command line. Plain `pisharp` opens the terminal UI; `-p` and `--mode json|rpc` replace `session prompt --output`. The `session …` commands still work.
- PiSharp uses Pi's folders: settings, resources and sessions in `~/.pi/agent` and `.pi`, behind project trust.
- On the Pi command line, tools follow the `pi` tool policy: any path, any command. `--tool-policy explicit` restores exact grants.
- `!command` values in `auth.json`, `models.json` and `settings.json` run, as in Pi.
- Discovered TypeScript extensions run in your Node, with your permissions, as in Pi.

### New features

- Every chat API and provider in Pi 1.1.0, including Bedrock, Codex, Copilot and Cloudflare, with `/login` for each
- `--model` patterns, `--models`, `--list-models`, `models.json` and the startup catalog refresh
- Classifier and image models
- Codemode, on the Jint engine
- `read` returns images
- Interactive mode on Windows, Linux and macOS, with every slash command, themes and settings
- Sessions in Pi's folder and format, byte for byte, with `--continue`, `--resume`, `--fork`, `/name`, `/session`, HTML export and `/share`
- Every JSON and RPC event, SIGTERM and SIGHUP
- MCP: project `.pi/mcp.json`, resource tools, `/mcp`, and `tool_search` as in Pi
- Pi's TypeScript extensions and packages, on Pi's own npm packages, and `pisharp install|remove|update|list|config`
- Native C# extensions loaded from Pi's extension folders

### Fixed

- Long sessions: no more failures past 256 or 1,024 messages
- Prompts sent right after `agent_settled` are accepted
- Gemini tool calls without a name are recorded, as in Pi
- `/bug` opens a PiSharp GitHub issue; the update check uses NuGet

### New dependencies

- SkiaSharp (images), Jint and Acornima (codemode). Pi's npm packages are installed on first extension use.

### Known differences

- See [Parity](https://pisharp.ai/parity/) for the remaining differences from Pi.

## [1.1.0.1] - 2026-10-08

A C#-only patch on the Pi v1.1.0 baseline. Update the CLI with `dotnet tool update -g PiSharp.Cli`. Full notes are in the [release notes](https://github.com/jkelly/PiSharp/blob/main/docs/release-notes/1.1.0.1.md).

### Fixed

- MCP tools can be called. 1.1.0 declared them but refused every call. Servers you configure in `mcp.json` are trusted, as in Pi.

### New features

- `tool_search`, ported from Pi: BM25 search that loads deferred tools for the next call
- MCP servers with `deferred` exposure now connect, reachable through `tool_search`

## [1.1.0] - 2026-10-08

PiSharp moves to Pi v1.1.0, covering Pi v0.99.2 through v1.1.0. Update the CLI with `dotnet tool update -g PiSharp.Cli`. The full notes, including migration steps, are in the [release notes](https://github.com/jkelly/PiSharp/blob/main/docs/release-notes/1.1.0.md).

### Breaking changes

- The Azure provider id is now `azure` (was `azure-openai-responses`). Update `auth.json`, `models.json` and `settings.json`. The `AZURE_OPENAI_*` variables are unchanged.
- MCP tool and namespace names use `_` instead of `-`.
- Unknown tool names in `--tools` and `defaultTools` are ignored, as in Pi.

### New features

- Anthropic `/login` and `/logout`, and workload identity federation
- Azure Foundry Chat Completions under the `azure` provider
- MCP: `pisharp mcp add|remove|list|login|logout`, background connection, the `mcp_servers` prompt section, OAuth hardening, `--no-mcp`
- `--tools` patterns and `+name`/`-name` modifiers
- RPC `bash` and interactive `!`/`!!` commands
- Claude Opus 5, Opus/Sonnet/Haiku 5.5 and Fable 5.1 work, with Pi's per-turn thinking effort
- Model catalog from Pi 1.1.0, including Claude Haiku 5.5, with prompt-length pricing tiers
- OpenAI grammar tools replayed with their `ctc_` ids

### Not yet included

- Codemode, `tool_search`, classifiers and image generation, planned as 1.1.0.x releases

## [0.99.1] - 2026-10-08

The first public PiSharp release, matching Pi v0.99.1. Install the CLI with `dotnet tool install -g PiSharp.Cli`.

### New features

- Native .NET 10 coding agent: interactive terminal UI, print/JSON, RPC and SDK modes
- Streaming providers: Anthropic Messages, OpenAI Completions and Responses, Azure Responses, Google Generative AI, Mistral Conversations
- Native C# extension SDK, with samples ported from Pi
- Optional Node bridge for Pi's TypeScript extensions

### Packages

- Core, frontend and extension libraries published to NuGet. See the [SDK](https://pisharp.ai/sdk/).
