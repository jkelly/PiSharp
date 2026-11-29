// PiSharp-only (Decision 0019, P3): catalog version 8, the Agent Task tables. A task row keeps the contract's JSON and the scheduler's state
// (the last admitted slot and the triggers' last-seen files and commits), so a restart neither fires a slot twice nor misses a change made
// while the device was off. A run row is the run's receipt: its id is derived from the slot or trigger that admitted it, so admitting the same
// slot again finds the row. Trigger credentials gain an optional task scope.
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace PiSharp.Durable.Hosting;

internal sealed partial class SessionCatalog
{
    private const string SchemaV8 = """
        CREATE TABLE agent_tasks (id TEXT PRIMARY KEY, created_at INTEGER NOT NULL, value TEXT NOT NULL, state TEXT NOT NULL);
        CREATE TABLE agent_task_runs (
          id TEXT PRIMARY KEY, task_id TEXT NOT NULL, status TEXT NOT NULL, session_id TEXT, queued_at INTEGER NOT NULL, value TEXT NOT NULL
        );
        CREATE INDEX agent_task_runs_task ON agent_task_runs(task_id, queued_at);
        CREATE INDEX agent_task_runs_status ON agent_task_runs(status);
        CREATE INDEX agent_task_runs_session ON agent_task_runs(session_id);
        ALTER TABLE trigger_credentials ADD COLUMN task_id TEXT;
        """;

    /// <summary>At most this many settled runs are kept per task; older ones are removed as new ones are admitted.</summary>
    internal const int MaxRunsPerTask = 1000;

    public IReadOnlyList<(AgentTaskDefinition Task, JsonObject State)> AgentTasks()
    {
        lock (gate)
        {
            using var command = Command(connection, null, "SELECT value, state FROM agent_tasks ORDER BY created_at, rowid;", []);
            using var reader = command.ExecuteReader();
            var result = new List<(AgentTaskDefinition, JsonObject)>();
            while (reader.Read()) result.Add((AgentTaskDefinition.FromJson(TaskJson.Parse(reader.GetString(0))), TaskJson.Parse(reader.GetString(1))));
            return result;
        }
    }

    public (AgentTaskDefinition Task, JsonObject State)? AgentTask(string id)
    {
        lock (gate)
        {
            using var command = Command(connection, null, "SELECT value, state FROM agent_tasks WHERE id = $id;", [("$id", id)]);
            using var reader = command.ExecuteReader();
            return reader.Read() ? (AgentTaskDefinition.FromJson(TaskJson.Parse(reader.GetString(0))), TaskJson.Parse(reader.GetString(1))) : null;
        }
    }

    public void SaveAgentTask(AgentTaskDefinition task, JsonObject state)
    {
        lock (gate) Execute(connection, null,
            "INSERT INTO agent_tasks (id, created_at, value, state) VALUES ($id, $created, $value, $state) " +
            "ON CONFLICT(id) DO UPDATE SET value = excluded.value, state = excluded.state;",
            ("$id", task.Id), ("$created", task.CreatedAt), ("$value", task.StoredJson().ToJsonString()), ("$state", state.ToJsonString()));
    }

    public void SaveAgentTaskState(string id, JsonObject state)
    { lock (gate) Execute(connection, null, "UPDATE agent_tasks SET state = $state WHERE id = $id;", ("$state", state.ToJsonString()), ("$id", id)); }

