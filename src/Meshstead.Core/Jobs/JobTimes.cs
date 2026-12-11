using System.Globalization;
using System.Text.RegularExpressions;
using Cronos;

namespace Meshstead.Jobs;

/// <summary>
/// Everything about when a job runs, as pure functions of the schedule, the owner's zone and a time given in. Five-field cron
/// (Cronos) is read in the zone, so "Mondays at 8" stays 8 o'clock across a daylight-saving change. Times out are UTC.
/// </summary>
public static partial class JobTimes
{
    private const string FiveFields = "A schedule has five fields: minute, hour, day of month, month and day of week.";
    private const string Unreadable = "That schedule isn't one a job can use.";
    private const string EitherOr = "Give either a repeating schedule or one date and time.";

    /// <summary>
    /// Reads what the model proposed. <paramref name="cron"/> or <paramref name="once"/>, not both and not neither.
    /// <paramref name="once"/> is a wall-clock time in <paramref name="timeZone"/>: its clock reading is used and its offset is
    /// ignored (an hour that happens twice is taken at its first occurrence). The schedule keeps the instant, in UTC. Refuses
    /// a bad zone, a time that has passed or never happens on its day, and a cadence under <see cref="JobLimits.Floor"/> in
    /// the year after its first run from <paramref name="now"/>.
    /// </summary>
    public static (JobSchedule? Schedule, string? Refusal) Parse(string? cron, DateTimeOffset? once, string timeZone, DateTimeOffset now)
    {
        var hasCron = !string.IsNullOrWhiteSpace(cron);
        if (hasCron == once.HasValue) return (null, EitherOr);
        if (FindZone(timeZone) is not { } zone) return (null, $"Unknown time zone '{timeZone}'.");

        return hasCron ? ParseCron(cron!, zone, now) : ParseOnce(once!.Value, timeZone, zone, now);
    }

    private static (JobSchedule?, string?) ParseCron(string cron, TimeZoneInfo zone, DateTimeOffset now)
    {
        var fields = cron.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5) return (null, FiveFields);

        var expression = string.Join(' ', fields);
        CronExpression parsed;
        try { parsed = CronExpression.Parse(expression, CronFormat.Standard); }
        catch (CronFormatException) { return (null, Unreadable); }

        if (parsed.GetNextOccurrence(now, zone) is not { } first) return (null, "That schedule never happens.");

