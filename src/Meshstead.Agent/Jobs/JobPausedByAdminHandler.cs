using JasperFx;
using Marten;
using Meshstead.Rooms;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Jobs;

/// <summary>
/// An admin paused a job of another person's (authority slice 1, Task 7; A-frame, skill wolverine-handlers-a-frame-architecture,
/// "Compound handler with validation (message handler)"): its owner is told in their Briefs &amp; alerts chat, through
/// <see cref="JobFailures.Post"/>, the one way a job posts a notice, so it goes only into the owner's own private room with the job's agent
/// and only when that room is one the job may post in (<see cref="JobRuns.WhyPause"/>). Told only while the pause still stands and only
/// once: a pause the owner already undid, or a message handled again, posts nothing. It never writes the job.
/// </summary>
public static class JobPausedByAdminHandler
{
    /// <summary>
    /// A lost race for the Briefs chat (the room's version taken, or the new chat inserted first, by a run or another notice that made the
    /// chat) is retried from the top: the retry finds the chat that won and posts into it, as a run's end does (skill
    /// wolverine-messaging-resiliency-policies, "Per-handler configuration via Configure(HandlerChain)"; critterstack-troubleshooting-concurrency,
    /// "Wolverine error policies for the family").
    /// </summary>
    public static void Configure(HandlerChain chain) =>
        chain.OnException<ConcurrencyException>().OrInner<ConcurrencyException>()
            .Or<DocumentAlreadyExistsException>().OrInner<DocumentAlreadyExistsException>()
            .RetryTimes(3);

    /// <summary>
    /// The job (acting for its owner already, by the id the message holds: no owner check, <see cref="JobStore.LoadAsync"/>) and the notice
    /// if it is already stored. Only for a notice that will be posted (<see cref="Tells"/>) is the job's world read and its Briefs chat
    /// locked (<see cref="JobScene.LoadAsync"/>).
    /// </summary>
    // Idiom deviation: the notice's id is derived from the message (JobIds.AdminPauseNoticeId), not carried by it, so [Entity] cannot name
    // it; it is a load by id, which ReadPathTests allows for a MessageRecord. The scene's own deviations are in JobScene.LoadAsync.
    public static async Task<(Job?, MessageRecord?, JobScene?)> LoadAsync(JobPausedByAdmin paused, IDocumentSession session, CancellationToken ct)
    {
        var job = await JobStore.LoadAsync(session, paused.JobId, ct);
        var notice = await session.LoadAsync<MessageRecord>(JobIds.AdminPauseNoticeId(paused.JobId, paused.At), ct);
        var scene = Tells(paused, job, notice) ? await JobScene.LoadAsync(session, job!, ct) : null;
        return (job, notice, scene);
    }

    /// <summary>
    /// Whether the owner is to be told: the job is there and still paused by this admin, and this pause's notice is not stored yet
    /// (<see cref="JobFailures.Post"/> appends a notice each time it is called, so a second handling must not reach it).
    /// </summary>
    public static bool Tells(JobPausedByAdmin paused, Job? job, MessageRecord? notice) =>
        job is { State: JobState.Paused } && job.PausedBy == paused.By && notice is null;

    public static HandlerContinuation Validate(JobPausedByAdmin paused, Job? job, MessageRecord? notice) =>
        Tells(paused, job, notice) ? HandlerContinuation.Continue : HandlerContinuation.Stop;

    /// <summary>The notice, worded by the kind of job, posted under the Briefs chat's lock in the handler's one commit.</summary>
    public static (IEnumerable<IMartenOp>, OutgoingMessages) Handle(JobPausedByAdmin paused, Job job, JobScene scene, TimeProvider clock) =>
        JobFailures.Post(job, scene.Owner, scene.Agent, scene.Room, scene.Briefs,
            [(JobIds.AdminPauseNoticeId(paused.JobId, paused.At), Notice(job))], [], clock.GetUtcNow());

    /// <summary>
    /// What the owner reads. A one-time job is not told it runs when resumed: once its time has passed while it is paused it cannot be
    /// resumed (<see cref="JobChanges.TimePassed"/>), so it says so, and that a new one can be made.
    /// </summary>
    internal static string Notice(Job job) => job.Schedule.Once is null
        ? $"An admin paused {job.Name}. It won't run until it's resumed, which can be done on the Jobs page."
        : $"An admin paused {job.Name}. It can be resumed on the Jobs page. If its time passes while it is paused, it won't run; a new one can be made instead.";
}
