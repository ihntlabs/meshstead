using System.Globalization;
using Meshstead.Jobs;

namespace Meshstead.Tools;

/// <summary>
/// What a job's card says (scheduling design §3): the server's own words, written from the definition the tool parsed, so what the owner
/// approves is exactly what is stored. A card names the job, its schedule in words with the next three runs in the owner's zone, where it
/// posts and its daily budget, and ends with the instruction, in full, as the last thing on it. The only free text before the card's own
/// lines is the job's name (one visible line of at most 80 characters, which leads each line that names it); the instruction, of any
/// length up to its limit, never is. Pure: the caller gives the times and the budget.
/// <para>A job with a check (Task 8b) also says, in the card's own words, which addresses it fetches before each run and that it goes on
/// only when that finds something new; and its script, when it has one, is the last thing on the card, in full, exactly as it is
/// stored and run, so what the owner approves is exactly what runs.</para>
/// </summary>
public static class JobCard
{
    /// <summary>
    /// <c>{name}: {schedule}. Next: {three runs}. Posts in Briefs &amp; alerts. Up to {budget} tokens a day.</c>, then the instruction.
    /// </summary>
    public static string Create(string name, JobSchedule schedule, string zone, string? instruction, IReadOnlyList<DateTimeOffset> next,
        long dailyTokens, JobCheck? check = null, JobArrivalTrigger? arrival = null, string? targetRoomName = null,
        IReadOnlyList<string>? secrets = null) =>
        Lines(Summary(name, schedule, zone, next, paused: false, dailyTokens, arrival, targetRoomName), Checks(check), ArrivalLine(arrival), SecretsLine(secrets), Does(instruction), Script(check));

    /// <summary>
    /// An update: the job as it will be, then each field that changes as it was and as it will be, the instruction last. A paused job's
    /// card says it won't run until it is resumed (an update leaves it paused).
    /// </summary>
    public static string Update(Job before, string name, JobSchedule schedule, string? instruction, IReadOnlyList<DateTimeOffset> next,
        long dailyTokens, JobCheck? check = null, JobArrivalTrigger? arrival = null,
        string? beforeTargetRoomName = null, string? afterTargetRoomName = null, Guid? afterTargetRoomId = null,
        IReadOnlyList<string>? afterSecrets = null)
    {
        var lines = new List<string>
        {
            $"Change the job {before.Name}.",
            Summary(name, schedule, before.TimeZone, next, before.State == JobState.Paused, dailyTokens, arrival, afterTargetRoomName),
        };
        if (name != before.Name) lines.Add($"Name was {before.Name}, now {name}.");
        if (schedule != before.Schedule)
            lines.Add($"Schedule was {JobTimes.Describe(before.Schedule, before.TimeZone)}, now {JobTimes.Describe(schedule, before.TimeZone)}.");
        if (afterTargetRoomId != before.TargetRoomId)
        {
            var wasWhere = before.TargetRoomId is null ? "Briefs & alerts (private)" : $"shared room: {beforeTargetRoomName ?? before.TargetRoomId.Value.ToString()}";
            var nowWhere = afterTargetRoomId is null ? "Briefs & alerts (private)" : $"shared room: {afterTargetRoomName ?? afterTargetRoomId.Value.ToString()}";
            lines.Add($"Where it posts was {wasWhere}, now {nowWhere}.");
        }
        if (!SameCheck(check, before.Check)) lines.Add($"Check was: {Fetches(before.Check, below: false)}. Now: {Fetches(check)}.");
        else if (Checks(check) is { } checks) lines.Add(checks);
        if (!SameArrival(arrival, before.Arrival)) lines.Add($"Trigger was: {DescribeArrivalOrNone(before.Arrival)}. Now: {DescribeArrivalOrNone(arrival)}.");
        else if (ArrivalLine(arrival) is { } arrLine) lines.Add(arrLine);
        if (afterSecrets is not null && !afterSecrets.SequenceEqual(before.Secrets, StringComparer.OrdinalIgnoreCase))
        {
            var was = before.Secrets.Count == 0 ? "none" : string.Join(", ", before.Secrets);
            var now = afterSecrets.Count == 0 ? "none" : string.Join(", ", afterSecrets);
            lines.Add($"Secrets granted were: {was}. Now: {now}.");
        }
        else if (SecretsLine(afterSecrets ?? before.Secrets) is { } secLine)
        {
            lines.Add(secLine);
        }
        if (instruction != before.Instruction)
        {
            lines.Add($"What it does each time was: {before.Instruction ?? NoInstruction}");
            lines.Add($"What it does each time now: {instruction ?? NoInstruction}");
        }
        else lines.Add(Does(instruction));
        if (Script(check) is { } script) lines.Add(script);
        return string.Join('\n', lines);
    }

