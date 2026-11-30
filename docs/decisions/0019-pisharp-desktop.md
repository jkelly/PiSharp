# PiSharp Desktop: a Windows agent workbench and scheduled Agent Tasks on Pi Durable

Status: plan approved by the project owner on 2026-11-28; mockups (phase P1) approved on 2026-11-28; phases P2–P9 built on branch `feature/desktop` on 2026-11-28 (local commits, not pushed or merged), with a real-model check of threads and every task trigger. Nothing is packed or released. The plan, its status and the mockups are kept outside the repository, in the owner's planning folder (`PiSharp Desktop\PLAN.md`, `Mockups\`).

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

4. **Packaging, CI and docs (P9).**
   - `tools/desktop/publish-desktop.ps1` publishes the app and the host self-contained for `win-x64` into one folder, because the app
     starts the host from its own folder. It zips the folder as `artifacts/desktop/PiSharp.Desktop-win-x64-<version>.zip`, with
     `README.txt`, `LICENSE`, `THIRD-PARTY-NOTICES.md` and `licenses/`.
     - Files both publishes carry are mostly identical; where they differ, the higher file version wins, else the app's copy.
     - A RID-specific restore rewrites every `packages.lock.json` in the graph, so the script puts the lock files back afterwards.
     - There is no installer, no signing and no single-file build. The WebView2 runtime is not bundled: Windows 11 has it, and Windows 10
       users install it.
   - `tools/desktop/smoke-desktop.ps1` starts the published host (`--faux --port 0 --no-autostart`) on a temporary data folder. It checks
     `/healthz` and `/v1/desk/status`, then checks that the app, on the same folder, stays up beside it.
   - `.github/workflows/desktop.yml` (Windows) builds the Desktop projects and runs `PiSharp.Desktop.Host.Tests`, `PiSharp.Desktop.Tests`
     and `PiSharp.Desktop.Panels.Tests --skip-ui`. The panels' `ui.` cases run in a step that may fail without failing the job. Then it
     publishes, smoke-runs and uploads the zip. Linux jobs never build the Windows projects; `EnableWindowsTargeting` keeps the weekly
     audit's restore of `PiSharp.slnx` working.
   - The user guide is [docs/desktop.md](../desktop.md), also on the site as `/docs/guides/desktop/`. The notices cover the zip's packages.

## Not done yet

- The rest of the desktop app (the full task editor; see the phases in the plan).
- A signed installer (MSIX or MSI), a Windows ARM64 build and auto-update. The zip is unsigned. Since 2026-11-30 the tag release builds it with the release version and attaches it to the GitHub release (`release.yml` calls `desktop.yml`); the first release to carry it is the one after 1.7.0.1.
- Proof that the CI job's UI and smoke steps pass on a hosted runner. Locally, on Windows 11 with WebView2 present, the published app
  and host ran together.
- Agent Tasks in the host: a run's spend and its start commit are kept in memory only. After a host restart a resumed run's budget
  counts from zero, and its diff is taken against the base branch (worktree-per-run) or HEAD. Task-run budgets don't go through the Spend
  Guard's ledger, so they don't show on the Web Agent's spend pages.
- Renaming the moved namespaces to `PiSharp.Agents.Workbench.*`.
