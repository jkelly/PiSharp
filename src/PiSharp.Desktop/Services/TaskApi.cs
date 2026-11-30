// Decision 0019 (PiSharp Desktop): the app's side of the Agent Tasks API (docs/desktop-host-api.md section 3). The calls are
// PiSharp.Durable.Client's TaskClient (HostConnection.Tasks); this file adds the one call it lacks (a trigger credential restricted to a task,
// POST /v1/trigger-credentials {taskId}) and the text the task screens show: schedules, triggers, reasons, statuses, times and durations.
using System.Globalization;
using System.Text.Json.Nodes;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.Services;

/// <summary>A trigger credential as issued: its token is shown only once.</summary>
public sealed record TaskTriggerToken(string Token, string? CredentialId, long? ExpiresAt);

/// <summary>Agent Task calls and texts.</summary>
public static class TaskApi
{
    /// <summary><c>POST /v1/trigger-credentials {label, taskId, expiresInHours}</c>: a credential that may only call this task's webhook.</summary>
    public static async Task<TaskTriggerToken> IssueTaskTriggerAsync(this DurableDeviceClient device, string taskId, string label, int expiresInHours = 8760,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        var answer = await device.SendAsync(HttpMethod.Post, "/v1/trigger-credentials",
            new JsonObject { ["label"] = label, ["taskId"] = taskId, ["expiresInHours"] = expiresInHours }, cancellationToken: cancellationToken).ConfigureAwait(false);
        var token = Str(answer?["token"]) ?? throw new DurableApiException("invalid", "The host issued no token.");
        return new TaskTriggerToken(token, Str(answer?["credential"]?["id"]), Long(answer?["credential"]?["expiresAt"]));
    }

    /// <summary>The webhook URL of a task on a host.</summary>
    public static string WebhookUrl(Uri host, string taskId) => new Uri(host, "v1/tasks/" + Uri.EscapeDataString(taskId) + "/trigger").ToString();

    /// <summary>A curl call of a task's webhook that reads the token from <c>PISHARP_TRIGGER_TOKEN</c>.</summary>
    public static string CurlExample(string url) =>
        $"curl -X POST {url} \\\n  -H \"Authorization: Bearer $PISHARP_TRIGGER_TOKEN\" \\\n  -H \"Content-Type: application/json\" \\\n  -H \"Idempotency-Key: build-1234\" \\\n  -d '{{\"detail\": \"CI finished\"}}'";

    // ---- what a task does and when ----