    /// <summary>Whether two checks fetch the same addresses, in the same order, and run the same script (or neither has one).</summary>
    public static bool SameCheck(JobCheck? a, JobCheck? b) =>
        a is null || b is null ? a is null && b is null : a.Fetch.SequenceEqual(b.Fetch, StringComparer.Ordinal) && a.Script == b.Script;

    public static bool SameArrival(JobArrivalTrigger? a, JobArrivalTrigger? b) =>
        a is null || b is null
            ? a is null && b is null
            : a.Source == b.Source && a.Mode == b.Mode && a.AccountId == b.AccountId && a.Folder == b.Folder
              && a.FromFilter == b.FromFilter && a.SubjectFilter == b.SubjectFilter
              && a.UnreadOnly == b.UnreadOnly && a.LookaheadHours == b.LookaheadHours
              && a.PollIntervalMinutes == b.PollIntervalMinutes
              && a.WebhookId == b.WebhookId && a.EventFilter == b.EventFilter;

    /// <summary>A resume: the job as it will run again, from now.</summary>
    public static string Resume(Job job, IReadOnlyList<DateTimeOffset> next, long dailyTokens, string? targetRoomName = null) =>
        Lines($"Turn the job {job.Name} back on.", Summary(job.Name, job.Schedule, job.TimeZone, next, paused: false, dailyTokens, job.Arrival, targetRoomName), Checks(job.Check),
            ArrivalLine(job.Arrival), Does(job.Instruction), Script(job.Check));

    public static string Delete(Job job) =>
        $"Delete the job {job.Name} ({JobTimes.Describe(job)}). It won't run again, and this can't be undone.";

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

    private static string Lines(params string?[] lines) => string.Join('\n', lines.Where(l => l is not null));

    /// <summary>What a check does before each run, in the card's own words around the addresses; null for a job with none.</summary>
    private static string? Checks(JobCheck? check) => check is null ? null
        : $"Before each run it checks first: it {Fetches(check)}, and goes on only when that finds something new.";

    /// <summary>
    /// What a check fetches, and that it runs a script: "shown below" for the one the card shows (the check as it will be stored); the
    /// old one of an update is not shown, so it is only named.
    /// </summary>
    private static string Fetches(JobCheck? check, bool below = true) => check is null ? "no check"
        : $"fetches {string.Join(", ", check.Fetch)}"
          + (check.Script is null ? "" : below ? ", then runs the script shown below on what they return" : ", then runs a script");

    /// <summary>The script, in full, as it is stored and run: the last thing on the card. Null for a check with none, or no check.</summary>
    private static string? Script(JobCheck? check) => check?.Script is { } script ? $"The check's script, in full:\n{script}" : null;

    private static string? SecretsLine(IReadOnlyList<string>? secrets) =>
        secrets is { Count: > 0 } ? $"Pre-authorized secrets: {string.Join(", ", secrets)}." : null;

    private static string? ArrivalLine(JobArrivalTrigger? arrival) => arrival is null ? null
        : $"Before each run it checks {DescribeArrivalOrNone(arrival)}.";

    private static string DescribeArrivalOrNone(JobArrivalTrigger? arrival) => arrival is null ? "no mail/calendar trigger"
        : $"{JobTimes.DescribeArrival(arrival)}";

    private static string Summary(string name, JobSchedule schedule, string zone, IReadOnlyList<DateTimeOffset> next, bool paused, long dailyTokens, JobArrivalTrigger? arrival = null, string? targetRoomName = null)
    {
        var when = paused ? "Paused: it runs again only once it's resumed."
            : next.Count == 0 ? "No run is left."
            : $"Next: {string.Join(", ", next.Select(n => When(n, zone)))}.";
        var budget = dailyTokens.ToString("N0", CultureInfo.InvariantCulture);
        var schedDesc = schedule.Cron is null && schedule.Once is null && arrival is not null
            ? $"{JobTimes.DescribeArrival(arrival)} · {zone}"
            : JobTimes.Describe(schedule, zone);
        var where = targetRoomName is null ? "Posts in Briefs & alerts." : $"Posts in shared room: {targetRoomName}.";
        return $"{name}: {schedDesc}. {when} {where} Up to {budget} tokens a day.";
    }
}
