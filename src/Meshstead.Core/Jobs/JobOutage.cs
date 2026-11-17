using Marten.Schema;

namespace Meshstead.Jobs;

/// <summary>
/// One person's jobs with one agent failing for a reason that is not the jobs' own (scheduling design §6): one notice when it opens, one
/// when a job that failed in it works again, however many of those jobs fail meanwhile, both in that agent's Briefs chat with the person.
/// Its id is <see cref="JobIds.OutageId"/> of the owner, the agent and the cause. It is open while <see cref="Since"/> is set, and counts
/// as closed once older than a day or so (JobFailures.OutageGoesStale); closing clears it and keeps the document, so the next outage writes
/// over the same row under its version. Optimistic: every write is version-checked (Program.cs), and the first open is an insert.
/// Stored shape: new with S1 Task 6 (no rows exist anywhere yet), so <see cref="Agent"/> needs no migration.
/// </summary>
public sealed class JobOutage
{
    public Guid Id { get; set; }
    public Guid Owner { get; set; }
    /// <summary>The <see cref="AgentId"/> whose jobs failed: its model, and its Briefs chat, where the outage's notices go.</summary>
    public string Agent { get; set; } = "";
    /// <summary>One of <see cref="JobOutageCauses"/>.</summary>
    public string Cause { get; set; } = "";
    /// <summary>When it opened; null while it is closed.</summary>
    public DateTimeOffset? Since { get; set; }
    /// <summary>The jobs that failed while it was open, each once.</summary>
    public List<Guid> Jobs { get; set; } = [];

    [Version]
    public Guid Version { get; set; }
}

/// <summary>
/// What an outage is of: <see cref="Model"/>, a job's turn failed, or its run was lost (or its check could not be run), for a reason that
/// is not the job's own; or <see cref="Source"/>, a site a job's check reads did not answer (Task 8b).
/// </summary>
public static class JobOutageCauses
{
    public const string Model = "model";

    /// <summary>A site a check fetches could not be reached or answered with a server error: <c>source:{host}</c>, one outage per host.</summary>
    public static string Source(string host) => $"{SourcePrefix}{host}";

    /// <summary>The host a <see cref="Source"/> cause names; the cause itself for any other.</summary>
    public static string HostOf(string cause) => cause.StartsWith(SourcePrefix, StringComparison.Ordinal) ? cause[SourcePrefix.Length..] : cause;

    private const string SourcePrefix = "source:";
}
