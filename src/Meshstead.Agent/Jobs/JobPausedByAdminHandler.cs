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
    /// The job (acting for its owner already, by the id the message holds: no owner check, <see cref="JobStore.LoadAsync"/>); then, only
    /// while the admin's pause still stands (<see cref="Stands"/>), the job's world with its Briefs chat locked
    /// (<see cref="JobScene.LoadAsync"/>); then, under that lock, whether this pause's notice is already stored. The notice is read after
    /// the lock, never before: the handler never writes the job, so no version check makes it idempotent, and two handlings of one message
    /// at once would otherwise both find no notice, queue on the lock, and post it twice (review 1, F1). With no Briefs chat yet there is
    /// no lock, and two writers of the new chat collide on its derived id and on the room's version, so one commits and the other retries
    /// and finds the notice (<see cref="Configure"/>).
    /// </summary>
    // Idiom deviation: the notice's id is derived from the message (JobIds.AdminPauseNoticeId), not carried by it, so [Entity] cannot name
    // it; it is a load by id, which ReadPathTests allows for a MessageRecord, made by hand so that it comes after the lock. The scene's own
    // deviations are in JobScene.LoadAsync.
    public static async Task<(Job?, MessageRecord?, JobScene?)> LoadAsync(JobPausedByAdmin paused, IDocumentSession session, CancellationToken ct)
    {
        var job = await JobStore.LoadAsync(session, paused.JobId, ct);
        var scene = Stands(paused, job) ? await JobScene.LoadAsync(session, job!, ct) : null;
        var notice = scene is null ? null : await session.LoadAsync<MessageRecord>(JobIds.AdminPauseNoticeId(paused.JobId, paused.At), ct);
        return (job, notice, scene);
    }

    /// <summary>
    /// Whether the admin's pause still stands: the job is there, paused, and paused by this admin. (Today only a paused job can name an
    /// admin in <see cref="Job.PausedBy"/>, since <see cref="JobChanges.Resume"/> clears it; the state is checked too, as the rule says,
    /// against a later writer that changes the state and leaves <see cref="Job.PausedBy"/>.)
    /// </summary>
    private static bool Stands(JobPausedByAdmin paused, Job? job) => job is { State: JobState.Paused } && job.PausedBy == paused.By;

    /// <summary>
    /// The owner is told only while the pause stands and this pause's notice is not stored yet (<see cref="JobFailures.Post"/> appends a
    /// notice each time it is called, so a second handling must not reach it). The notice was read under the chat's lock.
    /// </summary>
    public static HandlerContinuation Validate(JobPausedByAdmin paused, Job? job, MessageRecord? notice) =>
        Stands(paused, job) && notice is null ? HandlerContinuation.Continue : HandlerContinuation.Stop;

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