    /// <summary>Removes a task and revokes the trigger credentials restricted to it. Its runs stay in the history.</summary>
    public void DeleteAgentTask(string id)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            Execute(connection, transaction, "DELETE FROM trigger_credentials WHERE task_id = $id;", ("$id", id));
            Execute(connection, transaction, "DELETE FROM agent_tasks WHERE id = $id;", ("$id", id));
            transaction.Commit();
        }
    }

    /// <summary>Adds a run unless its id exists; returns the stored run either way, and whether it was added.</summary>
    public (AgentTaskRun Run, bool Added) AddTaskRun(AgentTaskRun run)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            if (ReadRun(transaction, run.Id) is { } existing) return (existing, false);
            Execute(connection, transaction,
                "INSERT INTO agent_task_runs (id, task_id, status, session_id, queued_at, value) VALUES ($id, $task, $status, $session, $queued, $value);",
                ("$id", run.Id), ("$task", run.TaskId), ("$status", run.Status), ("$session", run.SessionId), ("$queued", run.QueuedAt),
                ("$value", run.ToJson().ToJsonString()));
            Execute(connection, transaction,
                "DELETE FROM agent_task_runs WHERE task_id = $task AND status IN ('succeeded','failed','cancelled','skipped') AND id NOT IN " +
                "(SELECT id FROM agent_task_runs WHERE task_id = $task ORDER BY queued_at DESC, rowid DESC LIMIT $keep);",
                ("$task", run.TaskId), ("$keep", MaxRunsPerTask));
            transaction.Commit();
            return (run, true);
        }
    }

    public void SaveTaskRun(AgentTaskRun run)
    {
        lock (gate) Execute(connection, null,
            "UPDATE agent_task_runs SET status = $status, session_id = $session, value = $value WHERE id = $id;",
            ("$status", run.Status), ("$session", run.SessionId), ("$value", run.ToJson().ToJsonString()), ("$id", run.Id));
    }

    public AgentTaskRun? TaskRun(string id) { lock (gate) return ReadRun(null, id); }

    public AgentTaskRun? TaskRunForSession(string sessionId)
    {
        lock (gate)
        {
            var value = Scalar(connection, null, "SELECT value FROM agent_task_runs WHERE session_id = $session ORDER BY queued_at DESC, rowid DESC LIMIT 1;", ("$session", sessionId)) as string;
            return value is null ? null : AgentTaskRun.FromJson(TaskJson.Parse(value));
        }
    }

    /// <summary>Runs newest first, filtered.</summary>
    public IReadOnlyList<AgentTaskRun> TaskRuns(TaskRunQuery query)
    {
        lock (gate)
        {
            var where = new List<string>();
            var parameters = new List<(string, object?)> { ("$limit", query.Limit) };
            if (query.Status is { } status) { where.Add("status = $status"); parameters.Add(("$status", status)); }
            if (query.TaskId is { } task) { where.Add("task_id = $task"); parameters.Add(("$task", task)); }
            if (query.Before is { } before) { where.Add("queued_at < $before"); parameters.Add(("$before", before)); }
            using var command = Command(connection, null, "SELECT value FROM agent_task_runs" + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "") +
                " ORDER BY queued_at DESC, rowid DESC LIMIT $limit;", [.. parameters]);
            using var reader = command.ExecuteReader();
            var result = new List<AgentTaskRun>();
            while (reader.Read()) result.Add(AgentTaskRun.FromJson(TaskJson.Parse(reader.GetString(0))));
            return result;
        }
    }

    /// <summary>Every queued, running or waiting run, oldest first.</summary>
    public IReadOnlyList<AgentTaskRun> OpenTaskRuns(string? taskId = null)
    {
        lock (gate)
        {
            using var command = Command(connection, null, "SELECT value FROM agent_task_runs WHERE status IN ('queued','running','waiting')" +
                (taskId is null ? "" : " AND task_id = $task") + " ORDER BY queued_at, rowid;", taskId is null ? [] : [("$task", taskId)]);
            using var reader = command.ExecuteReader();
            var result = new List<AgentTaskRun>();
            while (reader.Read()) result.Add(AgentTaskRun.FromJson(TaskJson.Parse(reader.GetString(0))));
            return result;
        }
    }

    /// <summary>The task's newest run.</summary>
    public AgentTaskRun? LastTaskRun(string taskId)
    {
        lock (gate)
        {
            var value = Scalar(connection, null, "SELECT value FROM agent_task_runs WHERE task_id = $task ORDER BY queued_at DESC, rowid DESC LIMIT 1;", ("$task", taskId)) as string;
            return value is null ? null : AgentTaskRun.FromJson(TaskJson.Parse(value));
        }
    }

    public bool TasksPaused()
    { lock (gate) return Scalar(connection, null, "SELECT value FROM meta WHERE key = 'tasks_paused';") is "1"; }

    public void SetTasksPaused(bool paused)
    {
        lock (gate) Execute(connection, null,
            "INSERT INTO meta (key, value) VALUES ('tasks_paused', $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value;", ("$value", paused ? "1" : "0"));
    }

    private AgentTaskRun? ReadRun(SqliteTransaction? transaction, string id) =>
        Scalar(connection, transaction, "SELECT value FROM agent_task_runs WHERE id = $id;", ("$id", id)) is string value ? AgentTaskRun.FromJson(TaskJson.Parse(value)) : null;
}
