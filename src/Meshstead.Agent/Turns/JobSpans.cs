using System.Diagnostics;

namespace Meshstead.Turns;

/// <summary>
/// A turn that acts for a job is found in traces by the job's id, on its start, its steps and the grant of a
/// card it asked for. Only the id is put on a span (<see cref="Key"/>), as thread.id is.
/// </summary>
public static class JobSpans
{
    public const string Key = "job.id";

    /// <summary>Tags <paramref name="span"/> with the job <paramref name="ctx"/> acts for; does nothing for a person's turn.</summary>
    // Idiom deviation: these messages (RunTurn, DecideNext) and the grant's request carry the thread, not the job, so the
    // Audit policy (skill wolverine-observability-metrics-and-auditing, "Audited members") cannot reach the job: the job is
    // known only once the turn's record is read. WolverineFx 6.64's Audit frame tags WolverineTracing.MessageActivity(envelope)
    // (the span of the envelope's execution while it runs, else Activity.Current; see the generated CheckTurnHandler), and the
    // two handlers pass exactly that span here, so the tag lands where Audit's would even if a child activity were current.
    // The grant path has no envelope and passes Activity.Current, which there is the request's or the message's own span.
    public static void Tag(Activity? span, TurnContext ctx)
    {
        if (Initiators.JobOf(ctx.InitiatedBy) is { } job) span?.SetTag(Key, job);
    }
}
