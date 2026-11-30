// PiSharp-only (Decision 0019, P3): the clock of Agent Tasks. Cron expressions are Cronos's 5-field standard format in a Windows or IANA time
// zone (or the machine's), so a daily 02:30 run on a spring-forward day fires when the clock jumps to 03:00, and a 01:30 run on a fall-back
// day fires once. A slot is the fire time in Unix milliseconds; JobSchedules' rule applies: a slot is admitted once, missed slots merge.
using System.Collections.Concurrent;
using System.Globalization;
using Cronos;

namespace PiSharp.Durable.Hosting;

/// <summary>Fire times of a <see cref="TaskSchedule"/>.</summary>
public static class TaskSchedules
{
    private static readonly ConcurrentDictionary<string, CronExpression> Parsed = new(StringComparer.Ordinal);

    /// <summary>The time zone of a schedule: <c>local</c> (or blank) is the machine's; otherwise a Windows or IANA id.</summary>
    /// <exception cref="HostInvalidException">An unknown time zone.</exception>
    public static TimeZoneInfo Zone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Equals("local", StringComparison.OrdinalIgnoreCase)) return TimeZoneInfo.Local;
        if (id.Equals("utc", StringComparison.OrdinalIgnoreCase)) return TimeZoneInfo.Utc;
        if (TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone)) return zone;
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var windows) && TimeZoneInfo.TryFindSystemTimeZoneById(windows, out zone)) return zone;
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) && TimeZoneInfo.TryFindSystemTimeZoneById(iana, out zone)) return zone;
        throw new HostInvalidException($"Unknown time zone {id}. Use a Windows or IANA id, or local.");
    }

    /// <summary>Checks a schedule: a 5-field cron expression and a known time zone, an interval of 1 to 525600 minutes.</summary>
    /// <exception cref="HostInvalidException">It cannot run.</exception>
    public static void Check(TaskSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        switch (schedule.Kind)
        {
            case "cron":
                Cron(schedule.Expression);
                Zone(schedule.TimeZone);
                break;
            case "once":
                if (schedule.At is not ( >= 0 and <= TaskJson.MaxTime)) throw new HostInvalidException("schedule.at is required.");
                break;
            case "interval":
                if (schedule.EveryMinutes is not ( >= 1 and <= 525_600)) throw new HostInvalidException("schedule.everyMinutes must be 1 to 525600.");
                break;
            default:
                throw new HostInvalidException("schedule.kind must be one of cron, once, interval.");
        }
    }

    /// <summary>The first fire time after <paramref name="after"/> (Unix milliseconds), or null when there is none.</summary>
    public static long? Next(TaskSchedule schedule, long after)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        switch (schedule.Kind)
        {
            case "cron":
                return Cron(schedule.Expression).GetNextOccurrence(Utc(after), Zone(schedule.TimeZone), inclusive: false) is { } next ? Ms(next) : null;
            case "once":
                return schedule.At > after ? schedule.At : null;
            default:
                var anchor = schedule.AnchorAt ?? 0;
                var every = schedule.EveryMinutes!.Value * 60_000L;
                return after < anchor ? anchor : checked(anchor + ((after - anchor) / every + 1) * every);
        }
    }

    /// <summary>The newest fire time at or before <paramref name="now"/>, or null when there is none.</summary>
    public static long? Latest(TaskSchedule schedule, long now)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        switch (schedule.Kind)
        {
            case "cron":
                // Cronos moves a time inside a DST gap forward when it searches forward and back when it searches back; the slot is the
                // forward one, so that Latest names the times Next does.
                var cron = Cron(schedule.Expression);
                var zone = Zone(schedule.TimeZone);
                var at = now;
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    if (cron.GetPreviousOccurrence(Utc(at), zone, inclusive: true) is not { } previous) return null;
                    var candidate = Ms(previous);
                    if (Next(schedule, candidate - 1) is { } forward && forward <= now)
                    {
                        while (Next(schedule, forward) is { } later && later <= now) forward = later;
                        return forward;
                    }
                    at = candidate - 1;
                }
                return null;
            case "once":
                return schedule.At <= now ? schedule.At : null;
            default:
                var anchor = schedule.AnchorAt ?? 0;
                var every = schedule.EveryMinutes!.Value * 60_000L;
                return now < anchor ? null : anchor + (now - anchor) / every * every;
        }
    }

    /// <summary>The next <paramref name="count"/> (1 to 100) fire times after <paramref name="after"/>, and the schedule in words.</summary>
    /// <exception cref="HostInvalidException">The schedule cannot run.</exception>
    public static TaskSchedulePreview Preview(TaskSchedule schedule, long after, int count = 5)
    {
        Check(schedule);
        if (count is < 1 or > 100) throw new HostInvalidException("count must be 1 to 100.");
        var times = new List<long>();
        var at = after;
        while (times.Count < count && Next(schedule, at) is { } next)
        {
            times.Add(next);
            at = next;
        }
        return new TaskSchedulePreview(times, Describe(schedule));
    }

    /// <summary>The schedule in words, for example "At 03:00 every day" or "Every 15 minutes".</summary>
    public static string Describe(TaskSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        switch (schedule.Kind)
        {
            case "once":
                return "Once at " + DateTimeOffset.FromUnixTimeMilliseconds(schedule.At ?? 0).ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
            case "interval":
                var minutes = schedule.EveryMinutes ?? 0;
                return minutes switch
                {
                    1 => "Every minute",
                    1440 => "Every day",
                    10080 => "Every week",
                    _ when minutes % 1440 == 0 => $"Every {minutes / 1440} days",
                    60 => "Every hour",
                    _ when minutes % 60 == 0 => $"Every {minutes / 60} hours",
                    _ => $"Every {minutes} minutes",
                };
            default:
                var text = DescribeCron(schedule.Expression ?? "");
                return schedule.TimeZone is { } zone && !zone.Equals("local", StringComparison.OrdinalIgnoreCase) ? $"{text} ({zone})" : text;
        }
    }

    private static string DescribeCron(string expression)
    {
        var fields = expression.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5) return "Cron " + expression;
        var (minute, hour, day, month, weekday) = (fields[0], fields[1], fields[2], fields[3], fields[4]);
        static bool Number(string field, int max, out int value) =>
            int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value <= max;
        if (minute == "*" && hour == "*" && day == "*" && month == "*" && weekday == "*") return "Every minute";
        if (minute.StartsWith("*/", StringComparison.Ordinal) && Number(minute[2..], 59, out var step) && hour == "*" && day == "*" && month == "*" && weekday == "*")
            return step == 1 ? "Every minute" : $"Every {step} minutes";
        if (Number(minute, 59, out var m) && hour == "*" && day == "*" && month == "*" && weekday == "*")
            return m == 0 ? "At the start of every hour" : $"At minute {m} of every hour";
        if (Number(minute, 59, out m) && hour.StartsWith("*/", StringComparison.Ordinal) && Number(hour[2..], 23, out var hours) && day == "*" && month == "*" && weekday == "*")
            return $"At minute {m} every {hours} hours";
        if (Number(minute, 59, out m) && Number(hour, 23, out var h) && month == "*")
        {
            var time = $"At {h:00}:{m:00}";
            if (day == "*" && weekday == "*") return time + " every day";
            if (day == "*" && Weekdays(weekday) is { } days) return days == "Monday to Friday" ? time + " on weekdays" : $"{time} on {days}";
            if (weekday == "*" && Number(day, 31, out var d) && d >= 1) return $"{time} on day {d} of every month";
        }
        return "Cron " + expression;
    }

    private static string? Weekdays(string field)
    {
        string[] names = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"];
        if (field is "1-5" or "MON-FRI" or "mon-fri") return "Monday to Friday";
        var parts = field.Split(',');
        var result = new List<string>();
        foreach (var part in parts)
        {
            if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var day) && day <= 7) result.Add(names[day]);
            else if (names.FirstOrDefault(name => name[..3].Equals(part, StringComparison.OrdinalIgnoreCase)) is { } named) result.Add(named);
            else return null;
        }
        return string.Join(", ", result);
    }

    private static CronExpression Cron(string? expression)
    {
        var text = expression?.Trim() ?? "";
        if (text.Length is 0 or > 200 || text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length != 5)
            throw new HostInvalidException("schedule.expression must be a 5-field cron expression, such as \"0 3 * * *\".");
        if (Parsed.TryGetValue(text, out var cached)) return cached;
        try
        {
            var parsed = CronExpression.Parse(text, CronFormat.Standard);
            if (Parsed.Count < 1000) Parsed[text] = parsed;
            return parsed;
        }
        catch (CronFormatException failure)
        {
            throw new HostInvalidException($"schedule.expression is not a valid cron expression: {failure.Message}");
        }
    }

    private static DateTime Utc(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(ms, 0, TaskJson.MaxTime)).UtcDateTime;

    private static long Ms(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
}
