# PiSharp Desktop: External Agent Harnesses (Antigravity, Codex, Claude Code)

Status: approved by the project owner on 2026-12-08; building on branch `feature/desktop`.

## Context

PiSharp Desktop ([decision 0019](0019-pisharp-desktop.md)) is a Windows workbench with projects, git worktrees, live transcripts, tool approvals, a Diff/Terminal/Git right panel, and scheduled Agent Tasks. Until now every thread ran exclusively on PiSharp's own `DurableDeviceHost` runtime.

Developers also use first-party coding agent harnesses they already have installed and authenticated locally — specifically **Google Antigravity** (`agy`), **OpenAI Codex** (`codex`), and **Anthropic Claude Code** (`claude`). Multi-harness control planes such as T3 Code (`pingdotgg/t3code`) drive these unmodified vendor binaries locally using each tool's native protocol and subscription login (BYOS), without extracting OAuth tokens or proxying raw inference. Google explicitly permits single-user interactive desktop clients to drive the unmodified official Antigravity runtime over the **Agent Client Protocol (ACP)** (`agy acp`).

## Decision

1. **First-class external harness threads (T3 Code control-plane model).**
   - A thread (`NewThread` / `Thread`) carries a `harness` id: `"pisharp"` (default, unchanged `DurableDeviceHost` session), `"antigravity"`, `"codex"`, or `"claude"`.
   - PiSharp Desktop continues to own the project association, git worktree (`Worktrees.cs`), right-hand Diff/Terminal/Git panels, sidebar settle/archive/delete lifecycle, and unified tool approval UI (`ApprovalBroker`).
   - External harness threads are interactive only; scheduled/unattended **Agent Tasks** stay on PiSharp's built-in harness so consumer OAuth subscriptions remain strictly within single-user interactive terms of service.

2. **T3 Code hybrid protocol library (`src/PiSharp.Harnesses`, `net10.0`, zero NuGet dependencies).**
   - **`IHarnessAdapter` / `IHarnessSession`:** normalizes all external harnesses into one canonical stream of text deltas, thinking deltas, tool calls/updates/results, usage totals, model lists, errors, and human-in-the-loop permission requests.
   - **Antigravity (`AntigravityAcpAdapter`):** spawns the unmodified local `agy acp` binary and speaks **ACP (Agent Client Protocol)** JSON-RPC 2.0 over `stdio`, negotiating ACP v2 preview with automatic fallback to ACP v1 (`initialize`, `session/new`, `session/load`, `session/prompt`, `session/cancel`, `session/set_model`, `session/set_mode`, `session/update`, `session/request_permission`).
   - **Codex (`CodexAppServerAdapter`):** spawns the unmodified local `codex app-server` binary and speaks JSON-RPC 2.0 over `stdio` (`initialize`, `thread/start`, `thread/resume`, `turn/start`, `turn/interrupt`, approvals, item deltas).
   - **Claude Code (`ClaudeCliAdapter`):** spawns the unmodified local `claude` binary with `--input-format stream-json --output-format stream-json --verbose` and speaks bidirectional NDJSON over `stdio` (zero Node.js SDK wrapper required).
   - **Local binary discovery (v1):** discovers `agy`, `codex`, and `claude` on `PATH` (handling Windows `.exe`/`.cmd`/`.bat` shims) with optional per-harness binary path overrides in `<data>\harnesses.json`.
   - **`FauxHarnessAdapter`:** deterministic in-process fake harness for `--faux` mode and automated host/UI tests.

3. **Seamless transcript & approval reuse in `PiSharp.Desktop.Host` and `PiSharp.Desktop`.**
   - `ExternalHarnessManager` runs active external sessions, bridges external permission prompts into the shared `ApprovalBroker` (honouring thread `accessMode`: `ask`, `allowList`, `auto`), and persists canonical transcript entries to `<data>\harnesses\<sessionId>.jsonl` so history survives host restarts.
   - `AgentFrameProjector` projects external events into the exact `snapshot` + `batch` SSE frame contract consumed by `PiSharp.Durable.Client.AgentModel` on `/v1/desk/threads/{id}/events`.
   - `PiSharp.Desktop`'s `ThreadViewModel` routes external threads to `/v1/desk/threads/{id}/(events|messages|abort|config)` while keeping `AgentModel`, `TranscriptProjection`, `RightPanelViewModel`, `ApprovalRow`, and `InboxView` unchanged.
   - Optional opt-in (`passDeskMcp`, off by default) can pass PiSharp Desktop's own local MCP endpoint (`POST /v1/desk/mcp`, decision 0020) to ACP/Claude/Codex sessions.

4. **Contract & verification.**
   - Host routes and types are specified in [docs/desktop-host-api.md](../desktop-host-api.md) section 7.
   - Verified with `PiSharp.Harnesses.Tests` (scripted mock stdio processes for ACP v1/v2, Codex JSON-RPC, and Claude NDJSON), `PiSharp.Desktop.Host.Tests`, and `PiSharp.Desktop.Tests`.
