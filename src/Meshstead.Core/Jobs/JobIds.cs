using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Jobs;

/// <summary>
/// The ids a run is made of, all derived (SHA-256, version 8, as <c>TurnIds.ForTrigger</c> derives a turn's) so that a redelivered or
/// retried step finds its own earlier work instead of doing it twice. Each kind has its own tag, so two ids made from one value differ.
/// </summary>
public static class JobIds
{
    /// <summary>A due run: one per job, due time and attempt. A one-shot's retry has a new attempt and so a new run, a new trigger and a new turn.</summary>
    public static Guid RunId(Job job, DateTimeOffset dueAt, int attempt) =>
        Derive($"job-run:{job.Id:N}:{dueAt.UtcTicks}:{attempt}");

    /// <summary>A run asked for by a person ("run now"), by when they asked.</summary>
    public static Guid ManualRunId(Job job, DateTimeOffset requestedAt) =>
        Derive($"job-run-manual:{job.Id:N}:{requestedAt.UtcTicks}");

    /// <summary>An arrival-triggered run, keyed by the job and its arrival dedup key.</summary>
    public static Guid ArrivalRunId(Job job, string arrivalKey) =>
        Derive($"job-run-arrival:{job.Id:N}:{arrivalKey}");

    /// <summary>
    /// The one job a reply may create with no card (friction slice 2, review 1 M4): derived from the turn, so a second no-card create in
    /// the same reply finds it and is carded, and two at once collide on the insert instead of both being stored.
    /// </summary>
    public static Guid NoCardJobId(Guid turn) => Derive($"job-no-card:{turn:N}");

    /// <summary>The message a run posts to start its turn.</summary>
    public static Guid TriggerId(Guid runId) => Derive($"job-trigger:{runId:N}");

    /// <summary>The "Briefs &amp; alerts" chat a run creates when its owner has none open.</summary>
    public static Guid BriefsThreadId(Guid runId) => Derive($"job-briefs:{runId:N}");

    /// <summary>The output post of a run of a job with no instruction: its check's output, posted as it is (Task 8b).</summary>
    public static Guid OutputId(Guid runId) => Derive($"job-output:{runId:N}");

    /// <summary>A person's outage with one agent, of one cause (<see cref="JobOutage"/>): one per owner, agent and cause.</summary>
    public static Guid OutageId(Guid owner, string agent, string cause) => Derive($"job-outage:{owner:N}:{agent}:{cause}");

    /// <summary>A notice a run posts about itself (<paramref name="kind"/> names which), so a retried write posts the same one.</summary>
    public static Guid NoticeId(Guid runId, string kind) => Derive($"job-notice:{runId:N}:{kind}");

    /// <summary>
    /// The notice an admin's pause of a job posts to its owner, by the job and when it was paused: a redelivered or retried message finds
    /// the notice it already posted, and a later pause posts its own.
    /// </summary>
    public static Guid AdminPauseNoticeId(Guid jobId, DateTimeOffset at) => Derive($"job-admin-pause:{jobId:N}:{at.UtcTicks}");

    private static Guid Derive(string name)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"meshstead:{name}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80); // version 8 (custom), RFC 9562
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // variant
        return new Guid(bytes);
    }
}
