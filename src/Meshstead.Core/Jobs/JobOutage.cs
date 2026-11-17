using Marten.Schema;

namespace Meshstead.Jobs;

/// <summary>
/// One person's jobs failing for a reason that is not the jobs' own (scheduling design §6): one notice when it opens, one when it
/// closes, however many of the person's jobs fail meanwhile. Its id is <see cref="JobIds.OutageId"/> of the owner and the cause, so
/// there is one per owner and cause. It is open while <see cref="Since"/> is set; closing clears it and keeps the document, so the
/// next outage writes over the same row under its version (two closes of one outage, or two opens of the next, cannot both win).
/// Optimistic: every write is version-checked (Program.cs), and the first open is an insert, which only one writer can make.
/// </summary>
public sealed class JobOutage
{
    public Guid Id { get; set; }
    public Guid Owner { get; set; }
    /// <summary>One of <see cref="JobOutageCauses"/>.</summary>
    public string Cause { get; set; } = "";
    /// <summary>When it opened; null while it is closed.</summary>
    public DateTimeOffset? Since { get; set; }
    /// <summary>The jobs that failed while it was open, each once.</summary>
    public List<Guid> Jobs { get; set; } = [];

    [Version]
    public Guid Version { get; set; }
}

/// <summary>What an outage is of. S1 has one: a job's turn failed, or its run was lost, for a reason that is not the job's own.</summary>
public static class JobOutageCauses
{
    public const string Model = "model";
}
