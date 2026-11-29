# PiSharp Desktop: a Windows agent workbench and scheduled Agent Tasks on Pi Durable

Status: plan approved by the project owner on 2026-11-28; mockups (phase P1) approved on 2026-11-28; phase P2 in progress on branch `feature/desktop`. Nothing is packed or released. The plan, its status and the mockups are kept outside the repository, in the owner's planning folder (`PiSharp Desktop\PLAN.md`, `Mockups\`).

## Context

PiSharp has the durable agent runtime ([decision 0005](0005-pi-durable-experimental.md)), the device host, server and client of the durable network ([decision 0008](0008-durable-network-host-and-web.md)), and two browser UIs: the Durable Web hub and the Web Agent ([decision 0011](0011-web-agent.md)). The owner wants a native desktop app in the style of coding-agent workbenches: projects in a sidebar, agent threads per project (each optionally in its own git worktree), a live transcript with tool calls and approvals, a diff panel, a terminal and git actions. The owner also wants **Agent Tasks**: agent work that runs on a schedule (cron, one-off, interval), on a trigger (file change, new git commit, webhook) or after another task (chains), unattended, including while the app window is closed.

The device host's only schedule today is `JobSchedules`: every N minutes, for a registered `JobDefinition`. It has no cron, no wall-clock time, no one-off run and no free-form prompt. Agent Tasks are therefore new, but they reuse its rules: per-slot receipts so a slot never starts twice, missed slots merged into one run, and a slot skipped while the previous run is active.

The owner chose (2026-11-28):
- a Windows-native UI (WPF on .NET 10 with the Fluent theme);
- a per-user background host that runs threads and tasks; the desktop app is its client;
- cron, one-off, interval, file-change, git-commit and webhook schedules, plus chains;
- HTML mockups of every screen before any app code (approved 2026-11-28).

## Decision

