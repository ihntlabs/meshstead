namespace Meshstead.Jobs;

/// <summary>
/// Tracks which completed scheduled job runs a person has read in their Jobs Inbox.
/// Stored separately from <see cref="Job"/> so marking runs read never contends on <see cref="Job.Version"/> with ticks or runs.
/// Keyed by the owner's <see cref="PersonId"/> (<see cref="Id"/>).
/// </summary>
public sealed class JobInboxState
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public DateTimeOffset? MarkAllReadBefore { get; set; }
    public HashSet<Guid> ReadRunIds { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Pure rules for deciding which job runs appear in the Jobs Inbox and whether each is unread.</summary>
public static class JobInbox
{
    public static bool IsActionable(JobRunRecord run) =>
        run.Outcome is JobOutcomes.Posted or JobOutcomes.Failed or JobOutcomes.OverBudget;

    public static bool IsUnread(JobRunRecord run, JobInboxState? state)
    {
        if (!IsActionable(run)) return false;
        if (state is null) return true;
        if (state.MarkAllReadBefore is { } cutoff && run.EndedAt <= cutoff) return false;
        return !state.ReadRunIds.Contains(run.RunId);
    }

    public static int CountUnread(IEnumerable<Job> jobs, JobInboxState? state) =>
        jobs.SelectMany(j => j.RecentRuns ?? []).Count(r => IsUnread(r, state));

    public static string? ExcerptOf(string? text, int maxLength = 320)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..(maxLength - 1)].TrimEnd() + "…";
    }
}
