# PiSharp Desktop: External Agent Harnesses

PiSharp Desktop can run interactive threads using locally installed, unmodified coding-agent CLIs alongside PiSharp's built-in `Pi Durable` runtime (decision 0022):

- **Google Antigravity (`antigravity`)** — drives the official `agy acp` binary over the **Agent Client Protocol (ACP)** (JSON-RPC 2.0 over `stdio`, negotiating ACP v2 preview with automatic ACP v1 fallback). Uses your native Google sign-in inside `agy`, probing `agy models` and ACP `configOptions` into grouped base models with per-model thinking levels (`low`..`xhigh`).
- **OpenAI Codex (`codex`)** — drives the official `codex app-server` binary over JSON-RPC 2.0 (`stdio`). Uses your local `codex login` (ChatGPT subscription or OpenAI API key), discovering live models and per-model `supportedReasoningEfforts` (`low`..`ultra`) via `model/list`.
- **Anthropic Claude Code (`claude`)** — drives the official `claude` CLI directly in bidirectional `stream-json` NDJSON mode (`stdio`) with zero Node.js SDK bridge. Uses your local `claude auth login` (`~/.claude`), discovering live models and per-model effort levels (`off`/`low`..`max`) via `initialize`, with `--permission-prompt-tool stdio` always enabled.

## How It Works

1. **Unmodified local binaries (BYOS):** PiSharp Desktop never extracts OAuth tokens, spoofs headers, or proxies raw inference. Each harness runs its own official local CLI and native authentication.
2. **Connected-only picker & per-model effort:** Available external harnesses appear alongside connected built-in providers in the scrollable **Provider | Model** picker with automatic live model discovery and dynamic per-model **Effort** selection (`off`, `minimal`, `low`, `medium`, `high`, `xhigh`, `max`, `ultra`).
3. **Unified workbench UI:** Every external harness thread gets PiSharp Desktop's project grouping, isolated **git worktrees**, live streaming transcript (Markdown, thinking, tool calls), right-hand **Diff / Terminal / Git** panels, persisted transcripts (`<data>\harnesses\<id>.jsonl`) with session resume across host restarts, and unified **Approval**, **Plan ready for review** (`ExitPlanMode`), and **Question** (`AskUserQuestion`) cards. Changing thread access mode (`ask`, `allowList`, `auto`) or plan mode syncs live with the running harness.
4. **Interactive threads only:** Scheduled and chained **Agent Tasks** stay on PiSharp's built-in harness so consumer OAuth plans remain strictly within single-user interactive usage terms.
5. **Configuration:** Open **Settings › Harnesses** to inspect detected binaries, versions, and discovered model counts, re-probe on demand, set a custom binary path or extra arguments, enable/disable individual harnesses, or opt in to passing PiSharp Desktop's local MCP server (`/v1/desk/mcp`) to an external harness.