        // A year of occurrences from the first run (not from now: "0,3 0 29 2 *" first runs in 2028), stopping at the first gap that is
        // too short. "0,3 0 1 * *" is fine all month and wrong once a month.
        var horizon = first.AddYears(1);
        DateTimeOffset? previous = null;
        var cursor = now;
        while (parsed.GetNextOccurrence(cursor, zone) is { } next && next <= horizon)
        {
            if (previous is { } before && next - before < JobLimits.Floor)
                return (null, $"A job can't run more often than every {(int)JobLimits.Floor.TotalMinutes} minutes.");
            previous = next;
            cursor = next;
        }
        return (new JobSchedule(expression, null), null);
    }

    private static (JobSchedule?, string?) ParseOnce(DateTimeOffset once, string timeZone, TimeZoneInfo zone, DateTimeOffset now)
    {
        var wall = once.DateTime;
        if (zone.IsInvalidTime(wall)) return (null, $"That time doesn't exist on that day in {timeZone}.");

        // An hour that happens twice (clocks going back) is taken at its first occurrence: the larger offset.
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        var at = new DateTimeOffset(wall, offset).ToUniversalTime();
        return at <= now ? (null, "That time has already passed.") : (new JobSchedule(null, at), null);
    }

    /// <summary>The first run strictly after <paramref name="after"/> (so a run that is due is never found twice), or null for a spent one-shot. UTC.</summary>
    public static DateTimeOffset? Next(JobSchedule schedule, string timeZone, DateTimeOffset after)
    {
        if (schedule.Once is { } at) return at > after ? at.ToUniversalTime() : null;
        if (string.IsNullOrWhiteSpace(schedule.Cron)) return null;

        var zone = FindZone(timeZone) ?? throw new ArgumentException($"Unknown time zone '{timeZone}'.", nameof(timeZone));
        var expression = CronExpression.Parse(schedule.Cron, CronFormat.Standard);
        return expression.GetNextOccurrence(after, zone)?.ToUniversalTime();
    }

    /// <summary>Next run for a <see cref="Job"/>, supporting both scheduled jobs and pure arrival-triggered jobs.</summary>
    public static DateTimeOffset? Next(Job job, DateTimeOffset after)
    {
        if (job.Schedule.Cron is not null || job.Schedule.Once is not null)
            return Next(job.Schedule, job.TimeZone, after);
        if (job.Arrival is { } arrival)
        {
            // Push-only inbound webhooks never poll on a timer.
            if (arrival.Source == JobArrivalSource.Webhook)
                return null;
            var minutes = Math.Max((int)JobLimits.Floor.TotalMinutes, arrival.PollIntervalMinutes);
            return after.ToUniversalTime().AddMinutes(minutes);
        }
        return null;
    }

    /// <summary>The next three runs after <paramref name="after"/> (fewer for a one-shot), for the card.</summary>
    public static IReadOnlyList<DateTimeOffset> NextThree(JobSchedule schedule, string timeZone, DateTimeOffset after)
    {
        var runs = new List<DateTimeOffset>(3);
        var cursor = after;
        while (runs.Count < 3 && Next(schedule, timeZone, cursor) is { } next)
        {
            runs.Add(next);
            cursor = next;
        }
        return runs;
    }

    /// <summary>The schedule in words, always ending <c> · {zone}</c>. A shape not listed here reads as the expression itself.</summary>
    public static string Describe(JobSchedule schedule, string timeZone)
    {
        var words = schedule.Once is { } at ? DescribeOnce(at, timeZone) : DescribeCron(schedule.Cron ?? "");
        return $"{words} · {timeZone}";
    }

    /// <summary>Describes a job's schedule or arrival trigger in words.</summary>
    public static string Describe(Job job)
    {
        if (job.Schedule.Cron is null && job.Schedule.Once is null && job.Arrival is { } arrival)
            return $"{DescribeArrival(arrival)} · {job.TimeZone}";
        return Describe(job.Schedule, job.TimeZone);
    }

    /// <summary>Human-readable summary of a <see cref="JobArrivalTrigger"/>.</summary>
    public static string DescribeArrival(JobArrivalTrigger arrival)
    {
        if (arrival.Source == JobArrivalSource.Webhook)
        {
            return string.IsNullOrWhiteSpace(arrival.EventFilter)
                ? "On inbound webhook"
                : $"On inbound webhook ({arrival.EventFilter})";
        }
        var src = arrival.Source switch
        {
            JobArrivalSource.Mail => "mail arrival",
            JobArrivalSource.Calendar => "calendar update",
            _ => "mail or calendar arrival",
        };
        var minutes = Math.Max((int)JobLimits.Floor.TotalMinutes, arrival.PollIntervalMinutes);
        return arrival.Mode == JobArrivalMode.Always
            ? $"Every {minutes} minutes ({src} brief)"
            : $"On {src} (checked every {minutes} minutes)";
    }

    private static string DescribeOnce(DateTimeOffset at, string timeZone)
    {
        var local = FindZone(timeZone) is { } zone ? TimeZoneInfo.ConvertTime(at, zone) : at;
        return $"Once, on {local.ToString("d MMM yyyy", CultureInfo.InvariantCulture)} at {Clock(local.Hour, local.Minute)}";
    }

    private static string Clock(int hour, int minute) => $"{hour}:{minute:00}";

    // The minute steps that restart cleanly every hour and are not under the floor.
    private static readonly int[] StepsOfAnHour = [5, 6, 10, 12, 15, 20, 30];

    private static string DescribeCron(string cron)
    {
        var fallback = $"on the schedule `{cron}`";
        var f = cron.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (f.Length != 5) return fallback;
        var (minute, hour, dayOfMonth, month, dayOfWeek) = (f[0], f[1], f[2], f[3], f[4]);
        if (month != "*") return fallback;

        // A fixed time of day: daily, on some days of the week, or on one day of the month.
        if (Number(minute, 59) is { } m && Number(hour, 23) is { } h)
        {
            var at = Clock(h, m);
            if (dayOfMonth == "*")
                return dayOfWeek == "*" ? $"Every day at {at}" : Days(dayOfWeek) is { } days ? $"{days.Plural} at {at}" : fallback;
            if (dayOfWeek == "*" && Number(dayOfMonth, 31) is { } day && day >= 1)
                return $"On day {day} of each month at {at}";
            return fallback;
        }

        // Every N minutes, all day or between two hours, on every day or some days of the week.
        if (dayOfMonth == "*" && Step(minute) is { } n)
        {
            var every = $"Every {n} minutes";
            if (hour != "*")
            {
                if (HourRange(hour) is not var (from, to)) return fallback;
                every += $" from {Clock(from, 0)} to {Clock(to, 59)}";
            }
            if (dayOfWeek == "*") return every;
            return Days(dayOfWeek) is { } days ? $"{every} on {days.On}" : fallback;
        }

        return fallback;
    }

    private static int? Number(string field, int max) =>
        DigitsPattern().IsMatch(field) && int.Parse(field, CultureInfo.InvariantCulture) is var n && n <= max ? n : null;

    private static int? Step(string minute) =>
        StepPattern().Match(minute) is { Success: true } s && int.Parse(s.Groups[1].Value, CultureInfo.InvariantCulture) is var n && StepsOfAnHour.Contains(n) ? n : null;

    private static (int From, int To)? HourRange(string hour) =>
        RangePattern().Match(hour) is { Success: true } r
        && int.Parse(r.Groups[1].Value, CultureInfo.InvariantCulture) is var from
        && int.Parse(r.Groups[2].Value, CultureInfo.InvariantCulture) is var to
        && from <= to && to <= 23
            ? (from, to) : null;

    private static readonly string[] DayNames = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

    /// <summary>The days a day-of-week field names (single days, lists, ranges; 7 is Sunday), as "Mondays and Fridays" and as "weekdays" or "Mondays and Fridays" after "on". Null for anything else.</summary>
    private static (string Plural, string On)? Days(string field)
    {
        var days = new SortedSet<int>();
        foreach (var part in field.Split(','))
        {
            if (DigitsPattern().IsMatch(part) && int.Parse(part, CultureInfo.InvariantCulture) is var day && day <= 7)
                days.Add(day == 0 ? 7 : day);
            else if (RangePattern().Match(part) is { Success: true } r
                     && int.Parse(r.Groups[1].Value, CultureInfo.InvariantCulture) is var first
                     && int.Parse(r.Groups[2].Value, CultureInfo.InvariantCulture) is var last && first <= last && last <= 7)
                for (var d = first; d <= last; d++) days.Add(d == 0 ? 7 : d);
            else return null;
        }
        if (days.Count == 0) return null;

        if (days.SetEquals([1, 2, 3, 4, 5])) return ("Weekdays", "weekdays");
        var names = days.Select(d => DayNames[d % 7] + "s").ToList();
        var listed = names.Count == 1 ? names[0] : $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}";
        return (listed, listed);
    }

    [GeneratedRegex(@"^\d{1,2}$")] private static partial Regex DigitsPattern();
    [GeneratedRegex(@"^(\d{1,2})-(\d{1,2})$")] private static partial Regex RangePattern();
    [GeneratedRegex(@"^\*/(\d{1,2})$")] private static partial Regex StepPattern();

    private static TimeZoneInfo? FindZone(string id) =>
        !string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : null;
}
