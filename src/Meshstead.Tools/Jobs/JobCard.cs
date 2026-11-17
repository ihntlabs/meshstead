using System.Globalization;
using Meshstead.Jobs;

namespace Meshstead.Tools;

/// <summary>
/// What a job's card says (scheduling design §3): the server's own words, written from the definition the tool parsed, so what the owner
/// approves is exactly what is stored. A card names the job, its schedule in words with the next three runs in the owner's zone, where it
/// posts and its daily budget, and ends with the instruction, in full, as the last thing on it. The only free text before the card's own
/// lines is the job's name (one visible line of at most 80 characters, which leads each line that names it); the instruction, of any
/// length up to its limit, never is. Pure: the caller gives the times and the budget.
/// </summary>
public static class JobCard
{
    /// <summary>
    /// <c>{name}: {schedule}. Next: {three runs}. Posts in Briefs &amp; alerts. Up to {budget} tokens a day.</c>, then the instruction.
    /// </summary>
    public static string Create(string name, JobSchedule schedule, string zone, string instruction, IReadOnlyList<DateTimeOffset> next,
        long dailyTokens) =>
        $"{Summary(name, schedule, zone, next, paused: false, dailyTokens)}\n{Does(instruction)}";

    /// <summary>
    /// An update: the job as it will be, then each field that changes as it was and as it will be, the instruction last. A paused job's
    /// card says it won't run until it is resumed (an update leaves it paused).
    /// </summary>
    public static string Update(Job before, string name, JobSchedule schedule, string instruction, IReadOnlyList<DateTimeOffset> next,
        long dailyTokens)
    {
        var lines = new List<string>
        {
            $"Change the job {before.Name}.",
            Summary(name, schedule, before.TimeZone, next, before.State == JobState.Paused, dailyTokens),
        };
        if (name != before.Name) lines.Add($"Name was {before.Name}, now {name}.");
        if (schedule != before.Schedule)
            lines.Add($"Schedule was {JobTimes.Describe(before.Schedule, before.TimeZone)}, now {JobTimes.Describe(schedule, before.TimeZone)}.");
        if (instruction != before.Instruction)
        {
            lines.Add($"What it does each time was: {before.Instruction ?? NoInstruction}");
            lines.Add($"What it does each time now: {instruction}");
        }
        else lines.Add(Does(instruction));
        return string.Join('\n', lines);
    }

    /// <summary>A resume: the job as it will run again, from now.</summary>
    public static string Resume(Job job, IReadOnlyList<DateTimeOffset> next, long dailyTokens) =>
        $"Turn the job {job.Name} back on.\n{Summary(job.Name, job.Schedule, job.TimeZone, next, paused: false, dailyTokens)}\n{Does(job.Instruction)}";

    public static string Delete(Job job) =>
        $"Delete the job {job.Name} ({JobTimes.Describe(job.Schedule, job.TimeZone)}). It won't run again, and this can't be undone.";

    /// <summary>A time as the card and the tools' answers show it, on the clock of <paramref name="zone"/>: <c>25 Nov 2030 at 8:00</c>.</summary>
    public static string When(DateTimeOffset at, string zone)
    {
        var local = Local(at, zone);
        return $"{local.ToString("d MMM yyyy", CultureInfo.InvariantCulture)} at {local.Hour}:{local.Minute:00}";
    }

    /// <summary><paramref name="at"/> on the clock of <paramref name="zone"/> (as it is, for a zone this host doesn't know).</summary>
    internal static DateTimeOffset Local(DateTimeOffset at, string zone) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var tz) ? TimeZoneInfo.ConvertTime(at, tz) : at;

    private const string NoInstruction = "posts what its check finds, with no model";

    private static string Does(string? instruction) => $"What it does each time: {instruction ?? NoInstruction}";

    private static string Summary(string name, JobSchedule schedule, string zone, IReadOnlyList<DateTimeOffset> next, bool paused, long dailyTokens)
    {
        var when = paused ? "Paused: it runs again only once it's resumed."
            : next.Count == 0 ? "No run is left."
            : $"Next: {string.Join(", ", next.Select(n => When(n, zone)))}.";
        var budget = dailyTokens.ToString("N0", CultureInfo.InvariantCulture);
        return $"{name}: {JobTimes.Describe(schedule, zone)}. {when} Posts in Briefs & alerts. Up to {budget} tokens a day.";
    }
}
