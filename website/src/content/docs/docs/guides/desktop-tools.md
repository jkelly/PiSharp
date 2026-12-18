---
title: Desktop tools and MCP
description: "The tools PiSharp Desktop gives its agents beyond the coding tools: the app's own tools, MCP servers, skills and script tools, approvals and trust, and connecting Claude Code to the app."
sidebar:
  badge:
    text: Experimental
    variant: caution
---

This guide covers the tools PiSharp Desktop gives its agents beyond the coding tools: the app's own tools, MCP servers, skills and script tools, how approvals and trust work for them, and how to connect an outside agent such as Claude Code to the app. It's experimental, like the rest of PiSharp Desktop ([desktop.md](/docs/guides/desktop/)). The contract is section 5 of [desktop-host-api.md](https://github.com/jkelly/PiSharp/blob/main/docs/desktop-host-api.md), and the decision is [0020](https://github.com/jkelly/PiSharp/blob/main/docs/decisions/0020-desktop-tools-and-mcp.md).

## What an agent knows about the app

Every request a thread or a task run sends carries a short `desk-context` section in its system prompt. It tells the agent:

- that it runs inside PiSharp Desktop (with the version), on your Windows PC, through the per-user host;
- the project (name and folder), the thread's name, its access mode and its workspace (in place, or a worktree with its folder, branch and base branch);
- for a task run: the task, the run, what fired it (schedule, once, interval, file, commit, webhook, chain or manual) and, for a chained run, the previous run's status and the start of its summary;
- the names of the MCP servers, skills and script tools the thread has;
- that the `desk_*` tools and `search_app_docs` exist.

The section never holds tokens, keys or account ids.

## The app's own tools

Every thread has these tools. They work on the app itself, in the host process.

Tools that only read, and never ask:

| Tool | What it does |
| --- | --- |
| `desk_status` | The host's status: version, data folder, whether tasks are paused, running threads, waiting approvals, and how many MCP servers there are. |
| `desk_list_projects` | Your projects. |
| `desk_list_threads` | Your threads, newest first, optionally of one project (`projectId`, `limit` up to 200, default 50). |
| `desk_read_thread` | Another thread's last messages as text (`sessionId`, `last` default 20). Each message is cut to 4,000 characters. |
| `desk_list_tasks` | Your Agent Tasks. Webhook credentials are never shown. |
| `desk_task_runs` | A task's runs, newest first (`taskId`, `limit` default 20). |
| `desk_list_mcp_servers` | Your MCP servers, plus a project's with `projectId`. Secret values are masked. |
| `search_app_docs` | Searches these docs (`query`, `limit` default 5). |

Tools that change the app, and **always ask you first**, in every access mode, auto included:

| Tool | What it does |
| --- | --- |
| `desk_create_task` | Creates an Agent Task (the same body as `POST /v1/tasks`). |
| `desk_update_task` | Changes a task's fields (`taskId` plus the fields to replace). |
| `desk_run_task` | Runs a task now. |
| `desk_pause_task` | Pauses or resumes a task (`taskId`, `paused`). |
| `desk_start_thread` | Starts a new thread in a project, optionally with a first message. |
| `desk_add_mcp_server`, `desk_update_mcp_server`, `desk_remove_mcp_server` | Adds, changes or removes an MCP server. |

No tool deletes a task or a thread. When one of these asks, the approval shows in the thread and in the Inbox with an **Always asks** label. "Always" on it lets that exact call through for the rest of the thread (until the host restarts); allow-lists and a task's allow list never let it through. In a task run it waits in the Inbox, like any other approval of the run.

A tool that fails answers the agent with the app's error message, for example `No task t_… .`.

## Searching the docs

`search_app_docs` searches the desktop documents built into the host: [desktop.md](/docs/guides/desktop/), [desktop-host-api.md](https://github.com/jkelly/PiSharp/blob/main/docs/desktop-host-api.md), [desktop-harnesses.md](/docs/guides/desktop-harnesses/), and this guide. It splits them at their `##` and `###` headings and ranks the sections by your query's words, ignoring case. A word found in a heading counts double, and one-letter words don't count. It answers the best sections with their document and heading.

Ask an agent things like "how do I make a task run every night?" or "what does the deny approval policy do?", and it can look up the answer itself.

## MCP servers

MCP servers add tools from other programs: a database, a browser, an issue tracker. Add them in **Settings › Tools & MCP › MCP servers**, import them from Claude Code, Claude Desktop, VS Code, Cursor or Pi, or ask an agent to add one with `desk_add_mcp_server` (it asks you first).

- **User servers** are in `<data>\mcp.json` and every thread can use them. **Project servers** are in `<project>\.pisharp\mcp.json` and only that project's threads use them.
- A server runs a command (stdio: `command`, `args`, `env`, `cwd`) or is reached over HTTP (`url`, `headers`).
- Keep secrets out of the files: write `"secret:<name>"` as an `env` or `headers` value, and store the value in the app's secrets (protected with Windows DPAPI for your account). Values that aren't secrets are shown as `•••` in the app and to agents.
- Each server's tools reach the model as `<server>__<tool>`. A thread can choose its own servers from the **Tools** chip in its header.
- Each tool can have a policy: **allow** (never asks), **ask** (always asks), **deny** (not offered), or none (the thread's access mode decides). An MCP tool without a policy asks under Ask and Allow-list, as any tool the app doesn't know does.
- **Signing in.** An HTTP server without its own `Authorization` header signs in with OAuth. When it needs one, its row shows **Sign in**: the app opens the server's sign-in page in your browser, and the browser comes back to the app when you approve. If the browser ends on a page that doesn't load, copy its address and choose **Paste redirect URL** from the row's menu. The app keeps the tokens (protected with DPAPI) and refreshes them; **Sign out** in the menu forgets them. The `oauth` settings the CLI reads (`clientId`, `clientSecret`, `scope`, `callbackPort` and the rest) work here too; write `clientSecret` as a `secret:` value.
- A server that takes an API key instead: put it in an `Authorization` header as a `secret:` value.

## Skills and script tools

**Skills** are folders with a `SKILL.md` whose front matter gives a `name` and a `description`. Put yours in `<data>\skills\<name>\`, or a project's in `<project>\.pisharp\skills\<name>\` or `<project>\.claude\skills\<name>\`. Agents see each skill's name and description, and read one with `read_skill` when it fits the job.

**Script tools** are `<name>.tool.json` files in `<data>\tools\` or `<project>\.pisharp\tools\`. Each names a command to run, a JSON Schema for its arguments, and an `effect`: `read`, `write` or `exec` (the default). The command gets the arguments as JSON on standard input and in `PISHARP_TOOL_ARGS`; its standard output is the result. A script tool runs only once you trust it (the **Trusted** switch in **Settings › Tools & MCP › Script tools**), and trust covers every file in its folder: a change to its `.tool.json` or to any script beside it untrusts it until you trust it again. For a project tool, trust also covers the project files its command line names: `"args": ["lint.js"]` names the project's `lint.js`, and the usual runners are followed one step (`node lint` finds `lint.js` or `lint\index.js`, `python -m lint` finds `lint.py` or `lint\__main__.py`, and `npm run lint`, `pnpm`, `yarn` and `npx` cover `package.json` and the files its script line names; `node -r ./hook` covers the hook, and the command lines inside `cmd /c`, `powershell -Command`, `bash -c`, `sh -c` and `wsl -e` are read the same way). A tool that names a file outside the project can't be trusted.

Trust covers the tool's `.tool.json`, its folder and the files named on its command line, and nothing more. It does **not** cover the code those files load, or the config files a program finds by itself (`eslint.config.js`, `conftest.py`, a `Makefile`, `.npmrc`). If `lint.js` imports `rules.js`, a change to `rules.js` (from a `git pull`, or from an agent's edit) does not untrust the tool. So trust a project tool only if you trust the project it comes from. Your own trusted `read` tools never ask; project tools, whatever their `effect`, and `write` and `exec` tools are judged by the thread's access mode. The model sees them as `script__<name>`.

## Approvals and trust

What decides whether a call asks:

1. The app's data folder. A call that reads or changes anything in `%LOCALAPPDATA%\PiSharpDesktop` (the app's token, its script tools and MCP servers) asks every time, in every access mode, Auto and task runs included, and "Always" isn't offered. A thread's own worktree there doesn't count, and neither does the plan a thread in plan mode writes there. A command that names a folder holding it, such as `cd ~` or `ls /`, asks too. For commands this check is a best effort: a command can build a path in ways no check can follow.
2. A tool's own policy. The app's read tools and your trusted `read` script tools never ask. The tools that change the app always ask. An MCP tool's allow or ask policy applies in every mode.
3. Plan mode. While a thread is in plan mode, every command (`bash`, `powershell`) asks first, Auto included, unless you chose "Always" for that exact command in the thread.
4. Otherwise, the thread's access mode: **Ask** asks before every call that changes something, **Allow-list** lets the calls on Settings › Tools' allow-list through, **Auto** asks nothing. A task run uses its task's approval policy instead while it is active.
5. "Always" on an approval lets that exact call through for the thread (for a task run, it is added to the task's allow list; a command is added as that exact command).

Approval cards show the whole command. Hidden or direction-changing characters in it show as `[U+…]` marks, so what you read is what runs.

Project MCP servers and project script tools come from files in the project, which anyone with commit access can change. So they are **off until you trust them**. Trust is tied to the exact config: when the file changes, the server or tool is untrusted again until you look at it and trust it again. Your own (user) servers and tools need trust too, since a program (or an agent you allowed to write) could add one to the data folder: a server you add or import in the app is trusted as you save it, and one that appears in `mcp.json` or `tools\` some other way waits for you. The servers and tools you already had when you updated to this version are trusted once.

A tool you add can do anything your Windows account can. There's no sandbox: approvals, trust and per-tool policies are the controls.

## Connecting Claude Code or another agent

The host is also an MCP server, so an agent outside the app can use the app's tools. Open **Settings › Tools & MCP › App tools** and copy the command or the JSON:

- `claude mcp add --transport http pisharp-desktop http://127.0.0.1:4795/v1/desk/mcp --header "Authorization: Bearer <token>"` for Claude Code;
- an `mcpServers` entry for clients that read a JSON config.

Both carry the host's token, so treat them like a password. The endpoint answers only on `127.0.0.1`, and only requests with the token.

By default an outside agent gets only the read tools. Turn on **Outside clients may change the app** to also offer the tools that change it. Their calls then run without asking, because there's no thread to ask in: turning the switch on is your consent. Turn it off again when you're done.

The endpoint speaks MCP's streamable HTTP transport (protocol `2025-06-18`) with JSON answers only, no event stream.
