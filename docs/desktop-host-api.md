# PiSharp Desktop: host process and API contract

Decision 0019. This is the contract between the parts of PiSharp Desktop, so they can be built at the same time:
- **Agent Tasks** in `PiSharp.Durable.Hosting/Tasks`, with routes in `PiSharp.Durable.Server` and a client in `PiSharp.Durable.Client`;
- the **host process** `PiSharp.Desktop.Host`;
- the **WPF app** `PiSharp.Desktop`.

A part that needs to change the contract changes this file in the same commit.

All JSON is camelCase. Times are Unix milliseconds (UTC). Every route needs `Authorization: Bearer <device token>` (or `X-DPI-Token`), as every `/v1` route of the durable device server does.

**The app session key (security review 2026-12-17, M2).** Agents run as the user and can read `token`, so the token alone doesn't open the routes that widen what an agent may do. These also need `X-PiSharp-App-Key: <key>`, a random key the app keeps in memory, and answer `403 forbidden` without it: `POST /v1/desk/approvals/{id}`; `PATCH /v1/desk/threads/{id}` with an `accessMode` other than `"ask"` (`null` included); `POST /v1/desk/threads` with `accessMode` `allowList` or `auto`; `PUT /v1/desk/settings/tools`, `/settings/outside-clients`, `/computer/settings`, `/computer/threads/{id}`, `/computer/tasks/{id}`; `PATCH /v1/desk/threads/{id}/config` and `/plan-mode`; `POST /v1/desk/threads/{id}/interactions/{taskId}`; the `/v1/sessions/{s}/agents/{a}` routes `interactions/{taskId}`, `jobs/{taskId}/approval`, `demo/jobs/{taskId}/approval` and `PATCH plan-mode`; and every proxied request but `GET` (`/v1/desk/network/peers/{id}/proxy/...`). Trust and command lines need it too: `POST /v1/desk/mcp/servers`, `PUT` and `PATCH /v1/desk/mcp/servers/{name}` (a user server runs its command as soon as it is saved, so a token-only add is refused rather than stored untrusted), `PATCH /v1/desk/script-tools/{name}`, `PUT /v1/desk/harnesses/trust/{projectId}` and `PUT /v1/desk/settings/harnesses`. So does an Agent Task whose approvals would be looser than ask (mode `auto-allow`, or any `allow` rule; approvals without a mode count as loose): `POST /v1/tasks` with such approvals, and `PATCH /v1/tasks/{id}` that sets them, or that changes anything but `enabled` and `name` of a task that has them. A task that asks still works with the token alone, as do running, pausing and deleting any task. Over `/v1/desk/mcp` the same rules hold: `desk_start_thread` with an `accessMode` other than `"ask"`, `desk_add_mcp_server`, `desk_update_mcp_server` with a `config`, and `desk_create_task` or `desk_update_task` that would need the key are refused. Routes that run a program, set a path or argument that later runs, or hand out a credential need the key as well: `POST /v1/desk/mcp/import` (refused, not stored untrusted: a user server is always trusted), `PUT /v1/desk/local-models/settings` and `POST /v1/desk/local-models` (llama-server's path and arguments), `POST /v1/desk/accounts/api-key` and `POST /v1/desk/custom-providers`, `/import`, `/overrides` and `/test` (a value starting with `!` is a shell command, and a base URL receives the key), `POST /v1/desk/network/pair/start`, `PUT /v1/desk/network/settings`, `PATCH /v1/desk/network/clients/{id}`, `POST /v1/desk/network/peers/pair` and `/peers/manual`, `PATCH /v1/desk/network/peers/{id}`, `POST /v1/trigger-credentials` and `POST /v1/sessions/{s}/judgments/{id}/decision`. `GET /v1/desk/network` returns the open offer's `code` and `pairString` empty without the key. A thread or session made without the key and without an `accessMode` (`POST /v1/desk/threads`, `POST /v1/sessions`, `desk_start_thread` over `/v1/desk/mcp`) is stored as `ask`, whatever Settings › Tools says; the app's own creates still follow the global mode. Work sent to a session that runs without asking (its access mode, an active task run's approvals, else the global mode, is not `ask`) needs the key: `POST /v1/sessions/{s}/agents/{a}/messages` (prompts, steering and follow-ups), `.../jobs`, `.../demo/jobs`, `POST /v1/sessions/{s}/research`, `/source-checks`, `/judgments`, `/artifacts/{id}/actions/{action}`, `/tasks/{taskId}/signals` and `POST /v1/desk/threads/{id}/messages`; so outside MCP clients and scripts can drive only threads that ask. Paired devices are judged by their scopes instead. The host learns the key from the app that starts it (`--app-key-stdin`: the first line of standard input) or from `POST /v1/desk/app-session` `{ key }` (with the token), which it accepts only on loopback from `PiSharp.Desktop.exe` in the host's own folder; a later claim replaces the key. Everything else works with the token alone.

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
  - `token`: the bearer token, one line, readable by the current user only (a Windows ACL with only the user). A `device\token` left by `pisharp durable serve` is copied when the folder has none. It stays the same across restarts, because outside MCP clients and scripts keep a copy.
  - `logs\host-YYYYMMDD.log`.
- **Autostart:** the HKCU Run value `PiSharp Desktop Host` runs `"<exe>" --data "<dir>"`. It is written at start unless `--no-autostart` or `--faux`; `status.autostart` is true when the value runs this host on this folder. Off Windows it is always off and turning it on is `400`. `PISHARP_DESKTOP_AUTOSTART_KEY` moves the key under HKCU (tests).
- **`--faux`:** the faux models and catalog, and an offline credentials area that reads no environment (no environment accounts, no sign-in).
- **Finding the host (the app):**
  1. Read `host.json` and `token`.
  2. Call `POST /v1/desk/host-proof` `{ nonce }` without the token (security review 2026-12-17, M5). The host answers `{ proof, version }`, where `proof` is base64url HMAC-SHA256 keyed by the token over `pisharp-desktop-host-proof/v1\n<nonce>\n<port the request came in on>`. The app sends the token only when the proof matches, and never to `/healthz`. The route is refused on the network listener.
  3. Claim an app session (`POST /v1/desk/app-session`, see above); a refusal is not an error.
  4. If step 2 fails, start `PiSharp.Desktop.Host.exe --data <dir> --app-key-stdin` from the app's own folder, detached, write the app key on its standard input, and poll `host.json` and the proof for up to 15 s.
- **Listeners:** `http://127.0.0.1:<port>` takes the token. The network listener (section 9) refuses it (`401`) and takes only paired devices' tokens.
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
| `PATCH /v1/desk/threads/{sessionId}` | `{ name?, accessMode?: "ask" \| "allowList" \| "auto" \| null, settled?: bool, archived?: bool }` → `Thread` |
| `DELETE /v1/desk/threads/{sessionId}?removeWorktree=true` | `204`. Deletes the thread for good. |
| `GET /v1/desk/approvals` | `[Approval]` |
| `POST /v1/desk/approvals/{id}` | `{ choice: "allow-once" \| "always" \| "deny", reason? }` → `204`. `always` adds a grant for this thread (a task run: for the task). |
| `GET /v1/desk/events` | SSE. Events: `approvals` (data `[Approval]`), `threads` (data `[Thread]`), `status` (data status), `tasks` (data `{ taskId?, runId? }`, see section 3). One snapshot of each is sent on connect. |
| `GET /v1/desk/models` | `{ providers: [{ id, name, logoKey, connected, models: [{ id, name, reasoning, contextWindow, inputPrice?, outputPrice?, thinkingLevels? }] }], default: { provider, modelId } \| null }` |
| `GET /v1/desk/settings/tools` / `PUT` | Workbench `ToolsSettings` JSON: `{ workingDirectory, approvalMode: "ask" \| "allowList" \| "auto", allowList: [ToolAllowRule] }` |
| `GET /v1/desk/accounts` | `[{ id, provider, label, kind: "apiKey" \| "oauth" \| "environment" \| "ambient", status, masked?, plan? }]` |
| `POST /v1/desk/accounts/api-key` | `{ provider, key, label? }` → account |
| `DELETE /v1/desk/accounts/{id}` | `204` |
| `POST /v1/desk/accounts/sign-in` | `{ provider: "openai-codex" \| "github-copilot", method: "browser" \| "deviceCode" }` → `{ flowId, url?, userCode?, verificationUrl? }` |
| `GET /v1/desk/accounts/sign-in/{flowId}` | `{ state: "pending" \| "done" \| "failed", error?, accountId? }` |

The types:
- `Project` = `{ id, name, path, isGitRepository, branch? }`
- `NewThread` = `{ projectId, workspace: "in-place" | "worktree", baseBranch?, branch?, model: { provider, modelId } | null, thinkingLevel?, accessMode?: "ask" | "allowList" | "auto", planMode?: bool, firstMessage?, name? }`
- `Thread` = `{ sessionId, agentId, projectId, name, cwd, workspace, branch?, worktreePath?, baseBranch?, createdAt, busy, waiting, taskRunId?, agentTaskId?, model, accessMode?, settledAt?, archivedAt? }`
  - `waiting` is true when an approval or question is open.
  - `taskRunId` is set when an Agent Task started the thread.
- `Approval` = `{ id, sessionId, agentId, toolTaskId, callId, tool, arguments, createdAt, source: { kind: "thread" | "task-run", agentTaskId?, runId? }, subject?, notice?, everyTime? }`: `notice` says why the call asks whatever the access mode (the data folder, plan mode), and `everyTime` marks a call "always" can't grant (section 5.1).
  - `id` is `<sessionId>.<toolTaskId>`.

How the host answers (`PiSharp.Desktop.Host`):
- Errors are the device API's `{ error: { code, message } }` with its codes and statuses (`invalid` 400, `unauthorized` 401, `not_found` 404, `conflict` 409, `too_large` 413).
- `POST /v1/desk/projects` with a folder that already is a project returns that project.
- `GET /v1/desk/threads` lists every session of the device, including ones made through `/v1` or by a task; `projectId` is null when none is known. `Thread` also carries `accessMode?`, the thread's own mode when it has one, and `settledAt?` and `archivedAt?` (Unix ms) when the thread is marked done or archived. Archived threads are listed too; the app shows them apart.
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
- `PATCH` with `settled: true` marks the thread done (`settledAt`); `false` reopens it. A thread marked done keeps working as before: the app
  dims it and leaves it out of the Inbox and waiting counts, and sending it a message reopens it. Marking it done again keeps the first time.
- `PATCH` with `archived: true` archives it (`archivedAt`): the host aborts its busy agents and drops its open approvals, and the session
  and its history are kept. `false` restores it. The app lists archived threads under Archived, and sending one a message restores it.
  Both flags live in `desk.json` (a session without a record gets one), can be sent with `name` and `accessMode`, and must be `true` or
  `false` (else `400`, and nothing changes).
- `DELETE /v1/desk/threads/{sessionId}` deletes the thread for good: the device's session delete (it stops the session, moves it to
  `device\trash\` and removes it), the thread's `desk.json` record and its approvals. `removeWorktree=true` also runs
  `git worktree remove --force`; the branch is kept. To keep a thread out of the way without losing it, archive it.
- `POST /v1/desk/approvals/{id}`: `404` when nothing waits under that id, `409` when it was already decided. `always` grants the exact call (the bash or powershell command as run, else the tool) to the thread until the host restarts. On an active task run's approval it adds the call to the task's allow list instead (section 3). On an approval with `everyTime: true` (section 5.1) it allows the call once and grants nothing.
- `GET /v1/desk/models` leaves out models Settings › Models hides. A provider is `connected` when it needs no credentials or its active account is connected.
- `POST /v1/desk/accounts/sign-in` is `400` with `--faux` (offline).

Threads use the durable API for everything else: messages (`POST /v1/sessions/{s}/agents/{a}/messages`), the live transcript (`GET .../events` SSE, reduced with `PiSharp.Durable.Client`'s `AgentModel` and transcript items), abort, config (model, thinking), plan mode, questions (`/interactions`), compact and fork.

## 3. Agent Tasks (`/v1/tasks`, in `PiSharp.Durable.Server`; types in `PiSharp.Durable.Hosting/Tasks`)

### AgentTask

``json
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
``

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

``json
{ "id": "r_...", "taskId": "t_...", "taskRevision": 3, "taskName": "...",
  "reason": { "kind": "cron", "detail": "0 3 * * *" }, "slot": 0,
  "status": "running", "sessionId": "...", "agentId": 1, "submissionId": 5, "jobTaskId": null, "cwd": "...", "branch": null,
  "queuedAt": 0, "startedAt": 0, "endedAt": null, "summary": null, "error": null, "costUsd": null, "files": null, "diff": null }
``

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
  literally); with `exact: true` it allows that command alone. A rule without one allows the whole tool. Read-only tools never ask. A run
  whose approval waits is `waiting`.
- **"Always"** on a task run's approval adds the approved call to the task's `approvals.allow` (a `PATCH`-like change that bumps
  `revision`), so later runs have it. A bash or powershell command becomes an exact rule of that command (`{ tool, prefix, exact: true }`,
  so `rm -rf build` does not also allow `rm -rf build /`); any other tool becomes a whole-tool rule. On an `ask` task, whose list is not
  used, it grants the call to this run's thread until the host restarts.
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
- `TaskToolRule(Tool, Prefix?) { Exact }` is the `approvals.allow[]` item (`{ tool, prefix, exact? }`; `command` is read as another name
  for `prefix`; `exact` is written only when true).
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

## 5. Tools: the app itself, MCP servers, skills and script tools (decision 0020)

The host's tools live in `src/PiSharp.Desktop.Host/Tools/`, in three areas: `Tools/Mcp`, `Tools/Self` and `Tools/Skills`. Each plugs into
the seams of `Tools/DeskTools.cs`:
- it installs its extensions into every session's registry (`Install`);
- it answers approval policies (`Policy`, through `WebApproval.SetCallPolicy`);
- it maps its routes under `/v1/desk`, with the same token and error shape.

### 5.1 Approval policy

- `WebApproval.SetCallPolicy(broker, (sessionId, tool, arguments) => ToolCallPolicy?)` (or `SetPolicy` without the arguments):
  - `Allow`: the call never asks, in any mode;
  - `AlwaysAsk`: the call asks in every mode, auto included, and allow-lists and task allow-lists don't let it through. Only a grant the
    person gave that session ("always" on one of its approvals) does;
  - `AskEveryTime`: the call asks every time, in every mode, and no grant, allow list or policy lets it through. "Always" on its approval
    allows it once and grants nothing (the approval has `everyTime: true` and a `notice`, and the app leaves "Always" out);
  - `null`: the call is judged as before (access mode, Settings › Tools, task policy).
- When areas disagree, `AlwaysAsk` wins over `Allow`.
- **The data folder.** Security review 2026-12-17: a call that reaches the host's data folder (`%LOCALAPPDATA%\PiSharpDesktop`, or
  `--data`) is `AskEveryTime`, before any area answers, in threads, task runs and Auto alike: the folder holds the host's token, its
  script tools and its MCP servers. The host looks at `read`, `write` and `edit` paths (resolved as the tools resolve them, links
  followed), at every path-like argument of other tools, and at every word of a `bash` or `powershell` command (with `%VAR%`, `$env:VAR`,
  `$VAR`, short `~1` names and wildcards that could name it). A command's words are also read as the shell reads them (quotes and
  escapes undone, bash braces expanded, `~`, `$HOME` and `%USERPROFILE%` as the profile folder, `/c/`, `/mnt/c/` and `/cygdrive/c/` as
  `C:\`, relative words against the profile folder too), and a word naming any folder that holds the data folder (`cd ~`, `ls /`) asks.
  This is a best effort for shells. Device paths count as the path they name (`\\?\X:\`, `\\.\X:\`, `\??\X:\`
  as `X:\`; `\\?\UNC\` as UNC; `\\localhost\X$\` as `X:\`), and any other device path (a volume GUID, `GLOBALROOT`, a device) counts as
  reaching the folder. A thread's own worktree under `<data>\worktrees` is not included, and neither is the calling session's own plans
  folder (`<data>\device\sessions\<id>\plans\`, where plan mode writes) or `read` of `<data>\skills`. A `deny` task refuses such a call at once.
- **Plan mode.** While a conversation is in plan mode, every `bash` and `powershell` call asks, in every mode, Auto included (the
  approval's `notice` says so). Only a command the person allowed for that thread ("always" on one of its approvals) runs without asking;
  a whole-tool grant does not count. Plan mode keeps the shells because it has no other way to search; `write` and `edit` stay confined to
  the plan directory.
- **The tools that change the app always ask:**
  - `desk_create_task`, `desk_update_task`, `desk_run_task`, `desk_pause_task`;
  - `desk_start_thread`;
  - `desk_add_mcp_server`, `desk_update_mcp_server`, `desk_remove_mcp_server`.

  In a task run they wait in the Inbox.
- An MCP tool is a writer: it asks under Ask and Allow-list, as any unknown tool does, unless its per-tool policy says otherwise (5.3).

### 5.2 The app itself (`Tools/Self`)

**`desk-context` extension.** A prompt section, `desk-context`, rendered for every request of every session. It carries:
- `PiSharp Desktop <version>`, and that the agent runs inside it, on the user's Windows PC, through the per-user host;
- the project (name and path), the thread's name, its access mode and its workspace: `in-place`, or `worktree` with its path, branch and
  base branch;
- for a task run:
  - the task's name and id, and the run id;
  - what fired it: `schedule`, `once`, `interval`, `file`, `commit`, `webhook`, `chain` or `manual`;
  - for a chain, the previous run's status and summary (trimmed to 600 characters);
- the names of the MCP servers, skills and script tools this session has;
- one line pointing to the `desk_*` tools and `search_app_docs`.

The section holds no secrets: no tokens, no keys and no account ids.

**`desk` extension tools.** They run in the host process, against the desk and the task scheduler directly, with no HTTP.

| Tool | Effect | Arguments → result |
| --- | --- | --- |
| `desk_status` | read | `{}` → status (section 2), plus `mcpServers` and `mcpServersConnected` (counts of the user's and every project's servers; left out without `Tools/Mcp`) |
| `desk_list_projects` | read | `{}` → `[Project]` |
| `desk_list_threads` | read | `{ projectId?, limit? = 50 (1 to 200) }` → `[Thread]`, without transcripts |
| `desk_read_thread` | read | `{ sessionId, last? = 20 (1 to 200) }` → `{ thread, messages: [{ role: "user" \| "assistant" \| "tool", text }] }`: the active transcript's text only, each message trimmed to 4,000 characters; a tool message is `<tool>: <result>` |
| `desk_list_tasks` | read | `{}` → `[AgentTask]` (section 3); trigger tokens are never shown |
| `desk_task_runs` | read | `{ taskId, limit? = 20 (1 to 500) }` → `[AgentTaskRun]` |
| `desk_list_mcp_servers` | read | `{ projectId? }` → `[McpServer]` (5.3), with config secrets masked |
| `search_app_docs` | read | `{ query, limit? = 5 (1 to 20) }` → `[{ doc, heading, text }]` |
| `desk_create_task` | always asks | a `POST /v1/tasks` body → `AgentTask` |
| `desk_update_task` | always asks | `{ taskId, ...the fields of PATCH /v1/tasks/{id} }` → `AgentTask` |
| `desk_run_task` | always asks | `{ taskId }` → `AgentTaskRun` |
| `desk_pause_task` | always asks | `{ taskId, paused }` → `AgentTask` |
| `desk_start_thread` | always asks | `NewThread` (section 2) → `Thread` |
| `desk_add_mcp_server` | always asks | `{ name, scope: "user" \| "project", projectId?, config }` → `McpServer` |
| `desk_update_mcp_server` | always asks | `{ name, projectId?, enabled?, config? }` → `McpServer` |
| `desk_remove_mcp_server` | always asks | `{ name, projectId? }` → `{ removed: true }` |

- A failure comes back as a tool error with the desk's message.
- No tool deletes a task or a thread.
- The read tools get the `Allow` policy, so they never ask.

**App docs.** `docs/desktop.md`, `docs/desktop-host-api.md` and `docs/desktop-tools.md` are embedded in the host. `search_app_docs` splits
them at their `##` and `###` headings and ranks the sections by the query's words: case-insensitive, with heading matches counting double.
A word is a run of letters, digits and `_`, matched whole; one-letter words don't count. Sections that match nothing are left out.

**The host as an MCP server.** `POST /v1/desk/mcp` is a streamable-HTTP MCP endpoint that takes the host's bearer token. It answers with
JSON only; `GET` and `DELETE` get `405`.
- Methods:
  - `initialize` (protocol `2025-06-18`, server name `pisharp-desktop`);
  - `notifications/initialized`;
  - `ping`;
  - `tools/list`;
  - `tools/call`.
- Tools:
  - the `desk` read tools, always;
  - the write tools, only while outside clients may change the app. The switch is `GET` and `PUT /v1/desk/settings/outside-clients`
    with `{ allowChanges: bool }`, off by default.
- An outside client's writes don't ask, because there is no session to ask in. Turning the switch on is the consent. While it is off, a
  `tools/call` of a write tool answers a tool error (`isError: true`). The switch is kept in `<data>\outside-clients.json`.
- A notification gets `202` with no body. A request with an `Origin` header that isn't a loopback address gets `403`.
- `GET /v1/desk/mcp/connect` → `{ url, claudeCode, json }`: the endpoint URL, a `claude mcp add --transport http …` command line, and an
  `mcpServers` JSON entry as indented JSON text. The last two include the token and back the app's copy buttons.

### 5.3 MCP servers (`Tools/Mcp`)

**Config files** use the CLI's format (`McpConfigurationReader`):
- A stdio server is `{ command, args?, env?, cwd? }`; an HTTP server is `{ url, headers? }`. Both sit under
  `{ "mcpServers": { "<name>": … } }`.
- Each entry can also have `enabled`, `exposure`, `toolExposure`, `timeout` and `description`. `exposure` is `direct`, `deferred`,
  `codemode` or `hidden`; `codemode` is treated as `deferred`.
- An entry that names neither `exposure` nor `toolExposure` is `auto`: its tools are `direct` when the server has at most 30 tools, and
  `deferred` above that. `McpServer.exposure` reports `auto` for such an entry.
- User servers are in `<data>\mcp.json`, and project servers in `<project>\.pisharp\mcp.json`.
- A value `"secret:<key>"` in `env` or `headers` is read from the host's secrets. They are kept in `<data>\mcp-secrets.json`, protected
  with DPAPI for the current user.
- The CLI's `$VAR`, `${VAR}` and `!command` values also work.

**Trust.**
- A server is off until the person trusts it (`PATCH … { trusted: true }`).
- Trust stores a hash of the server's config. Any change to that config makes the server untrusted again.
- User servers need trust too (security review 2026-12-17: an agent's write could add one to `<data>\mcp.json`). A user server the
  person adds, imports or edits through the desk is trusted as saved; the user servers already in the file when the host first starts
  this version are trusted once (`userTrustSeeded` in `mcp-state.json`).

**State** lives in `<data>\mcp-state.json`: trust hashes, per-tool policies and the server choices of threads.

**Connections.** The host owns one connection per scope, project and server, shared by every session that uses it.
- A connection opens lazily: when a session that uses the server opens, or on `restart`.
- A failed connection retries after 1 s, then 2 s, 4 s and so on, up to 60 s. After 5 tries it stays `failed` until `restart`.
- `notifications/tools/list_changed` refreshes the server's tools. Every session's registry gets the new set at its next model request.
- stderr and `notifications/message` go to `<data>\logs\mcp-<scope>-<name>.log` and to a 500-line ring, which `logs` reads.
- An HTTP server that answers `401` reports `needs-auth` and doesn't retry.

**Sign-in.** An HTTP server signs in with OAuth unless it sends its own `Authorization` header or has an `auth` setting (the CLI's rule). It
uses the CLI's sign-in code (`PiSharp.ModelRuntime/Mcp/Authentication`) and the same `oauth` settings (`clientId`, `clientSecret`,
`callbackPort`, `callbackUrl`, `scope`, `clientName`, `clientRegistration`, `authServerMetadataUrl`).
- `POST .../sign-in` starts a sign-in: discovery from the server's `401` challenge, dynamic client registration (client name
  "PiSharp Desktop") or the configured client, and PKCE. The host listens for the callback on `127.0.0.1`. A sign-in already running for
  the server is cancelled. The answer comes once the authorization URL is known; the app opens it in the browser.
- A stored refresh token signs in without the browser, and the answer is already `done`.
- A browser that can't reach the loopback ends on an address that doesn't load. Posting that address to `.../redirect` finishes the sign-in.
- A sign-in waits 10 minutes for the browser, then fails. Finished sign-ins can be read for 10 minutes.
- Tokens are kept in `<data>mcp-auth.dat`, in the CLI's `mcp-auth.json` format, protected with DPAPI for the current user, under the
  server's key (`user/<name>` or `<projectId>/<name>`) and URL. Each request reads the stored access token; an expired or rejected token is
  refreshed once with the refresh token.
- A finished sign-in, `sign-out` and removing the server restart its connection. Removing a server forgets its tokens.

**Tools** go into one extension per server, `mcp.<name>`, installed in the registries of the sessions that use the server.
- Tool names are `<server>__<tool>`. Characters outside `[A-Za-z0-9_-]` become `_`, and names are cut to 64 characters.
- `direct` tools are offered to the model. `deferred` ones are `Deferred`: the model loads them with `tool_search`.
- `hidden` tools, and tools whose policy is `deny`, aren't installed.
- MCP tools keep `ToolReplay.Unsafe`, so a call interrupted by a restart isn't sent again. The run reports the call as interrupted.

**Which sessions use which servers.**
- A thread uses every enabled, trusted user server, plus its project's enabled, trusted servers.
- A thread can make its own choice instead, with `PUT /v1/desk/threads/{sessionId}/mcp-servers`.
- A task run uses the same servers as a new thread of its project.

**Per-tool policy:**
- `allow`: the tool never asks;
- `ask`: it always asks;
- `deny`: it isn't offered;
- none: it's judged by the access mode.

**`McpServer`** has these fields:
- `name`, `scope` (`user` or `project`), `projectId?` and `source`;
- `transport` (`stdio` or `http`), with `command?` and `args?`, or `url?`;
- `enabled`, `trusted` and `exposure`;
- `state`: `disabled`, `untrusted`, `idle`, `connecting`, `connected`, `failed` or `needs-auth`, with `error?`;
- `tools`: `[McpTool]`;
- `config`: the raw entry. Every `env` and `headers` value, and `oauth.clientSecret`, that isn't a `secret:…` reference is shown as `"•••"`;
- `auth`: `"oauth"` when the server signs in with OAuth, else `null`; `signedIn`: for an OAuth server, whether tokens are stored.

**`McpTool`** = `{ name, toolName, description, policy: "allow" | "ask" | "deny" | null, readOnlyHint? }`. `name` is the server's tool
name, and `toolName` is the name the model sees.

| Route | Body / answer |
| --- | --- |
| `GET /v1/desk/mcp/servers?projectId=` | `[McpServer]`: the user servers, plus that project's when `projectId` is given |
| `POST /v1/desk/mcp/servers` | `{ name, scope, projectId?, config }` → `McpServer`; `409` when the name exists in that scope |
| `PUT /v1/desk/mcp/servers/{name}?projectId=` | `{ config }` → `McpServer`: replaces the entry, and `"•••"` values keep their stored values |
| `PATCH /v1/desk/mcp/servers/{name}?projectId=` | `{ enabled?, trusted?, toolPolicy?: { "<tool>": "allow" \| "ask" \| "deny" \| null } }` → `McpServer` |
| `DELETE /v1/desk/mcp/servers/{name}?projectId=` | `204` |
| `POST /v1/desk/mcp/servers/{name}/restart?projectId=` | connects now and lists the tools → `McpServer` |
| `GET /v1/desk/mcp/servers/{name}/logs?projectId=&tail=200` | `{ lines: [string] }` |
| `POST /v1/desk/mcp/servers/{name}/sign-in?projectId=` | → `McpSignIn`; `400` when the server doesn't sign in with OAuth, `409` when it is off or not trusted |
| `GET /v1/desk/mcp/sign-ins/{id}` | `McpSignIn` = `{ id, name, projectId?, state: "pending" \| "done" \| "failed" \| "cancelled", url?, error? }`; `url` while pending |
| `POST /v1/desk/mcp/sign-ins/{id}/redirect` | `{ url }`: the browser's redirect address → `McpSignIn` once it ends; `409` when the sign-in has ended |
| `DELETE /v1/desk/mcp/sign-ins/{id}` | cancels → `204` |
| `POST /v1/desk/mcp/servers/{name}/sign-out?projectId=` | forgets the tokens and the client registration, restarts → `McpServer` |
| `PUT /v1/desk/mcp/secrets/{key}` / `DELETE` | `{ value }` → `204`; values are never returned |
| `GET /v1/desk/mcp/import?projectId=` | `[{ source, path, servers: [{ name, transport, summary, exists }] }]` |
| `POST /v1/desk/mcp/import` | `{ source, path, names: [string], scope, projectId? }` → `[McpServer]` |
| `GET /v1/desk/threads/{sessionId}/mcp-servers` / `PUT` | `{ servers: [string] \| null }`; `null` means the default set |

Import sources, listed only where the file exists:

| Source | Files |
| --- | --- |
| `claude-code` | `~\.claude.json` (its `mcpServers`), and the project's `.mcp.json` |
| `claude-desktop` | `%APPDATA%\Claude\claude_desktop_config.json` |
| `vscode` | the project's `.vscode\mcp.json` (its key is `servers`) |
| `cursor` | `~\.cursor\mcp.json`, and the project's `.cursor\mcp.json` |
| `pi` | `~\.pi\agent\mcp.json`, and the project's `.pi\mcp.json` |

Import copies entries as they are, so secrets stay as written. The app offers to move them into `secret:` values.

Events: `mcp` (data `{ name?, projectId? }`) after any change to a server, its state or its tools.

### 5.4 Skills and script tools (`Tools/Skills`)

**Skills** are folders with a `SKILL.md` that starts with front matter giving `name` and `description`.
- User skills are in `<data>\skills\<name>\SKILL.md`.
- Project skills are in `<project>\.pisharp\skills\<name>\SKILL.md` and `<project>\.claude\skills\<name>\SKILL.md`.
- The `desk-skills` extension adds a prompt section that lists each skill's name and description.
- It also adds a `read_skill` tool: `{ name }` → the skill's body, plus a list of the other files in its folder. It's a read tool
  (`Allow`).

**Script tools** are files named `<data>\tools\<name>.tool.json` or `<project>\.pisharp\tools\<name>.tool.json`. Each holds
`{ name, description, parameters, command, args?, cwd?, timeoutSeconds?, effect? }`:
- `parameters` is a JSON Schema, and `args` an array of strings;
- `cwd` is `session` or `tool`;
- `timeoutSeconds` defaults to 60;
- `effect` is `read`, `write` or `exec`, and defaults to `exec`.

How a call runs:
- The command gets the arguments as JSON on stdin and in `PISHARP_TOOL_ARGS`, plus `PISHARP_SESSION_CWD`.
- stdout is the result, trimmed to 64 KB. A non-zero exit is a tool error carrying the last 4 KB of stderr.
- A timeout kills the process tree.
- A trusted user `read` tool gets `Allow`. Project tools, whatever their `effect`, and `write` and `exec` tools are judged by the access
  mode, like any writer (a tool's `effect` is its own claim).
- Every script tool needs trust, as MCP servers do. The user tools already in `<data>\tools` when the host first starts this version are
  trusted once (`userToolsSeeded` in `<data>\script-tools-state.json`).
- Trust stores a hash of the tool's folder: its `.tool.json` and every other file below that folder (other tools' `.tool.json` files
  excepted), with their paths, at most 500 files and 32 MB, links refused. For a project tool, the hash also covers the files its command
  line names (node's script with `.js`, `.mjs`, `.cjs`, `index.js` and `package.json`'s `main`; python's `-m` module or script folder;
  `package.json` and the words of the script line for npm, pnpm, yarn and npx, one level; the words after `cmd /c` and
  `powershell -Command`, `bash -c`, `sh -c` and `wsl -e`; node's `-r`, `--require` and `--import` by path): the command when it is a path,
  and each argument (or `name=value` value) that resolves to an existing file against the
  tool's working folder (the project's folder at trust time, the session's at run time; the tool's own folder with `"cwd": "tool"`),
  each with its place and text. Code those files load (a module `lint.js` imports) and config files a program finds by itself
  (`eslint.config.js`, `conftest.py`, a `Makefile`) are not covered. A named file outside the project, or a
  link, makes the tool untrustable. Any change to them untrusts the
  tool, and a call checks the hash again before it runs (in a worktree thread, against the worktree's files). Python tools get
  `PYTHONDONTWRITEBYTECODE=1`, so their `__pycache__` doesn't untrust them.
- Script tools go into the `scripts` extension as `script__<name>`, with `ToolReplay.Unsafe`.
- A file watcher reloads them, and every session gets the new set at its next request.

| Route | Answer |
| --- | --- |
| `GET /v1/desk/skills?projectId=` | `[{ name, description, scope, path }]` |
| `GET /v1/desk/script-tools?projectId=` | `[{ name, toolName, description, scope, path, effect, trusted, error? }]` |
| `PATCH /v1/desk/script-tools/{name}?projectId=` | `{ trusted }` → the script tool |
| `POST /v1/desk/script-tools/reload` | `204` |

Events: `tools` after skills or script tools change.

### 5.5 App (`PiSharp.Desktop`)

- **Settings › Tools & MCP** has four tabs (and a fifth, Computer use, from section 6):
  - **MCP servers:**
    - each server's state dot and its tools, with a policy menu per tool;
    - an Add/Edit dialog: command, args and env for stdio, or URL and headers for HTTP, with a secret toggle per value;
    - Enable, Trust, Restart, Logs and Remove;
    - Import from other apps.
  - **Skills.**
  - **Script tools,** with Trust.
  - **App tools:** the `desk_*` tools, the "outside clients may change the app" switch, and the connect snippets with copy buttons.
- **Tools chip in the thread header:** a popup with a checkbox per server for that thread, and "Use defaults".
- Approvals for always-ask tools carry an "Always asks" label in the Inbox and in the thread.

## 6. Computer use (decision 0021)

Computer use lets a thread's agent see the screen and use the mouse and keyboard. The code is in two places:
- `src/PiSharp.Desktop.Computer`: what the tools act on. `IComputerTarget` is the seam, and `LocalDesktopTarget` (Win32) is the person's desktop.
- `src/PiSharp.Desktop.Host/Tools/Computer`: the fourth tool area. It plugs into the seams of `Tools/DeskTools.cs` like the others, plus two of its own: `Subject`, which names what an approval asks for, and `Answer`, which records a grant.

The person's guide is [desktop-computer-use.md](desktop-computer-use.md).

### 6.1 Tools (extension `desk.computer`)

The extension is installed only in threads, and in task runs, that have computer use on. A change takes effect while the thread runs (it is checked every 3 s, the way MCP servers are).

| Tool | Arguments | What it does |
| --- | --- | --- |
| `computer_screenshot` | `display?`, `window?` (a handle from `computer_windows`) | A PNG of the display or window. By default it is the display holding the window in front. |
| `computer_windows` | – | The open windows: handle, app (process name), title, place, and the minimized, full-screen and administrator flags. |
| `computer_focus` | `window` | Brings a window to the front. |
| `computer_click` | `x`, `y`, `button?` (`left`, `right` or `middle`), `count?` (1–3) | Clicks. |
| `computer_move` | `x`, `y` | Moves the mouse. |
| `computer_drag` | `fromX`, `fromY`, `toX`, `toY` | Drags with the left button. |
| `computer_scroll` | `x`, `y`, `dx?`, `dy?` (notches, −50 to 50) | Scrolls. |
| `computer_type` | `text` | Types Unicode text. |
| `computer_key` | `keys` (`ctrl+s`, `enter`, `alt+f4`) | Presses one chord. |
| `computer_wait` | `ms?` (up to 10 000) | Waits, then takes a screenshot. |

- **Coordinates** are in the last screenshot's pixels. A screenshot is scaled so its long edge is at most `screenshotLongEdge` pixels. The host keeps each thread's last scale and maps points back to the screen. A point outside the last screenshot is refused, and acting before any screenshot is refused with "Take a screenshot first".
- **Results:**
  - a screenshot returns a caption ("Screenshot of display 0, 1568x882 pixels … in front: notepad (notes.txt - Notepad)") and an image block `{type:"image", data, mimeType:"image/png"}`;
  - an action returns what it did and, while `screenshotAfterActions` is on, a new screenshot taken after a short settle;
  - a refusal comes back as a text tool error.
- **Replay:** actions are `ToolReplay.Unsafe`; `computer_screenshot`, `computer_windows` and `computer_wait` are safe.
- **The `computer` prompt section** lists the displays and the screenshot size. It tells the model to look before and after each step, never to type passwords or approve its own requests, and to wait when the person is using the PC.
- **One action at a time:** actions from every thread share a single lock on the mouse and keyboard.

### 6.2 Approval modes and grants

The settings' `mode` is the default; a thread's or task's own `mode` overrides it. The thread's access mode does not apply to computer tools.

| Mode | What it does |
| --- | --- |
| `perApp` (default) | `computer_screenshot`, `computer_windows` and `computer_focus` ask once per thread for the screen (subject `screen`). Every other action asks once per thread for the app in front (subject: its process name, such as `notepad`; `desktop` when nothing is in front). "Always" on the card grants that subject to the thread; "allow once" doesn't. |
| `everyAction` | Every call asks (`AlwaysAsk`); "always" counts as once and grants nothing. |
| `auto` | Nothing asks. |

`computer_wait` never asks.
- **The subject on the card:** the approval has `subject` (`DeskApproval.Subject`, `GET /v1/desk/approvals`). The app titles the card "Let the agent see your screen?" or "Let the agent control notepad?".
- **Where grants live:** in host memory only. They end when the host stops, when computer use is turned off for the thread, and on stop.

### 6.3 Guards (every mode)

The tools check these, in order, before each action:

| Code in the message | When |
| --- | --- |
| busy: "The person is using the computer" | The person used the mouse or keyboard in the last `idleSeconds`. The target's own input is not counted. |
| blocked: "… is blocked in Settings" | The app in front is in `blockedApps`. |
| elevated: "… runs as administrator" | The window in front is elevated (the host is not). |
| full_screen: "… is full-screen" | The window in front covers its display and the app is not in `fullScreenApps`. |
| not_allowed | In `perApp`, the app in front changed between the approval and the action, so the grant doesn't cover it. |

`computer_focus` applies the same checks to the window it brings forward.

Blocked apps also stay out of what the agent sees and types (security review 2026-12-17, L8): `computer_screenshot` of a blocked app's window is refused (`blocked`); every other screenshot is black wherever a blocked app's window lies (in the window lists read before and after the capture, covered parts included) and its caption names those apps; `computer_windows` leaves a blocked window's title empty and marks it `blocked`. `computer_type` types in chunks of 32 characters and, before each chunk after the first, stops (`interrupted`, saying how many characters went in) when another window came to the front or the person used the mouse or keyboard since typing began (the latter only when `idleSeconds` is above 0).

### 6.4 Routes (`/v1/desk/computer`)

| Route | Body and answer |
| --- | --- |
| `GET /settings` | `{ mode, blockedApps[], fullScreenApps[], idleSeconds, stopHotkey, screenshotLongEdge, screenshotAfterActions }` |
| `PUT /settings` | Any of those fields. The host checks them: `mode` must be a known mode, `idleSeconds` 0–600, `screenshotLongEdge` 320–4096, and `stopHotkey` must parse as a chord. App names are normalised (lower case, no `.exe`). Answers the saved settings, or `400`. |
| `GET /status` | `{ available, target ("local" or "fake"), error?, active: [{ sessionId, app?, acting, since, last }], threads: [sessionId] }`. `active` lists threads acting now or in the last minute. |
| `POST /stop` | Aborts every run in `active`, turns computer use off in those threads and tasks and in every other enabled thread, and drops every grant. Answers `{ stopped: [sessionId] }`. |
| `GET /threads/{sessionId}` | `{ enabled, mode (null: the default), effectiveMode, grants: [] }`; `404` for an unknown thread. |
| `PUT /threads/{sessionId}` | `{ enabled?, mode? }`; a `mode` of null goes back to the default. Turning it off drops the thread's grants. |
| `DELETE /threads/{sessionId}/grants/{subject}` | `204`. The next call for that subject asks again. |
| `GET` and `PUT /tasks/{taskId}` | The same as a thread, without `grants`. A task's runs use the task's choice. |

The settings live in `<data>\computer.json`. Every change raises a `computer` desk event (data `{}`): computer use was switched, a grant was given or dropped, an action started or ended, or stop ran. The app then reads `/status` again.

### 6.5 App (`PiSharp.Desktop`)

- **Thread Tools chip:** a Computer use switch, a mode picker ("Use the default (…)" or one of the three modes), and the thread's grants, each with "Ask again". The chip's label ends in "· computer" while computer use is on.
- **Task editor (Guardrails):** the same switch and mode picker for the task's runs.
- **Settings › Tools & MCP › Computer use:**
  - the status and "Stop all now";
  - the default mode; choosing "Don't ask" asks the person to confirm first;
  - the blocked apps, with Reset, and the full-screen apps allowed, one per line;
  - the stop hotkey, the idle seconds, the screenshot size, and "Screenshot after each action";
  - the list of `computer_*` tools.
- **Banner:** while `/status` lists any active thread, a topmost, click-through window at the top of the screen says "PiSharp agent is using your computer · <thread> · Ctrl+Alt+Escape to stop". It is excluded from screen capture (`WDA_EXCLUDEFROMCAPTURE`), so it never appears in an agent's screenshot.
- **Stop:** the app registers `stopHotkey` system-wide (`RegisterHotKey`). The hotkey, the tray menu's "Stop computer use now" and Settings' "Stop all now" all call `POST /stop`. If another app already holds the hotkey, the app shows an error and the other two still work.
- **Approval cards** use the subject: "Let the agent control notepad?", with the action spelled out ("left click at 784, 441", "type “hello”") and "Always allow notepad here".

### 6.6 Tests

- **No test touches the real screen.** `PISHARP_DESKTOP_COMPUTER_FAKE=<file.json>` makes the host use `FakeComputerTarget`, which reads the displays, windows and the person's last input from that file on every call. It logs each action as a JSON line to `<file>.log` and answers screenshots with a grey PNG.
- **Host tests** (`ComputerCases.cs`): the switch and live install, the image and scale, each mode and grant, every guard, stop, and the settings' checks.
- **Library tests** (`PiSharp.Desktop.Computer.Tests`): the key parser, the scale and coordinate math, the input plans and the PNG encoder.
- **App tests:** the routes, the chip, Settings, the cards, the banner and hotkey, the task editor and the views' XAML.

## 7. Custom providers (`/v1/desk/custom-providers`)

Manages the host data folder's `models.json` (`CustomProviderService` and `CustomProviderTester` from `PiSharp.Agents.Workbench`) and notifies connected Desktop windows with a `models` event on `/v1/desk/events` (data `{}`) whenever custom providers, built-in overrides, or accounts change. API keys typed for custom providers are stored encrypted in the credential vault (Windows DPAPI) and never written to `models.json`.

| Route | Body and answer |
| --- | --- |
| `GET /v1/desk/custom-providers` | `{ path, exists, valid, error?, saved?, size, offline, cliModelsPath?, hasCliModels, apis[], editableCompat, providers[], overrides[], ignored[] }`. Each provider row has `{ provider, keySource ("none" \| "stored" \| "env" \| "unsupported"), keyHint?, variableSet?, lastTest? }`. |
| `GET /v1/desk/custom-providers/{id}` | Editable `CustomProviderDraft` (masked key hint only; never returns secrets), or `404`. |
| `POST /v1/desk/custom-providers` | Body: `CustomProviderDraft` (creates or updates/renames a provider; supports `openai-completions`, `openai-responses`, `azure-openai-responses`, `anthropic-messages`, `google-generative-ai`, `mistral-conversations`, `pi-messages`, per-model `api`/`baseUrl`/`omitMaxTokens`, and `compat` including `supportsMaxOutputTokens`, `apiKeyHeader`, `azureApiVersion`, `thinkingTokenBudgetField`). Answers the saved provider row and raises a `models` event. |
| `DELETE /v1/desk/custom-providers/{id}` | Removes the custom provider and its stored vault keys. Answers `204` and raises a `models` event. |
| `POST /v1/desk/custom-providers/{id}/duplicate` | Duplicates the provider as `<id>-2` (without copying stored keys or secret headers). Answers the new provider row and raises a `models` event. |
| `POST /v1/desk/custom-providers/test` | Body: unsaved `CustomProviderDraft`. Runs a free `GET /models` check (honoring `api-key` for Azure or `compat.apiKeyHeader`) and returns `{ ok, message, supported, statusCode?, latencyMs?, endpoint?, models[], discoveredModels[], embeddings[], testedAt }`. `discoveredModels[]` includes parsed metadata (`contextWindow`, `images`, `reasoning`, `status`) from llama.cpp and compatible endpoints. |
| `POST /v1/desk/custom-providers/{id}/test` | Tests a saved provider and records its last test result. |
| `POST /v1/desk/custom-providers/preview` | Body: `CustomProviderDraft`. Validates and returns `{ json?, valid, error? }`. |
| `GET /v1/desk/custom-providers/export` | Returns `{ path, fileName, json }` (redacted `models.json`). |
| `POST /v1/desk/custom-providers/import` | Body: `{ json?, fromCli?, replace? }`. Imports or merges a `models.json` text (or `~/.pi/agent/models.json` when `fromCli: true`), moving literal keys into the encrypted vault. Answers `{ providers, overrides, keys, warnings[] }` and raises a `models` event. |
| `GET /v1/desk/custom-providers/variable/{name}` | Answers `{ name, set }` (whether the environment variable is set on the host; never its value). |
| `POST /v1/desk/custom-providers/overrides` | Body: `{ provider, model, json?, field?, value? }`. Saves a built-in `modelOverrides` entry and raises a `models` event. |
| `POST /v1/desk/custom-providers/overrides/remove` | Body: `{ provider, model }`. Removes a built-in model override (`204`, or `404`) and raises a `models` event. |

### Built-in account settings (`POST /v1/desk/accounts/api-key`)

`POST /v1/desk/accounts/api-key` also accepts an optional `settings` object (`{ [name]: string | null }`) forwarded to the credential vault (for example `AZURE_OPENAI_BASE_URL`, `AZURE_OPENAI_RESOURCE_NAME`, `AZURE_OPENAI_API_VERSION`, `AZURE_OPENAI_DEPLOYMENT_NAME_MAP`, or a custom `baseUrl`). Every account change (add, sign-in completion, remove) raises a `models` event on `/v1/desk/events`.

## 8. Local GGUF models & GPU memory manager (`/v1/desk/local-models`)

Manages local `.gguf` model files persisted in `<data>\local-models.json`, inspects GGUF v2/v3 headers directly in-process, monitors live GPU VRAM (NVIDIA NVML → `nvidia-smi` fallback → Windows DXGI fallback + system RAM), estimates and self-calibrates per-model VRAM footprints, spawns managed `llama-server` child processes (assigned to a Windows Job Object with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`), supports multi-model GPU co-residency when free VRAM suffices, and performs serialized admission + LRU idle eviction (`auto-evict-idle` or `never-evict`) with active-request leasing.

**Which programs run (security review 2026-12-17, follow-up).** The host runs only the `llama-server` whose full path the user saved in `serverBinaryPath`, and saving it needs the app session key. When the path is blank, a `llama-server` found on PATH or in a standard install folder is reported as `binary.detected`. It isn't run, not even for `--version`, until the user picks it. NVML (`nvml.dll`) and `nvidia-smi` load only from the driver's folders (System32, or `Program Files\NVIDIA Corporation\NVSMI`), never by searching the current folder or PATH.

Configured local models appear in `/v1/desk/models` under provider `local-llama` (`Local llama.cpp (GGUF)`), require no API key, and auto-load on demand when a thread sends a turn. Every runtime/config/GPU change raises a `local-llama` event on `/v1/desk/events` (data `{}`), and model list/catalog changes also raise `models`.

| Route | Body and answer |
| --- | --- |
| `GET /v1/desk/local-models` | `{ settings, binary, gpu, models[] }`. Includes live per-GPU VRAM (`totalMiB`, `usedMiB`, `freeMiB`, `processes[]`), the picked `llama-server` (`binary.found`, `path`, `version`, `error`) or, when none is picked, the one found on PATH (`binary.detected`, never run), and each model's `{ config, runtime, estimate, fit }`. |
| `PUT /v1/desk/local-models/settings` | `{ serverBinaryPath (a full path, or blank), evictionPolicy ("auto-evict-idle" \| "never-evict"), vramReserveMiB, idleUnloadMinutes, startupTimeoutSeconds }`. Answers the saved settings. |
| `POST /v1/desk/local-models/inspect` | Body: `{ modelPath, mmprojPath?, config? }`. Reads the GGUF header (summed across multi-shard splits, detecting companion `mmproj*.gguf` and reasoning chat templates), computes VRAM breakdown (`weightsMiB`, `mmprojMiB`, `kvCacheMiB`, `computeOverheadMiB`, `totalMiB`), and evaluates live GPU fit (`loaded` \| `fits` \| `fits_with_eviction` \| `busy` \| `insufficient` + `wouldEvict[]`). |
| `POST /v1/desk/local-models` | Body: `{ originalId?, config }` (or flat `LocalLlamaModelConfig`). Validates context size against the GGUF's `contextLength`, saves to `local-models.json`, and answers the model's status row. |
| `DELETE /v1/desk/local-models/{id}` | Unloads (if loaded) and removes the model configuration (`204`, or `404`). |
| `PUT /v1/desk/local-models/{id}/pin` | Body: `{ pinned }`. Pins or unpins a model so auto-eviction skips it. |
| `POST /v1/desk/local-models/{id}/load` | Body: `{ forceEvict? }`. Runs GPU VRAM admission, evicts idle non-pinned models in LRU order if needed and allowed, launches `llama-server`, records self-calibrated PID VRAM, and answers `{ model, evictedModels[], gpu }`. Answers `409 Conflict` when GPU memory cannot fit the model. |
| `POST /v1/desk/local-models/{id}/unload` | Body: `{ force? }`. Stops the model's `llama-server` process and frees its GPU VRAM. Answers `{ unloaded }`. |
| `POST /v1/desk/local-models/unload-idle` | Unloads all currently loaded idle, non-pinned local models. Answers `{ unloaded[] }`. |
| `GET /v1/desk/local-models/{id}/logs` | Answers `{ lines[] }` (recent `llama-server` stdout/stderr ring buffer). |

### Agent tools (`desk_gpu_status`, `desk_llama_*`)

The `desk` extension exposes four tools (auto-allowed without approval prompts so agents can inspect GPU VRAM and load/unload already-configured local models autonomously):
- `desk_gpu_status` — live per-GPU VRAM, system RAM, and currently loaded local GGUF models.
- `desk_llama_list_models` — all configured local models with quantization, context size, runtime state, VRAM estimate, and fit analysis (`wouldEvict[]`).
- `desk_llama_load_model` — `{ id, forceEvict? }` loads a configured local model with GPU memory checks and optional idle LRU eviction.
- `desk_llama_unload_model` — `{ id?, allIdle?, force? }` unloads one model or all idle non-pinned models to reclaim VRAM.

### Tests

Set `PISHARP_DESKTOP_LLAMA_FAKE=<gpu-spec.json>` to replace real GPU telemetry and `llama-server` child processes with deterministic in-process fakes (`FakeGpuMonitor` + `FakeLlamaServerRunner`) for host integration tests (`LocalModelsCases.cs`).

## 9. Networked PiSharp instances (`/v1/desk/network`)

Connects PiSharp Desktop instances across a LAN, Tailscale/VPN, or remote URL over pinned-TLS HTTPS, supporting both **PiSharp Desktop Hosts** (`desktop-host`) and headless **`pisharp durable serve`** instances (`durable-device`). Network listening is off by default; local loopback HTTP (`127.0.0.1:4795`) remains unchanged. The network listener refuses the host's own token (`401`): devices pair and use their scoped tokens.

- **Pinned TLS:** Enabling network connections generates a self-signed ECDSA P-256 certificate (`<data>\network-cert.pfx`, ACL-restricted, passphrase encrypted via Data Protection) and listens on HTTPS (default `0.0.0.0:4796`). Peers pin its SHA-256 fingerprint during pairing (or use standard OS CA trust / plain HTTP over SSH tunnels).
- **Scoped peer tokens:** Pairing mints revocable per-client tokens (`dpi_peer_…`, SHA-256 hashed in `<data>\network.json`) with explicit scopes (`observe`, `control`, `delegate`, `gpu`). The app's pairing dialog offers `observe` only until the person ticks more. Each route is matched by its route pattern (`Network/PeerScopes.cs`, security review 2026-12-17, M3); a route not named is the owner's:
  - Owner only: `/v1/tasks` (except running one), `/v1/task-runs`, `/v1/trigger-credentials`, `/v1/schedules`, `/v1/fs/...`, device settings writes (budgets, retention, policies, sources, preferences), and `/v1/desk/stop`, `/autostart`, `/accounts`, `/custom-providers`, `/settings`, `/network`, `/mcp`, `/computer`, `/app-session`.
  - `observe`: every other read. `gpu` (with **Share GPU models**): local model load, unload and chat completions; `observe` or `gpu` read `/v1/desk/local-models`.
  - `delegate`, only while `allowRemoteDelegation` is on (or `control`): `POST /v1/desk/threads` (the thread runs in `ask`; a looser `accessMode` is `403`), and, in a thread that device started, `POST /v1/sessions/{s}/agents/{a}/messages`, `.../abort` and `DELETE .../inbox/{id}`.
  - `control`: every other session, agent, thread and project write (`POST /v1/sessions` included), and `POST /v1/tasks/{id}/run`. Decisions (answering approvals, questions, plan reviews, job approvals and judgments, plan mode, harness config, and an access mode looser than `ask`) only in a session that device started: the host's own sessions are decided in its app. So the host switcher can't answer another PC's own approvals.
  - Revoking or deleting a client archives the sessions it started (`clients[].createdSessions` in `network.json`), which aborts their busy agents and drops their approvals.
- **LAN discovery:** Optional zero-dependency UDP multicast beacons on `239.255.77.80:4797` (TTL=1 local subnet, no secrets). A beacon is a hint: entries are keyed by device id and certificate fingerprint (a spoofed beacon can't replace a real one), the sender's address is listed first, and the list holds at most 64 entries.
- **Shared remote GPU pool:** Paired Desktop Hosts with `gpu` scope expose `POST /v1/desk/local-models/{id}/v1/chat/completions` (running full `LocalLlamaManager` VRAM checks, co-residency, auto-load, and LRU eviction on the GPU host). Client hosts surface those models in `/v1/desk/models` under provider `peer-<slug>` (`Remote GPU · <PeerName>`).
- **Multi-host proxy & CLI adapter:** `/v1/desk/network/peers/{id}/proxy/{**rest}` forwards HTTP + SSE streams to paired Desktop Hosts using DPAPI-stored peer tokens, and adapts headless `pisharp durable serve` instances (`/v1/device`, `/v1/tree`, `/v1/sessions`, `/v1/events`) into `/v1/desk/*` responses for the Desktop UI.
- **Events:** Every setting, pairing, discovery, client, or peer status change raises a `network` event on `/v1/desk/events` (data `{}`); remote GPU model changes also raise `models`.

| Route | Body and answer |
| --- | --- |
| `GET /v1/desk/network` | Full `NetworkSnapshot` (settings, listener state, TLS SHA-256 fingerprint, local IPs, firewall command, active pairing offer, paired clients, LAN discovered peers, connected peers with live status & GPU summary). |
| `PUT /v1/desk/network/settings` | Updates `NetworkSettings` (`enabled`, `displayName`, `bindAddress`, `httpsPort`, `lanDiscoveryEnabled`, `discoveryPort`, `shareGpuModels`, `allowRemoteDelegation`). |
| `POST /v1/desk/network/pair/start` | Body: `{ scopes[] }`. Opens a 5-minute single-use 6-digit pairing code + `pisharp-pair://` link (max 5 failed attempts). Needs the app key. |
| `POST /v1/desk/network/pair/cancel` | Closes the active pairing offer (`204`). |
| `POST /v1/desk/network/pair` | Public handshake (no bearer token required while pairing is open), only on the HTTPS network listener (`403` on loopback HTTP), version 2 (security review 2026-12-17, M4): `{ pairingVersion: 2, nonce, clientFingerprint, proof, clientName, deviceId?, requestedScopes? }` → `{ token, clientId, deviceId, name, version, kind, scopes[], serverProof, pairingVersion }`. `key = PBKDF2-SHA256(code, SHA-256("pisharp-pair/v2\n" + serverFp + "\n" + clientFp + "\n" + nonce), 1,000,000 iterations, 32 bytes)`, fingerprints as upper-case hex without separators (the server's certificate is required: a client won't pair over `http://`); `proof = base64url(HMAC-SHA256(key, "pisharp-pair/v2 client"))`, `serverProof` the same over `"pisharp-pair/v2 server"`. A wrong proof is `401` and uses an attempt; a body with the plain `code` (older PiSharp) is `400`, so older hosts can't pair with this one either way. The client checks `serverProof` before it keeps the token. Someone in the middle who records a proof can still try the 10^6 codes offline before the offer closes; comparing the fingerprint both dialogs show, or using the pairing link, rules that out. |
| `POST /v1/desk/network/clients/{id}/revoke` | Immediately revokes a paired client token (`204`). |
| `DELETE /v1/desk/network/clients/{id}` | Removes a paired client entry (`204`). |
| `POST /v1/desk/network/peers/pair` | Body: `{ url \| pairString, code?, certFingerprint?, name?, useRemoteGpuModels?, autoAllowDelegation? }`. Pairs over pinned HTTPS and saves the peer token encrypted with DPAPI. |
| `POST /v1/desk/network/peers/manual` | Body: `{ url, token, name?, tlsMode?, certFingerprint?, useRemoteGpuModels?, autoAllowDelegation? }`. Connects to a headless `pisharp durable serve`. A Desktop Host's own token is refused on its network listener; pair instead. |
| `PATCH /v1/desk/network/peers/{id}` | Updates `name`, `useRemoteGpuModels`, or `autoAllowDelegation`. |
| `DELETE /v1/desk/network/peers/{id}` | Disconnects and removes a peer (`204`). |
| `POST /v1/desk/network/peers/{id}/test` | Probes reachability, refreshes remote GPU/model list, and answers the updated `PeerView`. |
| `* /v1/desk/network/peers/{id}/proxy/{**rest}` | Multi-host HTTP + SSE proxy (or headless durable-device adapter) for the Desktop Host Switcher. |

### Cross-machine agent tools (`desk.network` extension)

- Read / remote GPU (`Allow`): `peer_list`, `peer_status`, `peer_read_thread`, `peer_llama_load_model`, `peer_llama_unload_model`.
- Delegation (`AlwaysAsk` by default; auto-allowed only when configured peers opt in to `autoAllowDelegation`): `peer_start_thread`, `peer_send_message`, `peer_run_task`.

## 10. External agent harnesses (decision 0022)

Threads may run on PiSharp's own `DurableDeviceHost` (`harness: "pisharp"`, the default) or on a locally installed, unmodified external coding-agent CLI driven over `stdio` by `PiSharp.Harnesses`:
- `antigravity` — Google Antigravity (`agy acp`), over **Agent Client Protocol (ACP)** JSON-RPC 2.0 (v2 preview with v1 fallback);
- `codex` — OpenAI Codex (`codex app-server`), over JSON-RPC 2.0;
- `claude` — Anthropic Claude Code (`claude --print --input-format stream-json --output-format stream-json --verbose --permission-prompt-tool stdio`), over bidirectional NDJSON.

External threads are interactive only; scheduled Agent Tasks stay on `pisharp` so consumer OAuth subscriptions remain within single-user interactive usage terms.

### 10.1 Thread fields

- `NewThread` (`POST /v1/desk/threads`) accepts `harness?: "pisharp" | "antigravity" | "codex" | "claude"` (default `"pisharp"`). For external harnesses, `model` is optional (the harness's default model is used when omitted).
- `Thread` (`GET /v1/desk/threads`) carries `harness` (default `"pisharp"`), `externalSessionId?`, and `harnessStatus?` (`"idle" | "starting" | "ready" | "exited" | "error"`).

### 10.2 Routes (`/v1/desk/harnesses` and external thread routes)

| Route | Body and answer |
| --- | --- |
| `GET /v1/desk/harnesses` | `[{ id, name, protocol, available, binaryPath?, version?, statusNote?, signInHint, capabilities: { models, planMode, resume, approvals, mcpServers }, models: [{ id, name, reasoning, contextWindow, thinkingLevels?, defaultThinkingLevel? }], settings: { enabled, binaryPath?, extraArgs[], passDeskMcp } }]` |
| `POST /v1/desk/harnesses/{id}/probe` | Re-probes binary discovery, version, and live model/effort lists for `{id}` and returns that harness's status object (`404` for an unknown harness). |
| `GET /v1/desk/harnesses/trust/{projectId}` | `{ projectId, path, trusted, warnings[] }`: whether external harnesses may start in the project's folder, and the agent configuration it holds (`.claude/`, `.mcp.json`, `CLAUDE.md`, `.codex/`, `AGENTS.md`), one line each (`404` for an unknown project). |
| `PUT /v1/desk/harnesses/trust/{projectId}` | `{ trusted: bool }` → the same object. Stored in `<data>\harness-trust.json` by folder; raises a `harnesses` desk event. |
| `GET /v1/desk/settings/harnesses` | `{ harnesses: { "<id>": { enabled, binaryPath?, extraArgs[], passDeskMcp } } }` (stored in `<data>\harnesses.json`). |
| `PUT /v1/desk/settings/harnesses` | Updates `<data>\harnesses.json`, raises a `harnesses` desk event, and returns the saved settings. |
| `GET /v1/desk/threads/{sessionId}/events` | SSE stream for an external-harness thread emitting standard `AgentModel` frames (`snapshot`, `batch`) so `PiSharp.Desktop` reuses its transcript reducer unchanged. |
| `POST /v1/desk/threads/{sessionId}/messages` | `{ content, requestId?, whenBusy? }` → `{ ok: true }`. Starts the harness process lazily if idle and submits one prompt turn. |
| `POST /v1/desk/threads/{sessionId}/abort` | `{}` → `{ ok: true }`. Cancels the active turn (`session/cancel`, `turn/interrupt`, or `interrupt` control request) and any pending interactions. |
| `PATCH /v1/desk/threads/{sessionId}/config` | `{ model?: { provider?, modelId }, thinkingLevel?, planMode?: bool }` → `{ ok: true }`. Updates model, effort, and/or plan mode on the live session and persists the choice. |
| `GET /v1/desk/threads/{sessionId}/plan-mode` | `{ enabled: bool }`. |
| `PATCH /v1/desk/threads/{sessionId}/plan-mode` | `{ enabled: bool }` → `{ enabled: bool }`. |
| `POST /v1/desk/threads/{sessionId}/interactions/{taskId}` | Answers a pending `pisharp.plan-approval` (`ExitPlanMode`) or `pisharp.questions` (`AskUserQuestion`) interaction on an external thread. |

Folder trust (security review 2026-12-17): no external harness starts in a folder nobody trusted. `POST /v1/desk/threads` with an external `harness`, and the first message to an external thread whose harness is not running, answer `403 forbidden` naming the folder and its agent configuration until `PUT /v1/desk/harnesses/trust/{projectId}` trusts the project's folder; a worktree thread uses its project's decision. The harness CLI reads the folder's own settings as it starts (Claude Code's `--print` mode skips its own trust dialog), so the app asks first.

Approvals from external harnesses flow through the same `ApprovalBroker` and `/v1/desk/approvals` routes as built-in threads, honouring and syncing each thread's `accessMode` (`ask`, `allowList`, `auto`). A shell prompt (Claude Code `Bash`/`PowerShell`, ACP `execute`, Codex command) is an approval for tool `bash` (or `powershell`) with `arguments.command`, so `always` grants that exact command, not the whole tool. A harness prompt that reaches the data folder asks every time (section 5.1), as a built-in call does. The check resolves relative paths against the thread's folder (its worktree, else its project). A file tool (`Read`, `Write`, `Edit`; ACP `read`, `edit`, `delete`, `move`; a Codex file change) is checked on every path it names: Codex sends a patch's files and `grantRoot`, ACP its `locations`. A file tool that names no file asks every time, and every path-named argument (a command's `cwd`, a `grantRoot`) also counts when it holds the data folder. In `auto` the harnesses do not ask (`bypassPermissions`, Codex `never`) and the check does not apply; the app session key still keeps a harness from answering approvals. Codex threads pin `approvalPolicy` (`untrusted` for `ask` and `allowList`, `never` for `auto`) and the sandbox (`workspace-write`, `danger-full-access` for `auto`, `read-only` in plan mode) on `thread/start`, `thread/resume` and every `turn/start`. A `HarnessSessionOptions` without `OnPermissionRequest` denies every request. Transcript entries are persisted to `<data>\harnesses\<sessionId>.jsonl`. With `--faux`, the host registers deterministic `FauxHarnessAdapter` instances for `antigravity`, `codex`, and `claude` so no external CLI is invoked in automated tests.
