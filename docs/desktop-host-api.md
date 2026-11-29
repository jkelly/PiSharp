# PiSharp Desktop: host process and API contract

Decision 0019. This is the contract between the parts of PiSharp Desktop, so they can be built at the same time:
- **Agent Tasks** in `PiSharp.Durable.Hosting/Tasks`, with routes in `PiSharp.Durable.Server` and a client in `PiSharp.Durable.Client`;
- the **host process** `PiSharp.Desktop.Host`;
- the **WPF app** `PiSharp.Desktop`.

A part that needs to change the contract changes this file in the same commit.

All JSON is camelCase. Times are Unix milliseconds (UTC). Every route needs `Authorization: Bearer <device token>` (or `X-DPI-Token`), as every `/v1` route of the durable device server does.

## 1. Host process (`PiSharp.Desktop.Host`)

- **Executable:** `PiSharp.Desktop.Host.exe`, a console/worker app on `net10.0` with no window.
- **Arguments:**
  - `--data <dir>`: default `%LOCALAPPDATA%\PiSharpDesktop`, or `PISHARP_DESKTOP_DATA`.
  - `--port <n>`: default 4795. `0` picks a free port, which tests use.
  - `--faux`: faux models only, no provider code.
  - `--faux-metered`: `--faux` whose answers report usage at the Workbench `FauxPricing` list price (tests of task budgets).
  - `--no-autostart`: don't write the HKCU Run entry.
  - `--exit-when-parent-exits <pid>`: used by tests.
  - `PISHARP_DESKTOP_TASK_POLL_MS` (environment, 10 to 600000): the Agent Tasks scheduler's poll instead of 15 s (tests).
