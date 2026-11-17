using System.Diagnostics;

namespace Meshstead.Turns;

/// <summary>
/// A turn that acts for a job is found in traces by the job's id, on its start, its steps and the grant of a
/// card it asked for. Only the id is put on a span (<see cref="Key"/>), as thread.id is.
/// </summary>
public static class JobSpans
{
    public const string Key = "job.id";

    /// <summary>Tags the current span with the job <paramref name="ctx"/> acts for; does nothing for a person's turn.</summary>
    // Idiom deviation: these messages (RunTurn, DecideNext) and the grant's request carry the thread, not the job, so the
    // Audit policy (skill wolverine-observability-metrics-and-auditing, "Audited members") cannot reach the job: the job is
    // known only once the turn's record is read. The tag is set as Audit's generated frame sets one, on Activity.Current.
    public static void Tag(TurnContext ctx)
    {
        if (Initiators.JobOf(ctx.InitiatedBy) is { } job) Activity.Current?.SetTag(Key, job);
    }
}