1. **Projects** (none packed):
   - `PiSharp.Agents.Workbench`: the Web Agent's UI-free services (point 2).
   - Agent Tasks in `PiSharp.Durable.Hosting/Tasks/`, under `PISHARP_DURABLE001`, with API routes in `PiSharp.Durable.Server`, a `TaskClient` in `PiSharp.Durable.Client` and `pisharp durable tasks` in the CLI.
   - `PiSharp.Desktop.Host`: a per-user background process that hosts `DurableDeviceHost` and `DurableDeviceServer` on loopback with a bearer token, runs tasks, and starts at sign-in (HKCU Run key, not a Windows service, so it sees the user's git, gh and credentials). Data folder `%LOCALAPPDATA%\PiSharpDesktop`.
   - `PiSharp.Desktop`: the WPF app (`net10.0-windows`), a client of the host through `DurableDeviceClient` and the client's `AgentModel` and transcript reducers. It owns the tray icon.
2. **Workbench extraction (P2).**
   - What moves, unchanged, from `src/PiSharp.WebAgent` to `src/PiSharp.Agents.Workbench`, at the same relative paths and with git history:
     - Credentials (vault, accounts, credential file, sign-in flows, connection tester);
     - Routing (account router, credential source, runtime model catalog, durable models);
     - CustomProviders (models, JSON, store, service, tester);
     - AgentCompare/Workspaces (worktrees and copies, diffs, patches, janitor);
     - Spend contracts, estimation, ledger and guard;
     - Data (`webagent.db`, migrations, settings store), Contracts and Faux;
     - `WebAgentOptions` and `WebAgentDataLock`;
     - from Chat, the services the desktop host shares: `DeviceHostService`, `DeviceModels`, `ChatBindings`, `ChatAccounts`, `ChatException`, and the tool approvals (`WebApproval`, `ApprovalBroker`, `ToolAllowList`).
   - What stays in the Web Agent: every endpoint, page and view, the area modules (DI registration and routes), `AccountChatAccounts` (the chat seam), `RunCaptureHandler`, `WebAgentHost` and `WebAgentIdleExit`.
   - Settings import and export (`DataSettingsSections`) now discovers sections in both assemblies.
   - Namespaces stay `PiSharp.WebAgent.*` for now, so the Web Agent and its tests change only in their references. Types stay `internal` where they were, and the library grants `InternalsVisibleTo` to the Web Agent, its tests and the desktop projects. `PiSharp.ModelRuntime` grants it to the library and the desktop host.
   - The library uses the ASP.NET Core shared framework for Data Protection, logging and hosting, as the Web Agent did, and references `PiSharp.Web.Common` only for `ProviderLogos`.
   - Two seams replace references back into the Web Agent:
     - `BillingModes.PlanName` (`SettingsText.Plan` now calls it);
     - `AccountRouter.NeedsHttpTransport`, a hook the Web Agent sets from a module initializer (`Runs/RunHttpRouting.cs`) to `RunHttpScope.Current is { NeedsHttp: true }`. The router therefore still picks Codex's SSE transport for a call the run capture hook must see.
   - Source-path citations were updated: `WorkspaceCases` scans the moved workspace files, `gap-status-mapping.mjs` and `gap-status-2026-11-08.json` name the new paths, and `sync-1.5.0-applicability.json` keeps its sealed `historicalPisharp` with the new `pisharp` paths.
3. **Agent Tasks (P3–P5).**
   - Each run creates a normal durable session, so every run is a thread the app can open.
   - Each run writes a run record (status, session and agent, worktree, cost, summary).
   - Approval policies for unattended runs: an auto-allow list, pause and notify, or deny.
   - Each task also sets an overlap policy, a missed-run policy, a timeout and a budget cap.
   - Chains pass `{{previous.*}}` values to the next task.
   - The routes, the host process and its `/v1/desk` API are specified in [docs/desktop-host-api.md](../desktop-host-api.md).
   - Built (P3–P5):
     - Tasks and runs live in catalog version 8 (`agent_tasks`, `agent_task_runs`, and a task scope on `trigger_credentials`).
     - A run's id is derived from what admitted it (the slot, the change or commit a trigger saw, the webhook's Idempotency-Key or the
       upstream run), so the run row is its receipt. The run's session uses the run id as its `SpawnKey`, and its message or job uses it
       as its request id, so repeating any step after a crash is safe.
     - Cron schedules use Cronos (MIT) with a time zone. A time in a DST gap runs at the end of the gap, and a time that happens twice
       runs once.
     - File-change triggers use a FileSystemWatcher with a debounce. The next pass compares file write times and sizes with the last ones
       it saw, so a change made while the device was off fires on start. Git-commit triggers read loose refs and packed-refs, with
       `git rev-parse` as the fallback.
     - The host enforces the approval policy and the budget cap; Hosting stores and exposes them.
   - Wired into the desktop host (`PiSharp.Desktop.Host/Tasks/TaskWiring.cs`):
     - The host runs tasks. It makes worktree-per-run and reuse-worktree workspaces, reads each run's files and diff from git, and reports
       a run whose approval waits in its broker as `waiting`.
     - The task's approval policy becomes the run session's `WebApproval` override while the run is active. Its approvals have source
       `task-run`, and "always" adds the approved call to the task's allow list.
     - The budget cap is a small decorator over the host's models, not the Workbench Spend Guard, whose ledger and approvals the host
       doesn't register. It counts each run's usage cost (in memory, from the host's start), refuses further requests at the cap, and
       stops the run through the new `DurableDeviceOptions.TaskRunStop` hook with error `budget reached`. The new `TaskRunCost` hook
       records each run's `costUsd`.

## Not done yet

- The WPF app (shell, threads, diff, terminal, git, tasks UI, packaging and CI).
- Agent Tasks in the host: a run's spend and its start commit are kept in memory only. After a host restart a resumed run's budget
  counts from zero, and its diff is taken against the base branch (worktree-per-run) or HEAD. Task-run budgets don't go through the Spend
  Guard's ledger, so they don't show on the Web Agent's spend pages.
- Renaming the moved namespaces to `PiSharp.Agents.Workbench.*`.