- **Address:** it listens only on `http://127.0.0.1:<port>`.
- **One host per data folder:** a second start on a folder in use exits with code 2 and the message `Another PiSharp Desktop host is running on <dir>.` (on standard error). The lock is the Workbench's `webagent.lock`, so a Web Agent can't share the folder either. Bad arguments exit with code 1.
- **Data folder:**
  - `device\`: the `DurableDeviceHost` data. Every session is a thread or a task run.
  - `keys\`, `webagent.db`, `credentials.json`: accounts, settings, spend and the custom providers. The Workbench services use `WebAgentOptions { DataDirectory = <data> }`.
  - `desk.json`: the projects, and what each thread adds to its session (project, workspace, branches, worktree, access mode). Not a secret.
  - `worktrees\`: the threads' (and task runs') git worktrees.
  - `host.json`: discovery, written after the server listens and deleted on a clean stop: `{ "url": "http://127.0.0.1:4795", "pid": 1234, "version": "1.7.0", "startedAt": 0, "dataDirectory": "..." }`.
  - `token`: the bearer token, one line, readable by the current user only (a Windows ACL with only the user). A `device\token` left by `pisharp durable serve` is copied when the folder has none.
  - `logs\host-YYYYMMDD.log`.
- **Autostart:** the HKCU Run value `PiSharp Desktop Host` runs `"<exe>" --data "<dir>"`. It is written at start unless `--no-autostart` or `--faux`; `status.autostart` is true when the value runs this host on this folder. Off Windows it is always off and turning it on is `400`. `PISHARP_DESKTOP_AUTOSTART_KEY` moves the key under HKCU (tests).
- **`--faux`:** the faux models and catalog, and an offline credentials area that reads no environment (no environment accounts, no sign-in).
- **Finding the host (the app):**
  1. Read `host.json` and `token`.
  2. Call `GET /healthz`.
  3. If that fails, start `PiSharp.Desktop.Host.exe` from the app's own folder, detached, and poll `host.json` and `/healthz` for up to 15 s.
- **Models:** the Workbench `AccountRouter` / `WebDurableModels` (real accounts), or the faux models with `--faux`.
- **Session registry:** the durable default plus `WebApproval` (Workbench `Chat/WebApproval.cs`) with one `ApprovalBroker`.

## 2. Desktop routes (`/v1/desk/...`, served by the host beside the durable `/v1` API)

| Route | Body / answer |
| --- | --- |
| `GET /v1/desk/status` | `{ version, pid, startedAt, dataDirectory, faux, autostart, tasksPaused, threadsRunning, approvalsWaiting }` |
| `POST /v1/desk/stop` | `{}`: the host stops cleanly (tasks are not run while it's stopped). |
| `PUT /v1/desk/autostart` | `{ enabled }` → `{ enabled }` |
| `GET /v1/desk/projects` | `[Project]` |
| `POST /v1/desk/projects` | `{ path, name? }` → `Project` (the path must exist) |
| `DELETE /v1/desk/projects/{id}` | `204` (its threads are kept) |
| `GET /v1/desk/threads` | `[Thread]`, newest first |
| `POST /v1/desk/threads` | `NewThread` → `Thread`. The first message is sent if one is given. |
| `PATCH /v1/desk/threads/{sessionId}` | `{ name?, accessMode?: "ask" \| "allowList" \| "auto" \| null }` → `Thread` |
| `DELETE /v1/desk/threads/{sessionId}?removeWorktree=true` | `204` |
| `GET /v1/desk/approvals` | `[Approval]` |
| `POST /v1/desk/approvals/{id}` | `{ choice: "allow-once" \| "always" \| "deny", reason? }` → `204`. `always` adds a grant for this thread (a task run: for the task). |
| `GET /v1/desk/events` | SSE. Events: `approvals` (data `[Approval]`), `threads` (data `[Thread]`), `status` (data status), `tasks` (data `{ taskId?, runId? }`, see section 3). One snapshot of each is sent on connect. |
| `GET /v1/desk/models` | `{ providers: [{ id, name, logoKey, connected, models: [{ id, name, reasoning, contextWindow, inputPrice?, outputPrice? }] }], default: { provider, modelId } \| null }` |
| `GET /v1/desk/settings/tools` / `PUT` | Workbench `ToolsSettings` JSON: `{ workingDirectory, approvalMode: "ask" \| "allowList" \| "auto", allowList: [ToolAllowRule] }` |
| `GET /v1/desk/accounts` | `[{ id, provider, label, kind: "apiKey" \| "oauth" \| "environment" \| "ambient", status, masked?, plan? }]` |
| `POST /v1/desk/accounts/api-key` | `{ provider, key, label? }` → account |
| `DELETE /v1/desk/accounts/{id}` | `204` |
| `POST /v1/desk/accounts/sign-in` | `{ provider: "openai-codex" \| "github-copilot", method: "browser" \| "deviceCode" }` → `{ flowId, url?, userCode?, verificationUrl? }` |
| `GET /v1/desk/accounts/sign-in/{flowId}` | `{ state: "pending" \| "done" \| "failed", error?, accountId? }` |

The types:
- `Project` = `{ id, name, path, isGitRepository, branch? }`
- `NewThread` = `{ projectId, workspace: "in-place" | "worktree", baseBranch?, branch?, model: { provider, modelId } | null, thinkingLevel?, accessMode?: "ask" | "allowList" | "auto", planMode?: bool, firstMessage?, name? }`
- `Thread` = `{ sessionId, agentId, projectId, name, cwd, workspace, branch?, worktreePath?, baseBranch?, createdAt, busy, waiting, taskRunId?, agentTaskId?, model }`
  - `waiting` is true when an approval or question is open.
  - `taskRunId` is set when an Agent Task started the thread.
- `Approval` = `{ id, sessionId, agentId, toolTaskId, callId, tool, arguments, createdAt, source: { kind: "thread" | "task-run", agentTaskId?, runId? } }`
  - `id` is `<sessionId>.<toolTaskId>`.

How the host answers (`PiSharp.Desktop.Host`):
- Errors are the device API's `{ error: { code, message } }` with its codes and statuses (`invalid` 400, `unauthorized` 401, `not_found` 404, `conflict` 409, `too_large` 413).
- `POST /v1/desk/projects` with a folder that already is a project returns that project.
- `GET /v1/desk/threads` lists every session of the device, including ones made through `/v1` or by a task; `projectId` is null when none is known. `Thread` also carries `accessMode?`, the thread's own mode when it has one.
- A thread without `model` gets Settings › Defaults' model, else the first model of the first connected provider. Its access mode replaces Settings › Tools' mode for that thread: `ask` asks before every writing call, `allowList` uses Settings › Tools' allow-list, `auto` asks nothing.
- `worktree` threads get `<data>\worktrees\t-<id>` on a new `branch` (default `desk/t-<id>`) from `baseBranch` (default the project's current branch). Git runs with no hooks and no fsmonitor.
- `PATCH /v1/desk/threads/{sessionId}` with `accessMode` stores the mode in `desk.json` (a session without a record, such as a task run's,
  gets one), and the thread's next tool call is judged by it. `null` goes back to Settings › Tools. A bad mode is `400`, and nothing changes.
  `name` and `accessMode` can be sent together.
- While a task run is active (`queued`, `running` or `waiting`), its session is judged by its task's approval policy instead (section 3),
  and its approvals have source `task-run`. After the run ends, the thread is judged like any other thread, and keeps `taskRunId` and
  `agentTaskId`.
- `tasks` events come from two places. Each run change sends `{ taskId, runId }`, with fresh `threads` and `status`. A task's own change
  (create, change, pause, delete, `pause-all`) sends `{ taskId }`, or `{}` for `pause-all`/`resume-all`. `status.tasksPaused` is
  `pause-all`'s state, which the tray's "pause all" sets with `POST /v1/tasks/pause-all`.
- `DELETE /v1/desk/threads/{sessionId}` archives the session (as the Web Agent deletes a chat: it moves to `device\archive\`, nothing is deleted). `removeWorktree=true` also runs `git worktree remove --force`; the branch is kept.
- `POST /v1/desk/approvals/{id}`: `404` when nothing waits under that id, `409` when it was already decided. `always` grants the exact call (the bash or powershell command as run, else the tool) to the thread until the host restarts. On an active task run's approval it adds the call to the task's allow list instead (section 3).
- `GET /v1/desk/models` leaves out models Settings › Models hides. A provider is `connected` when it needs no credentials or its active account is connected.
- `POST /v1/desk/accounts/sign-in` is `400` with `--faux` (offline).

Threads use the durable API for everything else: messages (`POST /v1/sessions/{s}/agents/{a}/messages`), the live transcript (`GET .../events` SSE, reduced with `PiSharp.Durable.Client`'s `AgentModel` and transcript items), abort, config (model, thinking), plan mode, questions (`/interactions`), compact and fork.

## 3. Agent Tasks (`/v1/tasks`, in `PiSharp.Durable.Server`; types in `PiSharp.Durable.Hosting/Tasks`)

### AgentTask

```json
{
  "id": "t_8f3e21aa", "name": "Nightly dependency audit", "enabled": true, "revision": 3, "createdAt": 0, "updatedAt": 0,
  "target": { "kind": "prompt", "prompt": "..." },
  "cwd": "E:\\repo", "projectId": "p_...", "model": { "provider": "anthropic", "modelId": "claude-haiku-5-5" }, "thinkingLevel": "low",
  "workspace": { "mode": "in-place" },
  "schedule": { "kind": "cron", "expression": "0 3 * * *", "timeZone": "local" },
  "triggers": [],
  "chain": null,
  "approvals": { "mode": "auto-allow", "allow": [ { "tool": "bash", "prefix": "dotnet list" } ] },
  "overlap": "skip", "missed": "run-once", "timeoutMinutes": 60, "budgetUsd": null,
  "nextAt": 0, "lastRun": null
}
```

- `target`:
  - `{ kind: "prompt", prompt }`;
  - `{ kind: "job", jobId, input }`: a registered `JobDefinition`, run with `RunJobAsync`.
- `workspace.mode`:
  - `in-place`;
  - `worktree-per-run`: needs `baseBranch`; `branchTemplate` defaults to `task/{task}-{run}`;
  - `reuse-worktree`: `branch`.

  The host's `DurableDeviceOptions.PrepareTaskWorkspace` hook makes worktrees. Without it only `in-place` is accepted.
- `schedule`: null (triggers or chain only), or one of:
  - `{ kind: "cron", expression, timeZone }`: 5-field cron. `timeZone` is a Windows/IANA id or `local`;
  - `{ kind: "once", at }`;
  - `{ kind: "interval", everyMinutes, anchorAt }`.
- `triggers[]`:
  - `{ kind: "file-change", globs: ["docs/**/*.md"], debounceSeconds: 30 }`: relative to `cwd`;
  - `{ kind: "git-commit", ref: "refs/remotes/origin/main", pollSeconds: 60 }`;
  - `{ kind: "webhook" }`: allows `POST /v1/tasks/{id}/trigger`.
- `chain`: `{ afterTaskId, on: "success" | "failure" | "finished" }`.
- `approvals.mode`:
  - `auto-allow`: the listed rules run, and anything else that changes state pauses and asks;
  - `ask`: every writer asks;
  - `deny`: the listed rules run, and anything else is refused without asking.

  `allow[]` uses the Workbench `ToolAllowRule` shape.
- `overlap`:
  - `skip`: a due run is recorded as `skipped` while one is active;
  - `queue`: one run waits and starts when the active one ends;
  - `parallel`.
- `missed`: when the host was off past one or more slots:
  - `run-once`: one catch-up run;
  - `skip`: record one `skipped` run and wait for the next slot.
- `timeoutMinutes`: the run is aborted and marked `failed` with error `timed out`.
- `budgetUsd`: a cap per run, or null. The desktop host enforces it (see "How the desktop host runs tasks" below).

### AgentTaskRun

```json
{ "id": "r_...", "taskId": "t_...", "taskRevision": 3, "taskName": "...",
  "reason": { "kind": "cron", "detail": "0 3 * * *" }, "slot": 0,
  "status": "running", "sessionId": "...", "agentId": 1, "submissionId": 5, "jobTaskId": null, "cwd": "...", "branch": null,
  "queuedAt": 0, "startedAt": 0, "endedAt": null, "summary": null, "error": null, "costUsd": null, "files": null, "diff": null }
