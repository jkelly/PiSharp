---
title: Desktop external harnesses
description: "Run interactive PiSharp Desktop threads on locally installed Google Antigravity (ACP), OpenAI Codex (app-server), and Anthropic Claude Code (stream-json) CLIs with live model discovery, per-model effort, worktrees, approvals, and plan review."
sidebar:
  badge:
    text: Experimental
    variant: caution
---

PiSharp Desktop can run interactive threads using locally installed, unmodified coding-agent CLIs alongside PiSharp's built-in `Pi Durable` runtime. It's experimental, like the rest of PiSharp Desktop ([desktop.md](/docs/guides/desktop/)). The host routes are in section 10 of [desktop-host-api.md](https://github.com/jkelly/PiSharp/blob/main/docs/desktop-host-api.md), and the design record is [decision 0022](https://github.com/jkelly/PiSharp/blob/main/docs/decisions/0022-external-harnesses.md).

## Supported harnesses

Each external harness runs its own official local CLI over `stdio` and uses your existing sign-in inside that tool:

| Harness | Local CLI | Protocol | Sign-in |
| --- | --- | --- | --- |
| **Google Antigravity** (`antigravity`) | `agy acp` | Agent Client Protocol (**ACP** v2 preview with automatic ACP v1 fallback, JSON-RPC 2.0 over `stdio`) | Your native Google sign-in inside `agy` |
| **OpenAI Codex** (`codex`) | `codex app-server` | Codex app-server JSON-RPC 2.0 over `stdio` | `codex login` (ChatGPT subscription or OpenAI API key) |
| **Anthropic Claude Code** (`claude`) | `claude --print --input-format stream-json --output-format stream-json` | Bidirectional NDJSON (`stream-json`) over `stdio` (native C#, no Node.js SDK bridge) | `claude auth login` (`~/.claude`) |

PiSharp Desktop never extracts OAuth tokens, spoofs vendor headers or proxies raw inference. It only talks to the unmodified official CLI binaries installed on your PC.

## Live model discovery and per-model effort

Available external harnesses appear directly alongside your connected built-in providers in the **Provider | Model** picker (both in **New thread** and in the thread composer). The picker only lists providers and harnesses that are connected and ready, and both columns scroll when lists grow long.

Models and reasoning effort levels are discovered automatically from each CLI:

- **Google Antigravity** probes `agy models` (and live ACP `configOptions` on session start), grouping model variants into clean base models with each model's supported thinking levels (`low`, `medium`, `high`, `xhigh`).
- **OpenAI Codex** probes `codex app-server`'s `model/list`, reading display names, default effort and `supportedReasoningEfforts` (`low` through `ultra`).
- **Anthropic Claude Code** sends an `initialize` control request in `stream-json` mode, reading `models[]`, `supportsEffort`, `supportedEffortLevels` (`low` through `max`) and `supportsThinkingOff` (`off`).

The composer's **Effort** chip dynamically shows only the levels supported by the currently selected model (across `off`, `minimal`, `low`, `medium`, `high`, `xhigh`, `max`, and `ultra`), clamps automatically when you switch models, and hides itself for non-reasoning models.

Switching the provider in an open thread's model picker between PiSharp and an external harness (or between two external harnesses) starts a new thread in the same project and workspace on the chosen harness.

## Unified workbench experience

Every external harness thread gets the same workbench features as a built-in PiSharp thread:

- **Projects and git worktrees:** run in place or in an isolated `worktrees\t-<id>` branch, with the right-hand **Diff**, **Terminal**, and **Git** panels pointed at that folder.
- **Live streaming and persistence:** Markdown responses, thinking/reasoning blocks, tool calls, and token/cost usage stream over the host's SSE feed and are persisted to `<data>\harnesses\<sessionId>.jsonl`. When the host restarts, threads reload and resume their native harness sessions (`session/load`, `thread/resume`, or `--resume`).
- **Approvals and access modes:** tool permission prompts from Antigravity, Codex, and Claude Code flow through PiSharp Desktop's shared **Approval** cards (**Allow once**, **Always**, **Deny** with reason) and the **Inbox**. Thread access modes (**Supervised** / `ask`, **Allow list** / `allowList`, **Full access** / `auto`) are honoured and synced live when changed mid-thread. A shell prompt (Claude Code's `Bash` or `PowerShell`, an ACP `execute` call, a Codex command) shows as `bash` or `powershell` with its command, and **Always** allows that exact command in the thread, not every command.
- **Codex approvals and sandbox:** PiSharp sets Codex's approval policy and sandbox on every thread and turn, whatever `~/.codex/config.toml` says. **Supervised** and **Allow list** use the `untrusted` policy (Codex asks before anything but known-safe read-only commands) with a `workspace-write` sandbox. **Full access** uses `never` with `danger-full-access`. Plan mode uses a `read-only` sandbox.
- **Plan review and questions:** when Claude Code finishes writing a plan and calls `ExitPlanMode`, PiSharp Desktop displays its native **Plan ready for review** card with the rendered Markdown plan, **Approve plan and start**, and **Keep planning** (with optional revision feedback) — even when the thread's access mode is **Full access**. Approving the plan turns the composer's **Plan** chip off automatically and transitions Claude into your thread's active access mode. `AskUserQuestion` prompts render as PiSharp Desktop's native **Question** card.

## Trusting a folder

An external harness reads the folder's own agent settings as soon as it starts. Claude Code runs in `--print` mode, which skips its own workspace-trust dialog, so a repository's `.claude/settings.json` hooks run and its permission rules apply at once. Codex and Antigravity read `AGENTS.md` and their own settings folders.

So PiSharp Desktop starts no external harness in a project until you trust the project's folder. The first time you start one there, the app asks, and lists the agent configuration the folder holds (`.claude/`, `.mcp.json`, `CLAUDE.md`, `.codex/`, `AGENTS.md`). If you say no, nothing starts. The decision is kept per folder in `<data>\harness-trust.json`, and worktree threads use their project's decision. Only trust folders whose contents you trust, for example not a repository you cloned a minute ago.

## Interactive threads only

External harnesses are intentionally limited to interactive threads. Scheduled, triggered, and chained **Agent Tasks** stay on PiSharp's built-in providers (`Pi Durable`) so consumer OAuth plans remain strictly within single-user interactive usage terms.

## Settings › Harnesses

Open **Settings › Harnesses** to manage external CLIs:

- Inspect each harness's detection status, resolved executable path, CLI version, protocol, and discovered model count.
- Click **Re-probe** after installing, updating, or signing into a CLI.
- Enable or disable individual harnesses.
- Set a custom **Binary path** if a CLI is installed outside `PATH` (for example `%USERPROFILE%\.local\bin\claude.exe` or `%LOCALAPPDATA%\agy\bin\agy.exe`), and optionally pass extra CLI arguments.
- Opt in to **Pass PiSharp Desktop MCP server** to expose the host's local `/v1/desk/mcp` server to external harness sessions that support MCP.

Configuration is stored in `<data>\harnesses.json`. When the host runs with `--faux`, all three harnesses use an in-process faux adapter so you can test streaming, approvals, and plan review without installing any external CLI.

## Troubleshooting

- **A harness doesn't appear in the model picker:** open **Settings › Harnesses** and check that it is enabled and detected. If the CLI isn't on `PATH`, enter its full executable path (in PowerShell, `(Get-Command claude).Source` or `where.exe agy`) and click **Re-probe**.
- **Antigravity ACP fails or reports an outdated CLI:** update `agy` (`agy update`) and re-probe in **Settings › Harnesses**.
- **Sign-in expired:** run `agy` sign-in, `codex login`, or `claude auth login` in your terminal, then retry the thread.
- **"Trust the folder … before running …":** the project's folder isn't trusted for external agents. Start the thread again from the app and answer the question, or call `PUT /v1/desk/harnesses/trust/{projectId}` with `{"trusted": true}`.
- **Plan or permission prompts don't appear:** check that the thread isn't set to **Full access** (for normal tool calls), and make sure you're running a build with `PiSharp.Desktop.Host.exe` from the same folder.
