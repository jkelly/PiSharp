---
title: PiSharp Desktop
description: "An experimental Windows agent workbench on Pi Durable, with projects, threads in git worktrees, external coding-agent harnesses (Antigravity, Codex, Claude Code), custom providers, local GGUF GPU models, networked PiSharp peers, per-model effort, approvals, diff, terminal and git panels, MCP servers and skills, computer use, and scheduled Agent Tasks that run while the window is closed."
sidebar:
  badge:
    text: Experimental
    variant: caution
---

:::caution[Experimental]
PiSharp Desktop is experimental ([decision 0019](https://github.com/jkelly/PiSharp/blob/main/docs/decisions/0019-pisharp-desktop.md)). It is not on NuGet: GitHub releases carry its Windows installer (from 1.8.0) and portable zip as extra assets, or you can build it from source. Its data format, its API and the app may change in any commit, without notice.
:::

PiSharp Desktop is an experimental Windows agent workbench ([decision 0019](https://github.com/jkelly/PiSharp/blob/main/docs/decisions/0019-pisharp-desktop.md)). It has two parts:

- **The app** (`PiSharp.Desktop.exe`) is a WPF window with your projects, agent threads, approvals, a diff panel, a terminal, git actions and Agent Tasks.
- **The host** (`PiSharp.Desktop.Host.exe`) is a per-user background process with no window. It runs the threads and the tasks on Pi Durable, so a turn or a scheduled task keeps going when you close the window.

The app is a client of the host. The contract between them is [desktop-host-api.md](https://github.com/jkelly/PiSharp/blob/main/docs/desktop-host-api.md).

## Requirements

- Windows 10 or Windows 11, on x64.
- The Microsoft Edge **WebView2 Runtime** for the terminal panel. Windows 11 includes it. On Windows 10, install the Evergreen runtime from [developer.microsoft.com/microsoft-edge/webview2](https://developer.microsoft.com/microsoft-edge/webview2/). The other panels don't use it.
- `git` on `PATH` for worktrees, the diff and git panels, and git-commit triggers. `gh` is optional and used only for "Create pull request".
- To build from source: the .NET SDK that `global.json` pins.

## Install

- **Windows installer (recommended):** [download `PiSharp.Desktop-win-x64-{{PISHARP_VERSION}}-setup.exe`](https://github.com/jkelly/PiSharp/releases/download/v{{PISHARP_VERSION}}/PiSharp.Desktop-win-x64-{{PISHARP_VERSION}}-setup.exe) from the [PiSharp {{PISHARP_VERSION}} release](https://github.com/jkelly/PiSharp/releases/tag/v{{PISHARP_VERSION}}) and run it (ships from 1.8.0 onward). It installs per-user into `%LOCALAPPDATA%\Programs\PiSharp Desktop` by default (no administrator prompt required, with an optional all-users choice for `Program Files\PiSharp Desktop`), adds Start Menu and optional Desktop shortcuts, and registers an **Apps & Features** uninstaller that cleans up the `PiSharp Desktop Host` sign-in entry while preserving your data in `%LOCALAPPDATA%\PiSharpDesktop`.
- **Portable zip:** [download `PiSharp.Desktop-win-x64-{{PISHARP_VERSION}}.zip`](https://github.com/jkelly/PiSharp/releases/download/v{{PISHARP_VERSION}}/PiSharp.Desktop-win-x64-{{PISHARP_VERSION}}.zip) from the [PiSharp {{PISHARP_VERSION}} release](https://github.com/jkelly/PiSharp/releases/tag/v{{PISHARP_VERSION}}) (each release from 1.7.0.2 on carries the zip), unzip it anywhere, and run `PiSharp.Desktop.exe`. To remove a portable copy, turn off **Settings › Host › Start at sign-in** (or delete the `PiSharp Desktop Host` value under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`), stop the host, and delete the folder.

Both distributions are self-contained and do not require a separate .NET runtime. Nothing is code-signed yet, so SmartScreen may warn the first time. Releases after 1.9.0.2 list both files in the release's `SHA256SUMS` and carry a signed build provenance attestation, so you can check a download with `gh attestation verify <file> --repo jkelly/PiSharp`. You can also build both yourself (see [Publish](#publish)).

## Build and run from source

```powershell
dotnet build src/PiSharp.Desktop/PiSharp.Desktop.csproj -c Release
dotnet build src/PiSharp.Desktop.Host/PiSharp.Desktop.Host.csproj -c Release
dotnet run --project src/PiSharp.Desktop.Host -c Release -- --faux --no-autostart   # optional: a host with faux models only
dotnet run --project src/PiSharp.Desktop -c Release
```

A source build of the app doesn't find the host beside it, so start the host yourself first. The published folder has both.

## Publish

```powershell
./tools/desktop/publish-desktop.ps1                                        # zip + Inno Setup installer (when ISCC.exe is installed)
./tools/desktop/publish-desktop.ps1 -Version 1.8.0 -RequireInstaller       # stamps a version and requires Inno Setup 6
./tools/desktop/publish-desktop.ps1 -NoZip -NoInstaller                    # the folder only
./tools/desktop/build-installer.ps1 -Folder artifacts/desktop/PiSharp.Desktop-win-x64-<version>
./tools/desktop/smoke-desktop.ps1 -Folder artifacts/desktop/PiSharp.Desktop-win-x64-<version>
./tools/desktop/smoke-installer.ps1 -Installer artifacts/desktop/PiSharp.Desktop-win-x64-<version>-setup.exe
```

The script publishes the app and the host self-contained for `win-x64` and merges them into one folder, `artifacts/desktop/PiSharp.Desktop-win-x64-<version>/`. The app starts the host from its own folder, so both must be there. The folder also has `README.txt`, `LICENSE`, `THIRD-PARTY-NOTICES.md` and `licenses/`. The script then zips the folder and, when [Inno Setup 6](https://jrsoftware.org/isinfo.php) (`ISCC.exe`) is available (or when `-RequireInstaller` is passed), compiles `artifacts/desktop/PiSharp.Desktop-win-x64-<version>-setup.exe` using `tools/desktop/installer.iss`.

A runtime-specific restore rewrites every `packages.lock.json` in the build. The script puts them back afterwards, so a local publish leaves the tree clean.

`smoke-desktop.ps1` starts the published host on a temporary data folder (`--faux --port 0 --no-autostart`). It checks `/healthz` and `/v1/desk/status`, then starts the app on the same folder and checks that both stay up. `smoke-installer.ps1` runs a silent per-user install of `PiSharp.Desktop-win-x64-<version>-setup.exe` into a temporary directory, verifies the installed files and Apps & Features registry entry, runs `smoke-desktop.ps1` against the installed copy, and verifies a clean silent uninstall. CI runs these scripts ([`desktop.yml`](https://github.com/jkelly/PiSharp/blob/main/.github/workflows/desktop.yml)) and uploads both the zip and the installer as the `pisharp-desktop-win-x64` artifact. A tag release runs the same workflow with the release version and attaches both assets to the GitHub release.

## The host

- **Data folder:** `%LOCALAPPDATA%\PiSharpDesktop`, or the `PISHARP_DESKTOP_DATA` environment variable, or `--data <dir>`. The app and the host read the same variable.
  - `device\` holds the durable sessions, one per thread or task run.
  - `webagent.db`, `keys\` and `credentials.json` hold accounts, settings, spend and custom providers. API keys are encrypted with DPAPI for your user.
  - `desk.json` holds the projects and what each thread adds to its session.
  - `models.json`, `local-models.json` and `network.json` (plus `network-cert.pfx` when networking is enabled) hold custom providers, local GGUF model configs and paired peers.
  - `harnesses.json` holds Settings › Harnesses overrides, and `harnesses\` holds persisted transcripts for external harness threads.
  - `worktrees\` holds the threads' and task runs' git worktrees.
  - `token` is the bearer token, readable only by you. `host.json` says where the running host listens. Agents run as you and can read the token too, so it can't answer approvals, questions or plan reviews, make a thread's access mode looser than **Ask**, add or trust MCP servers, trust script tools or harness folders, change the harness settings, let an Agent Task run tools without asking, set a program path, an API key or a provider, see a pairing code, change paired devices, or send work to a thread that runs tools without asking: only the app can, with a session key it keeps in memory. A thread started with the token alone asks before tools run, whatever **Settings › Tools** says.
  - `logs\host-YYYYMMDD.log` is the host's log.
  - `WebView2\` is the terminal panel's browser profile (the app's, not the host's).
- **Address:** `http://127.0.0.1:4795` by default (`--port`). Every `/v1` route needs the token. With **Settings › Network › Allow network connections** on, the host also listens on HTTPS (`0.0.0.0:4796` by default) for paired devices; that listener refuses the token.
- **One host per data folder.** A second host on the same folder exits with code 2.
- **Autostart:** the host adds `PiSharp Desktop Host` to your HKCU Run key when it starts, so it starts at sign-in and tasks run without the window. **Settings › Host › Start at sign-in** turns it off; `--no-autostart` and `--faux` never write it. It's a per-user process, not a Windows service, so it sees your git, `gh` and credentials.
- **Finding the host:** the app reads `host.json` and `token`, asks the host to prove it holds the token (without sending it), and starts `PiSharp.Desktop.Host.exe` from its own folder when nothing proves itself. **Settings › Host** shows the address, PID and data folder, and can stop, start or restart the host.
- **`--faux`** uses scripted models only and reads no provider keys or environment accounts. Use it to try the app without a provider.

## Projects and threads

Add a project with **Projects › +** (any folder; a git repository unlocks worktrees and the git panel). A **thread** is one agent conversation in a project, stored as a durable session: it survives a crash or a restart of the host and resumes where it stopped.

**New thread** asks for:
- the provider, model and effort level: the scrollable **Provider | Model** picker shows only connected built-in providers (from **Settings › Accounts**) and detected external harnesses (from **Settings › Harnesses**, with live model discovery). The **Effort** picker dynamically shows only the levels supported by the chosen model (`off`, `minimal`, `low`, `medium`, `high`, `xhigh`, `max`, `ultra`) and hides for non-reasoning models;
- the workspace:
  - **in place** works in the project folder;
  - **worktree** creates `worktrees\t-<id>` on a new branch (default `desk/t-<id>`) from a base branch, so several threads can change the same repository without stepping on each other;
- the access mode:
  - **Ask** (**Supervised**) asks before every call that writes;
  - **Allow-list** runs the rules in **Settings › Access** and asks for anything else;
  - **Auto** (**Full access**) asks nothing for normal tool calls;
- plan mode, where the agent proposes a plan for you to approve before it changes anything.

Right-click a thread in the sidebar, or open the thread's **⋯** menu, to:
- **Mark as done:** the thread stays in its project, dimmed, and leaves the Inbox and waiting counts. **Reopen** undoes it, and so does sending it a message.
- **Archive:** stops the thread's work, drops its open approvals and moves it to the collapsed **Archived** group at the end of the sidebar. Nothing is deleted: **Restore** puts it back, and so does sending it a message.
- **Delete…:** deletes the thread and its history for good, after you confirm. A worktree thread's worktree is removed too; the branch is kept.

The composer sends with Enter and adds a line with Shift Enter. Ctrl K opens the command palette, which searches threads, tasks and commands.

## Approvals and questions

When a thread needs approval, the transcript shows a card with the tool and its arguments:
- **Allow once** runs this call.
- **Always** runs this exact call (the same command, or the same tool) for this thread until the host restarts. For a task run, it applies to that task.
- **Deny** refuses the call. You can give a reason, which the agent sees.

Questions from the agent (`ask_user_question` / Claude Code `AskUserQuestion`) and plan reviews (`exit_plan_mode` / Claude Code `ExitPlanMode`) show as cards too, with **Approve plan and start** and **Keep planning** (with optional revision feedback). The **Inbox** collects every open approval and question, and recent failed runs, across threads and tasks. With **Notify me when an approval is needed** on, the tray icon shows a Windows notification.

## Tools, MCP servers and skills

Besides the coding tools, every thread gets the app's own tools: `desk_*` tools that list and read projects, threads and tasks, and `search_app_docs`, which searches these docs. The `desk_*` tools that change the app (create or run a task, start a thread, add an MCP server) always ask first, in every access mode. Add MCP servers in **Settings › Tools & MCP**, or import them from Claude Code, Claude Desktop, VS Code, Cursor or Pi. Skills (`SKILL.md` folders) and script tools (`<name>.tool.json`) can live in the data folder or in a project. Project servers and tools stay off until you trust them. The host is an MCP server too, so Claude Code or another agent can use the app's tools. See [desktop-tools.md](/docs/guides/desktop-tools/).

## Computer use

An agent can see your screen and use the mouse and keyboard when you turn on **Computer use** for its thread (the thread's **Tools** chip) or its task (the task's **Guardrails**). It is off by default. By default it asks once to see the screen and once for each app it controls. It never acts in PiSharp Desktop itself, password managers or sign-in prompts, and it waits while you're using the PC. **Ctrl+Alt+Esc** stops it anywhere. See [desktop-computer-use.md](/docs/guides/desktop-computer-use/).

## External agent harnesses

Interactive threads can also run on locally installed, unmodified coding-agent CLIs alongside PiSharp's built-in `Pi Durable` runtime ([decision 0022](https://github.com/jkelly/PiSharp/blob/main/docs/decisions/0022-external-harnesses.md)): **Google Antigravity** (`agy acp` over ACP), **OpenAI Codex** (`codex app-server`), and **Anthropic Claude Code** (`claude` in bidirectional `stream-json` mode). Detected harnesses appear directly in the connected-only **Provider | Model** picker with live model and per-model effort discovery, and share PiSharp Desktop's worktrees, Diff/Terminal/Git panels, approval cards, plan review cards, and persisted transcripts. Configure binary paths, extra arguments, and optional local MCP pass-through in **Settings › Harnesses**. Scheduled and chained **Agent Tasks** stay on PiSharp's built-in providers. See [desktop-harnesses.md](/docs/guides/desktop-harnesses/).

## Custom providers, local GGUF models and network peers

- **Custom providers (`Settings › Custom providers`):** manage `models.json` directly in the app (OpenAI Chat Completions, OpenAI Responses, Azure OpenAI Responses, Anthropic Messages, Google Generative AI, Mistral Conversations, Pi Messages, and llama.cpp endpoint discovery), test endpoints, import/export from the CLI's `~/.pi/agent/models.json`, and configure built-in model overrides. API keys are stored encrypted with DPAPI and never written to `models.json`.
- **Local GGUF models & GPU manager (`Settings › Local models`):** inspect local `.gguf` files in-process (including multi-shard splits, companion `mmproj*.gguf` vision projectors, and reasoning templates), monitor live GPU VRAM (NVML / `nvidia-smi` / DXGI), estimate VRAM fit, and run managed `llama-server` instances with multi-model co-residency, pinning, and LRU idle eviction. Configured models appear under `Local llama.cpp (GGUF)` and load on demand; agents can also inspect and manage them with `desk_gpu_status` and `desk_llama_*`.
- **Network peers (`Settings › Network`):** optionally connect PiSharp Desktop instances and headless `pisharp durable serve` hosts over pinned-TLS HTTPS (`0.0.0.0:4796`) using single-use 6-digit pairing codes, scoped peer tokens (`observe`, `control`, `delegate`, `gpu`), and optional LAN multicast discovery. Switch between hosts from the title-bar Host Switcher, share remote GPU models under `Remote GPU · <PeerName>`, or delegate work across machines with `peer_*` tools. See sections 7–9 of [desktop-host-api.md](https://github.com/jkelly/PiSharp/blob/main/docs/desktop-host-api.md).
  - A new pairing grants `observe` only; tick more in the pairing dialog. `delegate` (while **Allow remote agent delegation** is on) starts threads in your projects that ask you before tools run, and messages only those; `control` changes any thread, but answers approvals, questions and plan reviews only in threads that device started (this PC's own threads are answered here). Agent Tasks, webhook credentials and folder browsing stay yours. Revoking a device archives the threads it started, which stops them.
  - Pairing proves the code over both PCs' certificate fingerprints, so update both PCs: an older PiSharp Desktop can't pair with a newer one, either way. A LAN beacon is only a hint: compare the fingerprint both dialogs show, or paste the pairing link, which carries it.
  - Add a Desktop Host by pairing, not with its device token: the network listener refuses that token.

## Panels

The right panel has three tabs for the open thread's folder (its worktree, if it has one):
- **Diff** lists the changed files and shows each as a unified or side-by-side diff. You can revert or stage a file.
- **Terminal** is a shell (`pwsh` when it is installed, else Windows PowerShell, else `cmd`) in a ConPTY, drawn by xterm.js in WebView2. The xterm.js files are embedded in the app, so nothing loads from the network.
- **Git** shows the branch and how far it is ahead of or behind its upstream. It can commit, push, pull and create a pull request with `gh pr create`, and lists the recent commits.

## Agent Tasks

An Agent Task is agent work that runs without you: on a schedule, on a trigger, or after another task. Each run is a normal durable session, so you can open any run as a thread. The **Tasks** screen lists tasks with their next run and lets you run, pause or resume them. **Runs** lists the runs with their status, cost and summary. The `AgentTask` JSON is in [desktop-host-api.md, section 3](https://github.com/jkelly/PiSharp/blob/main/docs/desktop-host-api.md#3-agent-tasks-v1tasks-in-pisharpdurableserver-types-in-pisharpdurablehostingtasks).

The screens:
- **Tasks** has an enable switch on each row, and a menu to run now, pause or resume, edit, see the runs, or delete. **Pause all** stops every schedule and trigger until you resume. The **Chains** tab draws each chain as A → B.
- **The task editor** (New task, or Edit) sets the target, the project and model, the workspace, the schedule and triggers, the chain, and the guardrails.
  - The schedule can be cron, once, interval or none. Triggers are switched on separately, so a task can have both a schedule and triggers.
  - While you type, the editor shows the next 5 run times and describes the schedule. If the host rejects the schedule, the error appears under the field.
  - **Save** stays in the editor. Save a new task before you create its webhook token: the token is shown once, with a copy button and a `curl` example.
  - Leaving with unsaved changes asks first.
- **Runs** filters by status and task. Open a run to see its thread, or cancel it while it is active.
- **Inbox** collects what needs you:
  - task-run approvals, labelled with their task, that you answer inline;
  - open questions;
  - recent failed runs.
  
  The sidebar badge counts them. A run that starts waiting or fails also shows a Windows notification; clicking it opens the run's thread.

### What a task runs

- `target` is either a **prompt** (`{ "kind": "prompt", "prompt": "..." }`) or a registered durable job (`{ "kind": "job", "jobId": "...", "input": {} }`).
- `cwd`, `model` and `thinkingLevel` set where and how it runs.
- `workspace` decides where the run works:
  - `in-place` works in `cwd`;
  - `worktree-per-run` gets a new worktree for each run, on `task/{task}-{run}` from `baseBranch`;
  - `reuse-worktree` keeps one worktree on `branch`.

Prompts can use `{{task.name}}`, `{{run.id}}` and `{{run.started}}`.

### Schedules

| Schedule | JSON | Example |
| --- | --- | --- |
| Cron | `{ "kind": "cron", "expression": "0 3 * * *", "timeZone": "local" }` | 5 fields; `timeZone` is `local`, a Windows id or an IANA id. A time in a DST gap runs at the end of the gap; a time that happens twice runs once. |
| Once | `{ "kind": "once", "at": 1798761600000 }` | Unix milliseconds. |
| Interval | `{ "kind": "interval", "everyMinutes": 30, "anchorAt": 0 }` | Every N minutes from the anchor. |

A task with no schedule runs only on its triggers, its chain or by hand. `pisharp durable tasks preview --cron "0 3 * * 1-5" --tz local` (or the editor) shows the next run times and describes the schedule.

### Triggers

| Trigger | JSON | Fires when |
| --- | --- | --- |
| File change | `{ "kind": "file-change", "globs": ["docs/**/*.md"], "debounceSeconds": 30 }` | A matching file under `cwd` changes, after the debounce. Changes made while the host was off fire when it starts. The run's `reason.detail` lists the files. |
| Git commit | `{ "kind": "git-commit", "ref": "refs/remotes/origin/main", "pollSeconds": 60 }` | The ref moves to a new commit (`reason.detail` is the sha). The host doesn't fetch; pair it with a task or a hook that does. |
| Webhook | `{ "kind": "webhook" }` | Something posts to `POST /v1/tasks/{id}/trigger` (see [Webhooks](#webhooks)). |

A trigger's first look, on create, on resume or after you change it, only records what it sees, so it never fires on old changes.

### Chains

`"chain": { "afterTaskId": "t_...", "on": "success" }` runs the task after a run of another task ends with `success`, `failure` or either (`finished`). The prompt gets the previous run through `{{previous.summary}}`, `{{previous.status}}`, `{{previous.thread}}` (its session id), `{{previous.files}}` and `{{previous.diff}}`.

### Approval policies

Nobody is there to approve an unattended run, so each task chooses a policy:
- **`auto-allow`** runs the `allow` rules. Anything else that changes state pauses the run, which waits in the Inbox.
- **`ask`** pauses on every call that writes.
- **`deny`** runs the `allow` rules and refuses everything else without asking.

Rules are `{ "tool": "bash", "prefix": "dotnet test" }`: a tool, and for `bash` or `powershell` a command prefix. "Always" on a paused run's approval adds that exact command (`"exact": true`), not a prefix. A paused run has status `waiting`.

### Limits

- `overlap` decides what happens when a run is due while one is active: `skip` records a skipped run, `queue` starts one run after the active one, and `parallel` starts it anyway.
- `missed` decides what happens to slots that passed while the host was off: `run-once` makes one catch-up run, and `skip` records one skipped run.
- `timeoutMinutes` aborts a run and marks it failed.
- `budgetUsd` caps the cost of one run.

A slot never runs twice, even after a crash: each run's id comes from what started it, and its session and message are keyed by that id.

### Webhooks

Give the task a `webhook` trigger, then issue a credential that can only call that task. The device token works too, but don't hand it out.

```powershell
$data = if ($env:PISHARP_DESKTOP_DATA) { $env:PISHARP_DESKTOP_DATA } else { "$env:LOCALAPPDATA\PiSharpDesktop" }
$token = (Get-Content "$data\token" -TotalCount 1).Trim()
$credential = Invoke-RestMethod -Method Post http://127.0.0.1:4795/v1/trigger-credentials `
  -Headers @{ Authorization = "Bearer $token" } -ContentType application/json `
  -Body '{ "label": "ci", "taskId": "t_8f3e21aa", "expiresInHours": 720 }'
```

The answer holds the credential's token (`dpi_trigger_…`), shown once. Then trigger the task:

```sh
curl -X POST http://127.0.0.1:4795/v1/tasks/t_8f3e21aa/trigger \
  -H "Authorization: Bearer $TRIGGER_TOKEN" \
  -H "Idempotency-Key: build-4711" \
  -H "Content-Type: application/json" \
  -d '{ "detail": "build 4711 finished" }'
```

It answers `202` with the run. A repeated delivery with the same `Idempotency-Key` answers the same run. A task without a webhook trigger answers `400`, and a paused task `409`. The host's address is loopback only (the network listener is for paired devices), so a webhook from another machine needs a tunnel or a reverse proxy that you set up.

### Tasks from the command line

`pisharp durable tasks` works against the desktop host like any durable device. Point it at the host and give it the token through the environment (never on the command line):

```powershell
$env:PISHARP_DEVICE_TOKEN = (Get-Content "$env:LOCALAPPDATA\PiSharpDesktop\token" -TotalCount 1).Trim()
$device = 'http://127.0.0.1:4795'
pisharp durable tasks list --device $device
pisharp durable tasks create --device $device --name "Nightly audit" --cwd E:\repo `
  --prompt "Run dotnet list package --vulnerable and summarise anything new." --cron "0 3 * * *" --tz local --overlap skip --timeout 60
pisharp durable tasks create --device $device --file task.json --paused
pisharp durable tasks preview --device $device --cron "*/15 9-17 * * 1-5"
pisharp durable tasks run <task> --device $device
pisharp durable tasks runs --device $device --status failed --limit 20
pisharp durable tasks pause|resume|show|delete <task> --device $device
pisharp durable tasks cancel <run> --device $device
```

`--json` prints the wire JSON. `create --file` takes the `AgentTask` JSON, and the options override the file.

## Troubleshooting

- **"Host not reachable."** Open **Settings › Host** and choose **Start host**, or run `PiSharp.Desktop.Host.exe` from the app folder in a terminal to see its error. Check `logs\host-*.log` in the data folder.
- **The host exits with code 2:** another host already runs on that data folder (a Web Agent on the same folder counts too). Stop it, or use another folder with `PISHARP_DESKTOP_DATA`.
- **The host exits with code 1:** a bad argument. Run it with no arguments, or check the log.
- **Port 4795 is taken:** start the host with `--port <n>`. The app reads the port from `host.json`.
- **The terminal panel is blank or shows an error:** install the WebView2 Runtime (see [Requirements](#requirements)). WebView2 keeps its profile under the data folder; delete `WebView2` there if it is corrupt.
- **A task doesn't run:** check that it is enabled, that **Pause all** is off, and the next run time on the Tasks screen. A skipped run says why. `missed: skip` doesn't catch up slots that passed while the host was off.
- **A run is `waiting`:** it needs an approval. Open the Inbox, or change the task's approval policy.
- **No models:** add an account in **Settings › Accounts**, configure a local CLI in **Settings › Harnesses**, or start the host with `--faux` to try the app with scripted models.
- **Stale `host.json` after a crash:** the app sees that nothing at that address proves it holds the token and starts a new host. You can delete `host.json` safely while no host runs.
- **"Only the PiSharp Desktop app can answer approvals":** the host started at sign-in and couldn't confirm the app (a development build, or the app isn't next to the host). Restart the host from **Settings › Host**.
- **"The host running for this data folder is an older version":** stop `PiSharp.Desktop.Host.exe` in Task Manager and open the app again.