```

- `submissionId` is set for a prompt run, `jobTaskId` (the job's durable task) for a job run.
- `files` and `diff` are what the run changed, from the host's `CollectTaskRunChanges` hook (null without it; the diff is cut to 100 000
  characters).

- `reason.kind` is one of `cron`, `once`, `interval`, `file-change`, `git-commit`, `webhook`, `chain` or `manual`. Its `detail` holds:
  - the changed files, for `file-change`;
  - the commit sha, for `git-commit`;
  - the upstream run id, for `chain`.
- `status` is one of `queued`, `running`, `waiting` (an approval or question is open), `succeeded`, `failed`, `cancelled` or `skipped`.
- `summary` is the last assistant message of the run, cut to 4000 characters.
- **Runs exactly once.** A slot's run id is derived from `(taskId, revision, slot)`. The run's session is created with `SpawnKey = runId`, and its message is sent with `RequestId = runId`. A restart therefore never starts a slot twice and never sends twice. Runs left `running` or `waiting` resume being watched after a restart.
- **Chained runs** get the previous run in their prompt through `{{previous.summary}}`, `{{previous.status}}`, `{{previous.thread}}` (session id), `{{previous.files}}` and `{{previous.diff}}`. The last two are empty unless the host's workspace hook supplies them. `{{task.name}}`, `{{run.id}}` and `{{run.started}}` work in every prompt.

### Routes

| Route | |
| --- | --- |
| `GET /v1/tasks` | `[AgentTask]` |
| `POST /v1/tasks` | AgentTask without `id`, `revision`, timestamps or `nextAt` → `201` with the AgentTask |
| `GET /v1/tasks/{id}` / `PATCH` / `DELETE` | A `PATCH` replaces the given top-level fields and bumps `revision`. `DELETE` → `{ ok: true }`; it cancels the task's queued runs and revokes its trigger credentials, and its runs stay in the history. |
| `POST /v1/tasks/{id}/run` | `{}` → the AgentTaskRun of a manual run (overlap rules apply). |
| `POST /v1/tasks/{id}/pause` / `resume` | → AgentTask |
| `GET /v1/tasks/{id}/preview?count=5` | `{ times: [ms], description }`, the next fire times of its schedule (none without one). |
| `POST /v1/tasks/preview` | `{ schedule, count? }` → `{ times, description }`. Checks an unsaved schedule and describes it ("At 03:00 every day"); a bad schedule is `400`. |
| `GET /v1/tasks/{id}/runs?limit=50` | `[AgentTaskRun]`, newest first |
| `GET /v1/task-runs?limit=&status=&taskId=&before=` | `[AgentTaskRun]` |
| `GET /v1/task-runs/{id}` / `POST /v1/task-runs/{id}/cancel` | |
| `POST /v1/tasks/{id}/trigger` | Webhook: `{ detail? }` → `202` with the run. It accepts the device token or a trigger credential restricted to this task (`dpi_trigger_…`, the existing `TriggerCredentials` with `taskId`). An `Idempotency-Key` header makes a repeated delivery answer the same run. A task without a webhook trigger is `400`; a paused task (or every task paused) is `409`. |
| `POST /v1/tasks/pause-all` / `resume-all` | → `{ paused }` |
| `POST /v1/trigger-credentials` | The existing route also takes `{ taskId }`: a credential with scope `task:trigger` that may only call that task's webhook route. A schedule-scoped or unrestricted trigger credential cannot call task routes. |

Changes are announced on the device change feed (`DeviceChangeKind.Tasks`, with `DeviceChange.TaskId` and `RunId`) and on `/v1/events` as
`{ type: "tasks", taskId?, runId? }`: a task change names the task, a run change names both. A client reads what the frame names.

Pausing and resuming:

- A paused task (`pause`, or `enabled: false`) admits no slots, triggers or chained runs; a run by hand still starts. Resuming it counts its
  schedule from the resume and takes a new first look of its triggers, so nothing that passed while it was paused fires.
- `pause-all` stops every schedule, trigger and chain. Slots that pass while every task is paused follow each task's `missed` policy on
  `resume-all`, as if the device had been off, and file changes made meanwhile fire.
- A trigger's first look (on create, after a change of its triggers or cwd, or on resume) only records the files or commit it sees.
- Deleting a task that others chain after leaves their `chain` pointing at the missing id; they no longer run as a chain.

How the desktop host runs tasks (`PiSharp.Desktop.Host`, `Tasks/TaskWiring.cs`):

- **Workspaces.**
  - `worktree-per-run` makes `<data>\worktrees\run-<runId>` on `branchTemplate` from `baseBranch`.
  - `reuse-worktree` makes `<data>\worktrees\task-<taskId>` on `branch` once, and later runs reuse it. `branch` defaults to `task/<taskId>`.
  - A workspace that can't be made (not a repository, a bad branch) fails the run: `The run could not start: …`.
- **`files` and `diff`** are what changed in the run's cwd since it started: `git diff <start>` plus untracked files. An untracked text file
  appears in the diff as a new file. Nothing is staged.
  - The start is the worktree's HEAD when it was made, or, in place, the cwd's HEAD at the run's first model request.
  - After a host restart, the start is `baseBranch`'s commit (worktree-per-run) or HEAD.
  - A cwd that isn't a git work tree records nothing.
- **Approvals.** While the run is active, the policy replaces Settings › Tools for its session:
  - `auto-allow`: calls the allow rules match run, and every other writing call asks;
  - `ask`: every writing call asks, and the allow list is not used;
  - `deny`: calls the allow rules match run, and every other writing call is denied as soon as it is registered. Its approval may show
    for a moment.

  A rule's `prefix` allows that command with any arguments after it (the Workbench pattern `<prefix> *`, with the prefix's `*` taken
  literally). A rule without one allows the whole tool. Read-only tools never ask. A run whose approval waits is `waiting`.
- **"Always"** on a task run's approval adds the approved call to the task's `approvals.allow` (a `PATCH`-like change that bumps
  `revision`), so later runs have it. A bash or powershell command becomes a `prefix` rule of that exact command; any other tool becomes a
  whole-tool rule. On an `ask` task, whose list is not used, it grants the call to this run's thread until the host restarts.
- **`budgetUsd`.**
  - The host adds up the usage cost of each run's model answers (`usage.cost.total`), in memory from the host's start.
  - Once the total reaches the cap, the run is aborted and `failed` with error `budget reached`, and further requests of its session are
    refused.
  - The total is the run's `costUsd`, also when there is no budget.
  - This is not the Workbench Spend Guard, which the host doesn't register.

The capability manifest (`contracts/durable-capabilities.json`, `GET /v1/capabilities`) lists the routes as feature `agent-tasks` v1.

CLI: `pisharp durable tasks list|create|show|run|pause|resume|runs|cancel|delete|preview` (`--device`, `--json` as the other durable
commands). `create` takes `--file <task.json>` and options (`--name`, `--prompt`, `--cwd`, `--cron` with `--tz`, `--every`, `--at`,
`--model`, `--overlap`, `--timeout`, `--webhook`, `--paused`) that override the file. `preview` takes a task id or the schedule options.

### Hosting API (C#)

- `DurableDeviceHost`:
  - `Tasks()`, `AgentTask(id)` (or null), `CreateTaskAsync` (an `AgentTaskDefinition` or the wire `JsonObject`), `UpdateTaskAsync(id,
    JsonObject patch, expectedRevision?)` (the `PATCH` route) and `UpdateTaskAsync(AgentTaskDefinition)` (replaces every field),
    `SetTaskEnabledAsync(id, enabled)`, `DeleteTaskAsync`, `RunTaskNowAsync`, `TriggerTaskAsync(id, reason, dedupeKey)`;
  - `TaskRuns(query)`, `TaskRun(id)`, `CancelTaskRunAsync`;
  - `PreviewSchedule(schedule, count)`, `PauseAllTasks(bool)`, `TasksPaused` (bool getter);
  - `TaskRunForSession(sessionId)`, which returns the run or null;
  - `IssueTaskTriggerCredentialAsync(taskId, label, expiresInHours)`, a webhook credential restricted to one task;
  - `TickTasksAsync()`, one scheduler pass, for a host without `RunTasks` (tests call it to step the scheduler).
- `TaskSchedules` (static): `Next`, `Latest`, `Preview` and `Describe` of a `TaskSchedule`; `GitRefs.Read(cwd, ref)` reads a commit the way
  the git-commit trigger does.
- `DurableDeviceOptions`:
  - `RunTasks` (default false);
  - `TaskPollInterval` (15 s); a running run's session commit also wakes the scheduler;
  - `PrepareTaskWorkspace: Func<AgentTaskDefinition, AgentTaskRun, CancellationToken, Task<TaskWorkspace>>?`, where `TaskWorkspace(Cwd, Branch?)`;
  - `CollectTaskRunChanges: Func<AgentTaskDefinition?, AgentTaskRun, CancellationToken, Task<TaskRunChanges?>>?`, where
    `TaskRunChanges(Files, Diff)`: called as a started run ends (the task is null when it was deleted), for `files`, `diff` and
    `{{previous.files}}` / `{{previous.diff}}`;
  - `IsTaskRunWaiting: Func<AgentTaskRun, bool>?`: lets the host report a running run as `waiting` (an approval its own gate holds) beside the
    durable session's open questions;
  - `OnTaskRunChanged: Action<AgentTaskRun>?`, called after each change of a run, outside the scheduler's lock;
  - `TaskRunStop: Func<AgentTaskRun, string?>?`: a non-empty answer stops a running run (aborted as a timeout is, then `failed` with that
    error), checked before its answer is read. The desktop host uses it for `budgetUsd`;
  - `TaskRunCost: Func<AgentTaskRun, double?>?`: the run's `costUsd`, read as a started run ends (null keeps the stored cost).
- `TaskToolRule(Tool, Prefix?)` is the `approvals.allow[]` item (`{ tool, prefix }`; `command` is read as another name for `prefix`).
- Everything is `[Experimental("PISHARP_DURABLE001")]`, as the rest of the assembly is.

## 4. App (`PiSharp.Desktop`)

- `net10.0-windows` WPF with the Fluent theme, dark by default with a light theme. The colours come from the approved mockups' tokens (`Themes/Dark.xaml`, `Themes/Light.xaml`).
- MVVM with CommunityToolkit.Mvvm.
- `Services/HostConnection` finds or starts the host (section 1). It wraps `DurableDeviceClient` plus a small `DeskClient` for `/v1/desk` and a `TaskClient` for `/v1/tasks`.
- Screens match the approved mockups:
  - sidebar (projects → threads, Tasks, Runs, Inbox, Settings);
  - thread (transcript, composer, approvals and questions, plan review);
  - right panel (Diff, Terminal, Git), from `PiSharp.Desktop.Panels`;
  - Tasks, task editor, Runs, Inbox, Settings;
  - command palette (Ctrl K);
  - tray icon and Windows notifications.
