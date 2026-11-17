using Meshstead.Jobs;
using Meshstead.Web.Jobs;

namespace Meshstead.Web.Admin;

/// <summary>
/// What an admin's job table says about a job's last run: how it ended (<paramref name="Outcome"/>, one of <see cref="JobOutcomes"/>),
/// when it ran and how late. Never the reason a run failed: that is a stored sentence that can name the job.
/// </summary>
public sealed record AdminJobLast(string Outcome, DateTimeOffset RanAt, int LateSeconds);

/// <summary>
/// One job as an admin's table shows it: its operating facts, and none of what the job is. <paramref name="Id"/> is the job's own id
/// (the owner's routes answer only the owner whatever id they are given), <paramref name="Owner"/> and <paramref name="OwnerName"/> whose
/// it is, <paramref name="Agent"/> the agent's id, <paramref name="State"/> <c>on</c>, <c>paused</c> or <c>done</c>,
/// <paramref name="Schedule"/> the schedule in words (the owner's page's own words) in <paramref name="TimeZone"/>. Never the job's name,
/// instruction, check, script or output, the reason it last failed or paused, or which chat it posts in.
/// </summary>
public sealed record AdminJobRow(Guid Id, Guid Owner, string OwnerName, string Agent, string State, bool Running, string Schedule, string TimeZone,
    DateTimeOffset? NextRunAt, AdminJobLast? Last, long TokensToday, bool CanPause);

/// <summary>The admin's job table, as a pure function of the org's jobs, their owners' names and the clock.</summary>
public static class AdminJobView
{
    /// <summary>For a person who is gone.</summary>
    public const string UnknownOwner = "Someone";

    /// <summary>
    /// The rows, most tokens today first, then by owner name (by character value, in code), then by id. Each is built by
    /// <see cref="Of(Job, string, DateTimeOffset)"/>.
    /// </summary>
    public static IReadOnlyList<AdminJobRow> Of(IReadOnlyList<Job> jobs, IReadOnlyDictionary<Guid, string> ownerNames, DateTimeOffset now) =>
        [.. jobs.Select(j => Of(j, ownerNames.GetValueOrDefault(j.Owner, UnknownOwner), now))
            .OrderByDescending(r => r.TokensToday).ThenBy(r => r.OwnerName, StringComparer.Ordinal).ThenBy(r => r.Id)];

    /// <summary>
    /// The row, built from the owner page's own row (<see cref="JobRowView.Of(Job, bool, DateTimeOffset)"/>), so the schedule in words, the
    /// state, "running", today's tokens and whether it can be paused come from the one place that computes them. It copies those and
    /// drops the name, the reason a job is paused, the resume and run flags, and the last run's reason.
    /// </summary>
    public static AdminJobRow Of(Job job, string ownerName, DateTimeOffset now)
    {
        // jobsPaused only feeds CanRunNow, which this row does not carry.
        var row = JobRowView.Of(job, jobsPaused: false, now);
        return new AdminJobRow(row.Id, job.Owner, ownerName, row.Agent, row.State, row.Running, row.Schedule, row.TimeZone, row.NextRunAt,
            row.Last is { } last ? new AdminJobLast(last.Outcome, last.RanAt, last.LateSeconds) : null, row.TokensToday, row.CanPause);
    }
}