    /// <summary>"Every day at 03:00", "Every 6 hours", "Once", "Git commit", "Chained", "Manual".</summary>
    public static string WhenTitle(AgentTaskInfo task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.Schedule is { } schedule) return ScheduleTitle(schedule);
        if (task.Triggers is { Count: > 0 } triggers) return TriggerTitle(triggers[0]) + (triggers.Count > 1 ? $" +{triggers.Count - 1}" : "");
        if (task.Chain is not null) return "Chained";
        return "Manual";
    }

    /// <summary>The second line: the cron expression and zone, the glob, the ref, the upstream task.</summary>
    public static string WhenDetail(AgentTaskInfo task, Func<string, string?>? taskName = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.Schedule is { } schedule)
            return schedule.Kind switch
            {
                "cron" => $"{schedule.Expression} · {ZoneLabel(schedule.TimeZone)}",
                "once" => Absolute(schedule.At),
                "interval" => "every " + Minutes(schedule.EveryMinutes ?? 0) + (schedule.AnchorAt is { } anchor ? " from " + Clock(anchor) : ""),
                _ => "",
            };
        if (task.Triggers is { Count: > 0 } triggers) return TriggerDetail(triggers[0]);
        if (task.Chain is { } chain) return $"after {taskName?.Invoke(chain.AfterTaskId) ?? chain.AfterTaskId} {OnText(chain.On)}";
        return "Run now only";
    }

    /// <summary>The glyph of a task's start (Segoe Fluent Icons).</summary>
    public static string WhenGlyph(AgentTaskInfo task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.Schedule is { Kind: "interval" }) return "";
        if (task.Schedule is not null) return "";
        if (task.Triggers is { Count: > 0 } triggers)
            return triggers[0].Kind switch { "file-change" => "", "git-commit" => "", _ => "" };
        if (task.Chain is not null) return "";
        return "";
    }

    public static string ScheduleTitle(TaskScheduleInfo schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        return schedule.Kind switch
        {
            "cron" => CronTitle(schedule.Expression ?? ""),
            "once" => "Once",
            "interval" => "Every " + Minutes(schedule.EveryMinutes ?? 0),
            _ => schedule.Kind,
        };
    }

    /// <summary>A short reading of common cron expressions ("Every day at 03:00", "Sundays at 09:00"), else "Cron".</summary>
    public static string CronTitle(string expression)
    {
        var parts = (expression ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5) return "Cron";
        var (minute, hour, day, month, weekday) = (parts[0], parts[1], parts[2], parts[3], parts[4]);
        if (!int.TryParse(minute, NumberStyles.None, CultureInfo.InvariantCulture, out var m)) return minute == "*" && hour == "*" ? "Every minute" : "Cron";
        if (hour == "*" && day == "*" && month == "*" && weekday == "*") return $"Every hour at :{m:00}";
        if (!int.TryParse(hour, NumberStyles.None, CultureInfo.InvariantCulture, out var h) || month != "*") return "Cron";
        var at = $"{h:00}:{m:00}";
        if (day == "*" && weekday == "*") return "Every day at " + at;
        if (day == "*" && weekday is "1-5" or "MON-FRI") return "Weekdays at " + at;
        if (day == "*" && int.TryParse(weekday, NumberStyles.None, CultureInfo.InvariantCulture, out var w) && w is >= 0 and <= 7)
            return CultureInfo.InvariantCulture.DateTimeFormat.DayNames[w % 7] + "s at " + at;
        if (weekday == "*" && int.TryParse(day, NumberStyles.None, CultureInfo.InvariantCulture, out var d)) return $"Monthly on day {d} at {at}";
        return "Cron";
    }

    public static string TriggerTitle(TaskTriggerInfo trigger)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        return trigger.Kind switch { "file-change" => "File change", "git-commit" => "Git commit", "webhook" => "Webhook", var other => other };
    }

    public static string TriggerDetail(TaskTriggerInfo trigger)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        return trigger.Kind switch
        {
            "file-change" => string.Join(", ", trigger.Globs ?? []) + $" · debounce {trigger.DebounceSeconds ?? 30} s",
            "git-commit" => $"{trigger.Ref} · poll {trigger.PollSeconds ?? 60} s",
            "webhook" => "POST …/trigger",
            _ => "",
        };
    }

    /// <summary>What a task runs: its prompt's first line, or the job.</summary>
    public static string TargetSummary(TaskTargetInfo? target)
    {
        if (target is null) return "";
        if (target.Kind == "job") return "Job " + target.JobId;
        var prompt = (target.Prompt ?? "").Trim();
        var line = prompt.Split('\n')[0].Trim();
        return line.Length > 90 ? line[..90] + "…" : line;
    }

    /// <summary>"project folder", "new worktree per run", "reused worktree".</summary>
    public static string WorkspaceText(TaskWorkspaceInfo? workspace) => workspace?.Mode switch
    {
        "worktree-per-run" => "new worktree per run",
        "reuse-worktree" => "reused worktree",
        _ => "project folder",
    };

    /// <summary>A task's model as the catalog names it ("Claude Haiku 5.5"), or "Default model".</summary>
    public static string ModelName(DeskModelCatalog catalog, WireModelRef? model)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (model is null) return "Default model";
        var found = catalog.Providers.FirstOrDefault(provider => provider.Id == model.Provider)?.Models.FirstOrDefault(each => each.Id == model.ModelId);
        return found is { Name.Length: > 0 } ? found.Name : model.ModelId;
    }

    /// <summary>The logo key of a task's provider.</summary>
    public static string? ModelLogo(DeskModelCatalog catalog, WireModelRef? model)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return model is null ? null : catalog.Providers.FirstOrDefault(provider => provider.Id == model.Provider)?.LogoKey ?? model.Provider;
    }

    public static string OnText(string on) => on switch { "success" => "succeeds", "failure" => "fails", _ => "finishes" };

    public static string ZoneLabel(string? zone) => zone is null or "local" ? "local" : zone;

    // ---- runs ----

    /// <summary>"OK", "Failed", "Needs approval", "Queued", "Running", "Cancelled", "Skipped".</summary>
    public static string StatusLabel(string? status) => status switch
    {
        "succeeded" => "OK",
        "failed" => "Failed",
        "waiting" => "Needs approval",
        "queued" => "Queued",
        "running" => "Running",
        "cancelled" => "Cancelled",
        "skipped" => "Skipped",
        null or "" => "",
        var other => other,
    };

    /// <summary>The <c>Dot</c> and <c>StatusChip</c> tag of a run status: ok, failed, waiting, running or idle.</summary>
    public static string StatusTone(string? status) => status switch
    {
        "succeeded" => "ok",
        "failed" => "failed",
        "waiting" => "waiting",
        "running" => "running",
        _ => "idle",
    };

    public static string StatusGlyph(string? status) => status switch
    {
        "succeeded" => "",
        "failed" => "",
        "waiting" => "",
        "running" => "",
        "queued" => "",
        "cancelled" => "",
        _ => "",
    };

    /// <summary>Why a run started: "Cron 0 3 * * *", "Git commit 276c8d7f", "Chained from …", "Run now".</summary>
    public static string ReasonText(TaskRunReasonInfo? reason, Func<string, string?>? runTask = null)
    {
        if (reason is null) return "";
        var detail = reason.Detail;
        return reason.Kind switch
        {
            "cron" => "Cron" + (detail is { Length: > 0 } ? " " + detail : ""),
            "once" => "Once",
            "interval" => "Interval" + (detail is { Length: > 0 } ? " · " + detail : ""),
            "file-change" => "File change" + (detail is { Length: > 0 } ? " " + FirstLine(detail) : ""),
            "git-commit" => "Git commit" + (detail is { Length: > 0 } ? " " + (detail.Length > 8 ? detail[..8] : detail) : ""),
            "webhook" => "Webhook" + (detail is { Length: > 0 } ? " · " + detail : ""),
            "chain" => "Chained" + (detail is { Length: > 0 } && runTask?.Invoke(detail) is { } upstream ? " from " + upstream : ""),
            "manual" => "Run now",
            var other => other,
        };
    }

    public static string ReasonGlyph(string? kind) => kind switch
    {
        "cron" or "once" => "",
        "interval" => "",
        "file-change" => "",
        "git-commit" => "",
        "webhook" => "",
        "chain" => "",
        _ => "",
    };

    /// <summary>A run's duration: "4m 12s", "41s", "1h 05m"; null before it starts.</summary>
    public static string? Duration(AgentTaskRunInfo run, long now)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.StartedAt is not { } start) return null;
        return Span(TimeSpan.FromMilliseconds(Math.Max(0, (run.EndedAt ?? now) - start)));
    }

    public static string Span(TimeSpan span) => span.TotalHours >= 1
        ? $"{(int)span.TotalHours}h {span.Minutes:00}m"
        : span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes}m {span.Seconds:00}s" : $"{span.Seconds}s";

    public static string Cost(double? usd) => usd is { } cost ? "$" + cost.ToString("0.00", CultureInfo.InvariantCulture) : "—";

    // ---- times (Unix milliseconds, shown in local time) ----

    /// <summary>"Sun Nov 29 03:00", or an em dash.</summary>
    public static string Absolute(long? at) => at is { } ms && ms > 0
        ? Local(ms).ToString("ddd MMM d HH:mm", CultureInfo.CurrentCulture)
        : "—";

    /// <summary>"Today 03:00", "Tomorrow 03:00", "Fri 18:00" (this week), else "Sun Nov 22 09:00".</summary>
    public static string Day(long? at, DateTimeOffset now)
    {
        if (at is not { } ms || ms <= 0) return "—";
        var local = Local(ms);
        var today = now.ToLocalTime().Date;
        var days = (local.Date - today).TotalDays;
        var clock = local.ToString("HH:mm", CultureInfo.CurrentCulture);
        return days switch
        {
            0 => "Today " + clock,
            1 => "Tomorrow " + clock,
            -1 => "Yesterday " + clock,
            > -7 and < 7 => local.ToString("ddd", CultureInfo.CurrentCulture) + " " + clock,
            _ => local.ToString("ddd MMM d HH:mm", CultureInfo.CurrentCulture),
        };
    }

    /// <summary>"in 16 h", "in 3 min", "in 2 days", "5 min ago", "now".</summary>
    public static string Relative(long? at, DateTimeOffset now)
    {
        if (at is not { } ms || ms <= 0) return "";
        var delta = TimeSpan.FromMilliseconds(ms - now.ToUnixTimeMilliseconds());
        var future = delta >= TimeSpan.Zero;
        var span = future ? delta : -delta;
        string text;
        if (span.TotalMinutes < 1) return "now";
        if (span.TotalHours < 1) text = $"{(int)span.TotalMinutes} min";
        else if (span.TotalDays < 2) text = span.Minutes > 0 && span.TotalHours < 10 ? $"{(int)span.TotalHours} h {span.Minutes} min" : $"{(int)Math.Round(span.TotalHours)} h";
        else text = $"{(int)Math.Round(span.TotalDays)} days";
        return future ? "in " + text : text + " ago";
    }

    public static string Clock(long at) => Local(at).ToString("HH:mm", CultureInfo.CurrentCulture);

    public static DateTime Local(long at) => DateTimeOffset.FromUnixTimeMilliseconds(at).ToLocalTime().DateTime;

    public static string Minutes(int minutes) => minutes switch
    {
        >= 1440 when minutes % 1440 == 0 => minutes == 1440 ? "day" : $"{minutes / 1440} days",
        >= 60 when minutes % 60 == 0 => minutes == 60 ? "hour" : $"{minutes / 60} h",
        _ => $"{minutes} min",
    };

    private static string FirstLine(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return lines.Length == 0 ? "" : lines[0].Trim() + (lines.Length > 1 ? $" +{lines.Length - 1}" : "");
    }

    private static string? Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static long? Long(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;
}
