using System.Diagnostics;
using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;
using Wolverine.Util;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A job's run (scheduling S1, Task 4): the minute's tick, the claim, the run that posts its trigger in the owner's private room and
/// starts the owner's turn, the lease that keeps a run from sticking, and the run's end. Jobs are seeded straight into the store and
/// swept by invoking the tick under the host's clock (the schedule itself is paused in tests).
/// </summary>
[Collection("meshstead")]
public class JobRunTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly DateTimeOffset MondayAt8NewYork = JobTestData.MondayAt8NewYork;
    private static readonly DateTimeOffset NextMondayAt8NewYork = JobTestData.NextMondayAt8NewYork;

    private IDocumentStore Store => f.Host.DocumentStore();

    private void At(DateTimeOffset at) => f.ClockAt(at);
    private static Job Weekly(SkillWorld w, string name = "Weekly summary", string instruction = "Summarise the week.") =>
        JobTestData.Weekly(w, name, instruction);
    private Task InsertAsync(params Job[] jobs) => f.InsertJobsAsync(jobs);
    private Task<Job> JobAsync(Guid id) => f.JobAsync(id);

    private async Task<Room> RoomAsync(Guid id)
    {
        await using var q = Store.QuerySession();
        return (await q.LoadAsync<Room>(id)).ShouldNotBeNull();
    }

    private async Task ChangeRoomAsync(Guid id, Action<Room> change)
    {
        await using var session = Store.LightweightSession();
        var room = (await session.LoadAsync<Room>(id)).ShouldNotBeNull();
        change(room);
        session.Store(room);
        await session.SaveChangesAsync();
    }

    private async Task PauseJobsForEveryoneAsync(Guid org)
    {
        await using var session = Store.LightweightSession();
        var o = (await session.LoadAsync<Organization>(org)).ShouldNotBeNull();
        o.JobsPaused = true;
        session.Store(o);
        await session.SaveChangesAsync();
    }

    /// <summary>Every job-authored message stored anywhere: what a run posted, whichever chat it went to.</summary>
    private async Task<List<MessageRecord>> JobMessagesAsync()
    {
        await using var q = Store.QuerySession();
        return [.. await q.Query<MessageRecord>().Where(m => m.AuthorKind == AuthorKind.Job).ToListAsync()];
    }

    private Task<ITrackedSession> TickAsync(DateTimeOffset at, bool exceptionsExpected = false) => f.TickJobsAsync(at, exceptionsExpected);

    private async Task<ITrackedSession> SendAsync(object message, bool exceptionsExpected = false)
    {
        var tracking = f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout);
        if (exceptionsExpected) tracking = tracking.DoNotAssertOnExceptionsDetected();
        return await tracking.SendMessageAndWaitAsync(message);
    }

    private static void ShouldBeAround(DateTimeOffset? actual, DateTimeOffset expected) =>
        actual.ShouldNotBeNull().ShouldBeInRange(expected, expected + TimeSpan.FromSeconds(30));

    // ---------------------------------------------------------------- Runs

    [Fact]
    public async Task the_weekly_summary_runs_at_8_new_york_as_its_owner_alone_in_briefs_and_alerts()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        // The owner's private room holds someone else too, so "the owner alone" is the job's rule and not the room's size.
        await ChangeRoomAsync(w.PrivateA, r => r.People.Add(w.MemberB));
        var job = Weekly(w);
        await InsertAsync(job);
        f.Model.Script(new FakeStep("Here is your week.", InputTokens: 1200, OutputTokens: 300));

        // Control: a minute before 8:00 in New York nothing is due.
        var early = await TickAsync(MondayAt8NewYork.AddMinutes(-1));
        early.Sent.MessagesOf<ClaimJob>().ShouldBeEmpty();
        f.Model.Calls.ShouldBeEmpty();

        await TickAsync(MondayAt8NewYork.AddSeconds(20));

        var room = await RoomAsync(w.PrivateA);
        var briefs = room.BriefsThreadId.ShouldNotBeNull();
        await using (var q = Store.QuerySession())
        {
            var chat = (await q.LoadAsync<ConversationThread>(briefs)).ShouldNotBeNull();
            (chat.Title, chat.StartedBy, chat.RoomId).ShouldBe(("Briefs & alerts", (Guid?)w.MemberA, w.PrivateA));
        }
        var events = await f.ThreadEventsAsync(briefs);
        var trigger = events.OfType<MessagePosted>().Single(m => m.AuthorKind == AuthorKind.Job);
        (trigger.AuthorId, trigger.Text, trigger.Job).ShouldBe((job.Id.ToString(), "Summarise the week.", new JobPost(JobPart.Trigger, w.MemberA, "Weekly summary")));
        var started = events.OfType<TurnStarted>().ShouldHaveSingleItem();
        started.Speaker.ShouldBe(w.MemberA);
        started.Audience.ShouldBe([w.MemberA]);
        started.InitiatedBy.ShouldBe([new Initiator(InitiatorKind.Job, job.Id.ToString())]);
        f.Model.Calls.ShouldHaveSingleItem().TailText().ShouldContain("You are talking with Member A.");
        var reply = events.OfType<MessagePosted>().Single(m => m.AuthorKind == AuthorKind.Agent);
        reply.Text.ShouldBe("Here is your week.");

        var after = await JobAsync(job.Id);
        after.Run.ShouldBeNull();
        after.State.ShouldBe(JobState.On);
        after.NextRunAt.ShouldBe(NextMondayAt8NewYork);
        after.Last.ShouldNotBeNull();
        (after.Last.DueAt, after.Last.Outcome, after.Last.MessageId, after.Last.Error).ShouldBe((MondayAt8NewYork, "posted", (Guid?)reply.MessageId, (string?)null));
        ShouldBeAround(after.Last.RanAt, MondayAt8NewYork.AddSeconds(20));
        (after.TokensToday, after.TokensDay).ShouldBe((1500L, (DateOnly?)new DateOnly(2030, 11, 25)));
        // Nothing was posted anywhere else.
        (await JobMessagesAsync()).ShouldHaveSingleItem().ThreadId.ShouldBe(briefs);
    }

    [Fact]
    public async Task a_one_shot_runs_once_and_is_done()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        // 7:00 on 24 November 2030 in New York.
        var at = new DateTimeOffset(2030, 11, 24, 12, 0, 0, TimeSpan.Zero);
        var job = Weekly(w, "Defrost", "Remind me to defrost the ham.");
        job.Schedule = new JobSchedule(null, at);
        job.NextRunAt = at;
        await InsertAsync(job);
        f.Model.Reply = _ => "Time to defrost the ham.";

        await TickAsync(at.AddSeconds(10));
        var done = await JobAsync(job.Id);
        done.State.ShouldBe(JobState.Done);
        ShouldBeAround(done.DoneAt, at.AddSeconds(10));
        done.NextRunAt.ShouldBeNull();
        done.Run.ShouldBeNull();
        done.Last.ShouldNotBeNull().Outcome.ShouldBe("posted");

        // Later ticks find nothing to do.
        var later = await TickAsync(at.AddMinutes(30));
        later.Sent.MessagesOf<ClaimJob>().ShouldBeEmpty();
        f.Model.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task down_from_750_to_940_it_runs_once_at_941()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        // Every ten minutes; the app was last up at 7:50 in New York, when the next run was 8:00 (13:00 UTC).
        var job = Weekly(w, "Price check", "Tell me what changed.");
        job.Schedule = new JobSchedule("*/10 * * * *", null);
        job.NextRunAt = MondayAt8NewYork;
        await InsertAsync(job);

        // Back at 9:41: the missed runs run once, and the next is 9:50, not one of the missed ones.
        await TickAsync(MondayAt8NewYork.AddMinutes(101));
        var after = await JobAsync(job.Id);
        after.Last.ShouldNotBeNull();
        (after.Last.DueAt, after.Last.Outcome).ShouldBe((MondayAt8NewYork, "posted"));
        ShouldBeAround(after.Last.RanAt, MondayAt8NewYork.AddMinutes(101)); // "ran 1 h 41 min late"
        after.NextRunAt.ShouldBe(new DateTimeOffset(2030, 11, 25, 14, 50, 0, TimeSpan.Zero));

        var next = await TickAsync(MondayAt8NewYork.AddMinutes(102));
        next.Sent.MessagesOf<ClaimJob>().ShouldBeEmpty();
        f.Model.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_silent_run_posts_nothing_and_ends_as_nothing_new()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var job = Weekly(w);
        await InsertAsync(job);
        f.Model.Reply = _ => "[SILENT]";

        await TickAsync(MondayAt8NewYork.AddSeconds(5));

        var after = await JobAsync(job.Id);
        after.Last.ShouldNotBeNull();
        (after.Last.Outcome, after.Last.MessageId, after.Last.Error).ShouldBe(("nothing-new", (Guid?)null, (string?)null));
        var briefs = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        (await f.AgentMessagesAsync(briefs)).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_failed_run_ends_as_failed_and_runs_again_at_its_next_time()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var job = Weekly(w);
        await InsertAsync(job);
        f.Model.Script(new FakeStep(Throw: new InvalidOperationException("the model is down")));

        await TickAsync(MondayAt8NewYork.AddSeconds(5));

        var after = await JobAsync(job.Id);
        after.Last.ShouldNotBeNull();
        (after.Last.Outcome, after.Last.Error).ShouldBe(("failed", (string?)"The run didn't finish. The job runs again at its next time."));
        (after.State, after.Run, after.NextRunAt).ShouldBe((JobState.On, (JobRun?)null, (DateTimeOffset?)NextMondayAt8NewYork));
    }

    /// <summary>A failed one-shot is not done: it goes on its ladder (Task 6), tried again five minutes later as a new run.</summary>
    [Fact]
    public async Task a_failed_one_shot_is_tried_again_in_five_minutes()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var once = Weekly(w, "Defrost", "Remind me to defrost the ham.");
        once.Schedule = new JobSchedule(null, MondayAt8NewYork);
        await InsertAsync(once);
        f.Model.Script(new FakeStep(Throw: new InvalidOperationException("the model is down")));

        await TickAsync(MondayAt8NewYork.AddSeconds(5));

        var after = await JobAsync(once.Id);
        (after.State, after.Run, after.Attempt).ShouldBe((JobState.On, (JobRun?)null, 1));
        ShouldBeAround(after.NextRunAt, MondayAt8NewYork.AddSeconds(5).AddMinutes(5));
        after.Last.ShouldNotBeNull();
        (after.Last.Outcome, after.Last.Error).ShouldBe(("failed", (string?)"The run didn't finish. It will be tried again in 5 minutes."));
    }

    [Fact]
    public async Task a_run_jobs_span_carries_the_job_id()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var job = Weekly(w);
        await InsertAsync(job);

        using var recording = f.Spans.Record();
        await TickAsync(MondayAt8NewYork.AddSeconds(5));

        var run = typeof(RunJob).ToMessageTypeName();
        await recording.UntilAsync(
            s => s.Any(span => span.GetTagItem("messaging.message_type") as string == run && span.GetTagItem("job.id") is Guid id && id == job.Id),
            "the run's span, tagged with the job");
    }

    // ---------------------------------------------------------------- Exactly once

    [Fact]
    public async Task a_doubled_claim_sends_one_run_job()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var job = Weekly(w);
        await InsertAsync(job);
        At(MondayAt8NewYork.AddSeconds(5));
        // The first claim's commit waits until the second has loaded the job and reached its own commit.
        f.JobSaveGate.Arm();

        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async bus =>
            {
                await bus.SendAsync(new ClaimJob(job.Id));
                await bus.SendAsync(new ClaimJob(job.Id));
            }));

        f.JobSaveGate.Held.ShouldBe(2, "both claims loaded the job and reached their commit");
        tracked.Sent.MessagesOf<RunJob>().ShouldHaveSingleItem();
        // The loser's version check failed, and its envelope was dropped (the claim's only error rule): not dead-lettered.
        tracked.Discarded.MessagesOf<ClaimJob>().ShouldHaveSingleItem().JobId.ShouldBe(job.Id);
        tracked.MovedToErrorQueue.Envelopes().ShouldBeEmpty();
        f.Model.Calls.Count.ShouldBe(1);
        (await JobAsync(job.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("posted");
    }

    [Fact]
    public async Task a_stale_job_stored_through_a_returned_update_conflicts()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var job = Weekly(w);
        await InsertAsync(job);
        At(MondayAt8NewYork.AddSeconds(5));

        // A person pauses the job; that save is held until the claim, which loaded the job before it, reaches its own commit.
        f.JobSaveGate.Arm();
        await using var person = Store.LightweightSession();
        var mine = (await person.LoadAsync<Job>(job.Id)).ShouldNotBeNull();
        JobChanges.Pause(mine, w.MemberA, "On holiday.").Refusal.ShouldBeNull();
        person.Store(mine);
        var pausing = person.SaveChangesAsync();
        await f.JobSaveGate.FirstHeld;

        var tracked = await SendAsync(new ClaimJob(job.Id), exceptionsExpected: true);
        await pausing;

        tracked.Discarded.MessagesOf<ClaimJob>().ShouldHaveSingleItem().JobId.ShouldBe(job.Id);
        tracked.Sent.MessagesOf<RunJob>().ShouldBeEmpty();
        var after = await JobAsync(job.Id);
        (after.State, after.PausedWhy, after.Run).ShouldBe((JobState.Paused, (string?)"On holiday.", (JobRun?)null));
        f.Model.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_redelivered_run_job_finds_its_trigger_and_starts_no_second_turn()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: ["danger_tool"]);
        var job = Weekly(w);
        await InsertAsync(job);
        // The turn asks for a card, so the run stays under way with its turn.
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));
        await TickAsync(MondayAt8NewYork.AddSeconds(5));
        var running = await JobAsync(job.Id);
        var run = running.Run.ShouldNotBeNull();
        run.TurnId.ShouldNotBeNull();

        await SendAsync(new RunJob(job.Id, run.RunId));

        var briefs = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        var events = await f.ThreadEventsAsync(briefs);
        events.OfType<MessagePosted>().Count(m => m.AuthorKind == AuthorKind.Job).ShouldBe(1);
        events.OfType<TurnQueued>().ShouldHaveSingleItem();
        events.OfType<TurnStarted>().ShouldHaveSingleItem();
        (await JobAsync(job.Id)).Version.ShouldBe(running.Version, "the redelivery wrote nothing");
        f.Model.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_stale_run_job_changes_nothing()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var claimed = Weekly(w);
        claimed.Run = new JobRun(Guid.NewGuid(), MondayAt8NewYork, MondayAt8NewYork, null, null);
        var idle = Weekly(w, "Idle");
        await InsertAsync(claimed, idle);
        At(MondayAt8NewYork.AddSeconds(5));
        var before = (await JobAsync(claimed.Id)).Version;

        // A run that is not the job's current one, and a run of a job with none under way.
        await SendAsync(new RunJob(claimed.Id, Guid.NewGuid()));
        await SendAsync(new RunJob(idle.Id, Guid.NewGuid()));

        (await JobAsync(claimed.Id)).Version.ShouldBe(before);
        (await JobAsync(idle.Id)).Run.ShouldBeNull();
        (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldBeNull();
        (await JobMessagesAsync()).ShouldBeEmpty();
        f.Model.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_job_run_ended_for_an_old_turn_is_ignored()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var job = Weekly(w);
        var current = Guid.NewGuid();
        job.Run = new JobRun(Guid.NewGuid(), MondayAt8NewYork, MondayAt8NewYork, current, null);
        await InsertAsync(job);
        At(MondayAt8NewYork.AddMinutes(1));

        await SendAsync(new JobRunEnded(job.Id, Guid.NewGuid(), JobEndings.Completed));
        var ignored = await JobAsync(job.Id);
        ignored.Run.ShouldNotBeNull().TurnId.ShouldBe(current);
        ignored.Last.ShouldBeNull();

        // Control: the current turn's end closes the run.
        await SendAsync(new JobRunEnded(job.Id, current, JobEndings.Completed));
        var ended = await JobAsync(job.Id);
        ended.Run.ShouldBeNull();
        ended.Last.ShouldNotBeNull().Outcome.ShouldBe("posted");
    }

    // ---------------------------------------------------------------- Lease

    [Fact]
    public async Task a_lost_run_job_is_shown_as_failed_within_the_lease()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        // Claimed at 8:00, and its RunJob never arrived.
        var weekly = Weekly(w);
        weekly.Run = new JobRun(Guid.NewGuid(), MondayAt8NewYork, MondayAt8NewYork, null, null);
        weekly.NextRunAt = NextMondayAt8NewYork;
        var once = Weekly(w, "Defrost", "Remind me to defrost the ham.");
        once.Schedule = new JobSchedule(null, MondayAt8NewYork);
        once.Run = new JobRun(Guid.NewGuid(), MondayAt8NewYork, MondayAt8NewYork, null, null);
        once.NextRunAt = null;
        await InsertAsync(weekly, once);

        // Control: inside the lease nothing is taken back.
        var inside = await TickAsync(MondayAt8NewYork.AddMinutes(14));
        inside.Sent.MessagesOf<ClaimJob>().ShouldBeEmpty();
        (await JobAsync(weekly.Id)).Run.ShouldNotBeNull();

        await TickAsync(MondayAt8NewYork.AddMinutes(15).AddSeconds(5));

        var w1 = await JobAsync(weekly.Id);
        w1.Run.ShouldBeNull();
        w1.Last.ShouldNotBeNull();
        (w1.Last.DueAt, w1.Last.Outcome, w1.Last.Error).ShouldBe((MondayAt8NewYork, "failed", (string?)"The run didn't start. The job runs again at its next time."));
        (w1.State, w1.NextRunAt).ShouldBe((JobState.On, (DateTimeOffset?)NextMondayAt8NewYork));
        // A one-shot goes on its ladder (Task 6): tried again five minutes later.
        var o1 = await JobAsync(once.Id);
        (o1.State, o1.Run, o1.Attempt).ShouldBe((JobState.On, (JobRun?)null, 1));
        ShouldBeAround(o1.NextRunAt, MondayAt8NewYork.AddMinutes(20).AddSeconds(5));
        o1.Last.ShouldNotBeNull().Error.ShouldBe("The run didn't start. It will be tried again in 5 minutes.");
        f.Model.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_job_turn_waiting_for_approval_keeps_its_run_and_raises_no_second_card()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: ["danger_tool"]);
        var job = Weekly(w);
        await InsertAsync(job);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]), new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));
        await TickAsync(MondayAt8NewYork.AddSeconds(5));
        var run = (await JobAsync(job.Id)).Run.ShouldNotBeNull();
        var briefs = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        (await f.ThreadEventsAsync(briefs)).OfType<ApprovalRequested>().ShouldHaveSingleItem();

        // The owner is away past the lease: the lease moves on, and the turn keeps waiting for its one card.
        var later = MondayAt8NewYork.AddMinutes(16);
        var tick = await TickAsync(later);
        tick.Sent.MessagesOf<ClaimJob>().ShouldHaveSingleItem();
        tick.Sent.MessagesOf<RunJob>().ShouldBeEmpty();

        var after = await JobAsync(job.Id);
        var kept = after.Run.ShouldNotBeNull();
        (kept.RunId, kept.TurnId, kept.DueAt).ShouldBe((run.RunId, run.TurnId, run.DueAt));
        ShouldBeAround(kept.ClaimedAt, later);
        after.Last.ShouldBeNull();
        (await f.ThreadEventsAsync(briefs)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        f.Model.Calls.Count.ShouldBe(1);
    }

    /// <summary>
    /// The owner's own turn holds the Briefs chat (its model call has not answered), so the job's turn waits behind it, not yet in the
    /// chat's waiting line (its start is queued behind that turn's step). Past the lease the run is kept for it, and it then runs.
    /// </summary>
    [Fact]
    public async Task a_job_turn_queued_behind_a_running_turn_keeps_its_run()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var briefs = await OpenBriefsChatAsync(w);
        var job = Weekly(w);
        await InsertAsync(job);
        At(MondayAt8NewYork);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.HoldCall(1, reached, release);
        f.Model.Reply = n => n == 1 ? "Yes, here." : "Here is your week.";
        try
        {
            await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Post.Json(new { text = "Are you there?" }).ToUrl($"/api/threads/{briefs}/messages"); s.StatusCodeShouldBe(202); });
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

            // The tick runs the job: its trigger is posted, and its turn queues behind the owner's.
            await using (var scope = f.Host.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync(new JobsTick(f.Clock.GetUtcNow()));
            var run = (await JobWhenAsync(job.Id, j => j.Run?.TurnId is not null)).Run!;
            await using (var q = Store.QuerySession())
            {
                var chat = (await q.LoadAsync<ConversationThread>(briefs)).ShouldNotBeNull();
                chat.ActiveTurn.ShouldNotBeNull().ShouldNotBe(run.TurnId!.Value, "precondition: the owner's turn holds the chat");
                chat.Waiting.ShouldNotContain(t => t.TurnId == run.TurnId, "precondition: the job's start has not been handled yet");
                (await q.LoadAsync<TurnRecord>(run.TurnId!.Value)).ShouldNotBeNull().Status.ShouldBe(TurnStatus.Queued);
            }

            var later = MondayAt8NewYork.AddMinutes(16);
            var tick = await TickAsync(later);
            tick.Sent.MessagesOf<RunJob>().ShouldBeEmpty();
            var kept = await JobAsync(job.Id);
            (kept.Run.ShouldNotBeNull().RunId, kept.Run.TurnId).ShouldBe((run.RunId, run.TurnId));
            ShouldBeAround(kept.Run.ClaimedAt, later);
            kept.Last.ShouldBeNull();
        }
        finally
        {
            release.TrySetResult();
        }

        // The owner's turn answers, and the job's turn runs after it.
        var ended = await JobWhenAsync(job.Id, j => j.Last is not null);
        (ended.Last!.DueAt, ended.Last.Outcome, ended.Run).ShouldBe((MondayAt8NewYork, "posted", (JobRun?)null));
    }

    /// <summary>
    /// The job's turn is in the chat's waiting line with nothing holding the chat: the turn ahead has just ended, and its hand-on (or
    /// the waiting turn's own backstop) will start it. Seeded, because that moment cannot be held in a running host.
    /// </summary>
    [Fact]
    public async Task a_job_turn_in_the_chats_waiting_line_keeps_its_run()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA, "Briefs & alerts");
        var job = Weekly(w);
        var trigger = Guid.NewGuid();
        var turn = TurnIds.ForTrigger(trigger, SkillWorld.Agent).Value;
        job.Run = new JobRun(Guid.NewGuid(), MondayAt8NewYork, MondayAt8NewYork, turn, null);
        await InsertAsync(job);
        await using (var session = Store.LightweightSession())
        {
            session.Events.Append(thread,
                new MessagePosted(trigger, thread, w.PrivateA, w.Org, AuthorKind.Job, job.Id.ToString(), "Summarise the week.", $"room:{w.PrivateA}",
                    [], [], MondayAt8NewYork, null, Job: new JobPost(JobPart.Trigger, w.MemberA, job.Name)),
                new TurnQueued(turn, SkillWorld.Agent, trigger, TurnMode.Required),
                new TurnWaiting(turn, trigger, SkillWorld.Agent, TurnMode.Required, false, MondayAt8NewYork));
            await session.SaveChangesAsync();
        }
        await using (var q = Store.QuerySession())
        {
            var chat = (await q.LoadAsync<ConversationThread>(thread)).ShouldNotBeNull();
            chat.ActiveTurn.ShouldBeNull("precondition: nothing holds the chat");
            chat.Waiting.ShouldContain(t => t.TurnId == turn);
        }

        var later = MondayAt8NewYork.AddMinutes(16);
        await TickAsync(later);

        var after = await JobAsync(job.Id);
        after.Run.ShouldNotBeNull().TurnId.ShouldBe(turn);
        ShouldBeAround(after.Run.ClaimedAt, later);
        after.Last.ShouldBeNull();
    }

    // ---------------------------------------------------------------- The bound on a held run
    // Decided (default; Jeff can override): a run older than the longest a card can wait (the approval lifetime) plus two leases is
    // closed whatever its turn is doing, so a card's own expiry always comes first and nothing else holds a run for good.

    /// <summary>
    /// Test-only: what a run's turn left in the Briefs chat, its job claimed at 8:00 with that turn: the trigger, the queued turn, and
    /// <paramref name="then"/> (made from the turn's id and the trigger's). Returns the chat, the turn and the job.
    /// </summary>
    private async Task<(Guid Chat, Guid Turn, Job Job)> SeedJobTurnAsync(SkillWorld w, params Func<Guid, Guid, object>[] then)
    {
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA, "Briefs & alerts");
        var job = Weekly(w);
        var trigger = Guid.NewGuid();
        var turn = TurnIds.ForTrigger(trigger, SkillWorld.Agent).Value;
        job.Run = new JobRun(Guid.NewGuid(), MondayAt8NewYork, MondayAt8NewYork, turn, null);
        job.NextRunAt = NextMondayAt8NewYork;
        await InsertAsync(job);
        await using var session = Store.LightweightSession();
        List<object> events =
        [
            new MessagePosted(trigger, thread, w.PrivateA, w.Org, AuthorKind.Job, job.Id.ToString(), "Summarise the week.", $"room:{w.PrivateA}",
                [], [], MondayAt8NewYork, null, Job: new JobPost(JobPart.Trigger, w.MemberA, job.Name)),
            new TurnQueued(turn, SkillWorld.Agent, trigger, TurnMode.Required),
        ];
        events.AddRange(then.Select(make => make(turn, trigger)));
        session.Events.Append(thread, [.. events]);
        await session.SaveChangesAsync();
        return (thread, turn, job);
    }

    [Fact]
    public async Task a_started_job_turn_with_no_runner_does_not_hold_its_run_past_the_bound()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        // The turn started, and then its runner and its watchdog were both lost.
        var (_, turn, job) = await SeedJobTurnAsync(w, (t, trigger) => new TurnStarted(t, w.MemberA, SkillWorld.Agent, trigger, At: MondayAt8NewYork,
            Audience: [w.MemberA], InitiatedBy: [new Initiator(InitiatorKind.Job, Guid.Empty.ToString())]));

        // Control: inside the bound, a started turn keeps its run.
        await TickAsync(MondayAt8NewYork.AddMinutes(16));
        (await JobAsync(job.Id)).Run.ShouldNotBeNull().TurnId.ShouldBe(turn);

        await TickAsync(MondayAt8NewYork.AddDays(2));

        var closed = await JobAsync(job.Id);
        closed.Run.ShouldBeNull();
        closed.Last.ShouldNotBeNull();
        (closed.Last.DueAt, closed.Last.Outcome, closed.Last.Error).ShouldBe(
            (MondayAt8NewYork, "failed", (string?)"The run didn't finish. The job runs again at its next time."));
        (closed.State, closed.NextRunAt).ShouldBe((JobState.On, (DateTimeOffset?)NextMondayAt8NewYork));
    }

    [Fact]
    public async Task a_waiting_job_turn_nobody_starts_does_not_hold_its_run_past_the_bound()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        // First in the waiting line of a free chat, and its backstop retry was lost: it never started.
        var (_, _, job) = await SeedJobTurnAsync(w, (t, trigger) => new TurnWaiting(t, trigger, SkillWorld.Agent, TurnMode.Required, false, MondayAt8NewYork));

        await TickAsync(MondayAt8NewYork.AddDays(2));

        var closed = await JobAsync(job.Id);
        closed.Run.ShouldBeNull();
        (closed.Last.ShouldNotBeNull().Outcome, closed.Last.Error).ShouldBe(("failed", (string?)"The run didn't start. The job runs again at its next time."));
    }

    /// <summary>
    /// A job's turn parked on a real card keeps its run while the card can still be answered (a card waits up to a day), and is closed
    /// by the bound once past it: the card's own expiry comes first.
    /// </summary>
    [Fact]
    public async Task a_parked_job_turn_keeps_its_run_while_its_card_can_be_answered_and_not_past_the_bound()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: ["danger_tool"]);
        var job = Weekly(w);
        await InsertAsync(job);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));
        await TickAsync(MondayAt8NewYork.AddSeconds(5));
        var briefs = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        (await f.ThreadEventsAsync(briefs)).OfType<TurnParked>().ShouldHaveSingleItem();

        // 23 hours on, the card can still be answered: the run is kept.
        await TickAsync(MondayAt8NewYork.AddHours(23));
        var kept = await JobAsync(job.Id);
        kept.Run.ShouldNotBeNull();
        ShouldBeAround(kept.Run.ClaimedAt, MondayAt8NewYork.AddHours(23));
        kept.Last.ShouldBeNull();

        // 25 hours on, past a card's day and two leases: closed.
        await TickAsync(MondayAt8NewYork.AddHours(25));
        var closed = await JobAsync(job.Id);
        closed.Run.ShouldBeNull();
        (closed.Last.ShouldNotBeNull().Outcome, closed.Last.Error).ShouldBe(("failed", (string?)"The run didn't finish. The job runs again at its next time."));
        f.Model.Calls.Count.ShouldBe(1);
    }

    /// <summary>
    /// A frequent job claimed two days late (the app was down) keeps its old due time; its turn asks for a card. The bound counts from
    /// the claim, not the due time: the run is kept while its card can be answered, no second turn starts beside it, and the bound
    /// still ends it a day after the claim.
    /// </summary>
    [Fact]
    public async Task a_run_claimed_late_is_bounded_from_its_claim_and_never_runs_twice()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: ["danger_tool"]);
        var job = Weekly(w, "Price check", "Tell me what changed.");
        job.Schedule = new JobSchedule("*/10 * * * *", null);
        job.NextRunAt = MondayAt8NewYork.AddDays(-2);
        await InsertAsync(job);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]), new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));

        await TickAsync(MondayAt8NewYork);
        var claimed = (await JobAsync(job.Id)).Run.ShouldNotBeNull();
        claimed.DueAt.ShouldBe(MondayAt8NewYork.AddDays(-2), "precondition: claimed late, due two days ago");
        ShouldBeAround(claimed.ClaimedFirstAt, MondayAt8NewYork);

        await TickAsync(MondayAt8NewYork.AddMinutes(16));
        var kept = await JobAsync(job.Id);
        (kept.Run is null, kept.Last).ShouldBe((false, (JobLast?)null));
        var next = await TickAsync(MondayAt8NewYork.AddMinutes(17));
        next.Sent.MessagesOf<RunJob>().ShouldBeEmpty();
        // A second lease later, and the minute after: each renewal keeps the run's first claim, so the run is still young.
        await TickAsync(MondayAt8NewYork.AddMinutes(32));
        await TickAsync(MondayAt8NewYork.AddMinutes(33));
        var briefs = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        (f.Model.Calls.Count, (await f.ThreadEventsAsync(briefs)).OfType<ApprovalRequested>().Count()).ShouldBe((1, 1));
        var renewed = (await JobAsync(job.Id)).Run.ShouldNotBeNull();
        (renewed.RunId, renewed.ClaimedFirstAt).ShouldBe((claimed.RunId, claimed.ClaimedFirstAt), "every renewal keeps the first claim");
        ShouldBeAround(renewed.ClaimedAt, MondayAt8NewYork.AddMinutes(32));

        // A day and two leases after the claim, the bound still ends it.
        await TickAsync(MondayAt8NewYork.AddHours(25));
        var closed = await JobAsync(job.Id);
        closed.Run.ShouldBeNull();
        closed.Last.ShouldNotBeNull().Error.ShouldBe("The run didn't finish. The job runs again at its next time.");
    }

    /// <summary>
    /// A run given back while jobs were paused for everyone for two days is claimed again, late, with its old due time: the bound counts
    /// from that new claim, so the old claim's age never carries over.
    /// </summary>
    [Fact]
    public async Task a_run_given_back_after_a_long_pause_is_bounded_from_its_new_claim()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: ["danger_tool"]);
        var job = Weekly(w);
        await InsertAsync(job);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));
        await PauseJobsForEveryoneAsync(w.Org);
        At(MondayAt8NewYork.AddSeconds(5));
        await SendAsync(new ClaimJob(job.Id));
        (await JobAsync(job.Id)).Run.ShouldBeNull("precondition: the run gave the job back");

        await using (var session = Store.LightweightSession())
        {
            var o = (await session.LoadAsync<Organization>(w.Org)).ShouldNotBeNull();
            o.JobsPaused = false;
            session.Store(o);
            await session.SaveChangesAsync();
        }
        var back = MondayAt8NewYork.AddDays(2);
        await TickAsync(back);
        var again = (await JobAsync(job.Id)).Run.ShouldNotBeNull();
        again.DueAt.ShouldBe(MondayAt8NewYork);
        // The new claim's own time: the give-back let go of the old run, so its age does not carry over.
        ShouldBeAround(again.ClaimedFirstAt, back);

        await TickAsync(back.AddMinutes(16));
        var kept = await JobAsync(job.Id);
        (kept.Run is null, kept.Last).ShouldBe((false, (JobLast?)null));
        f.Model.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_queued_job_turn_in_a_closed_chat_does_not_hold_its_run()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        // The job's turn was in the waiting line when the chat was deleted (closed, not yet erased).
        var (_, _, job) = await SeedJobTurnAsync(w,
            (t, trigger) => new TurnWaiting(t, trigger, SkillWorld.Agent, TurnMode.Required, false, MondayAt8NewYork),
            (_, _) => new ThreadClosed(w.MemberA, MondayAt8NewYork.AddMinutes(1)));

        await TickAsync(MondayAt8NewYork.AddMinutes(16));

        var closed = await JobAsync(job.Id);
        closed.Run.ShouldBeNull();
        (closed.Last.ShouldNotBeNull().Outcome, closed.Last.Error).ShouldBe(("failed", (string?)"The run didn't start. The job runs again at its next time."));
    }

    [Fact]
    public async Task a_run_that_fails_after_its_job_was_paused_does_not_promise_a_next_run()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var job = Weekly(w);
        var turn = Guid.NewGuid();
        job.Run = new JobRun(Guid.NewGuid(), MondayAt8NewYork, MondayAt8NewYork, turn, null);
        JobChanges.Pause(job, w.MemberA, "On holiday.").Refusal.ShouldBeNull();
        await InsertAsync(job);
        At(MondayAt8NewYork.AddMinutes(1));

        await SendAsync(new JobRunEnded(job.Id, turn, JobEndings.Failed));

        var after = await JobAsync(job.Id);
        (after.State, after.Run).ShouldBe((JobState.Paused, (JobRun?)null));
        (after.Last.ShouldNotBeNull().Outcome, after.Last.Error).ShouldBe(("failed", (string?)"The run didn't finish. The job is paused. It runs again once it is resumed."));
    }

    /// <summary>
    /// A claim the tick sent just before an admin paused jobs for everyone: its run gives the job back, so nothing runs while the switch
    /// is on, the last run is unchanged, and once the switch is off the missed run runs once, late. A one-time reminder is delivered, not
    /// lost. Decided (default; Jeff can override).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_run_claimed_as_jobs_were_paused_gives_the_job_back_and_runs_once_after(bool once)
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var job = once ? Weekly(w, "Defrost", "Remind me to defrost the ham.") : Weekly(w);
        if (once) job.Schedule = new JobSchedule(null, MondayAt8NewYork);
        await InsertAsync(job);
        await PauseJobsForEveryoneAsync(w.Org);
        At(MondayAt8NewYork.AddSeconds(5));

        // The claim was already sent when the switch went on.
        var claimed = await SendAsync(new ClaimJob(job.Id));
        claimed.Sent.MessagesOf<RunJob>().ShouldHaveSingleItem();
        var given = await JobAsync(job.Id);
        (given.State, given.Run, given.NextRunAt, given.Last).ShouldBe((JobState.On, (JobRun?)null, (DateTimeOffset?)MondayAt8NewYork, (JobLast?)null));

        // While the switch is on, nothing runs.
        (await TickAsync(MondayAt8NewYork.AddMinutes(30))).Sent.MessagesOf<ClaimJob>().ShouldBeEmpty();
        (await JobMessagesAsync()).ShouldBeEmpty();
        f.Model.Calls.ShouldBeEmpty();

        await using (var session = Store.LightweightSession())
        {
            var o = (await session.LoadAsync<Organization>(w.Org)).ShouldNotBeNull();
            o.JobsPaused = false;
            session.Store(o);
            await session.SaveChangesAsync();
        }
        await TickAsync(MondayAt8NewYork.AddMinutes(31));

        var ran = await JobAsync(job.Id);
        (ran.Last.ShouldNotBeNull().DueAt, ran.Last.Outcome).ShouldBe((MondayAt8NewYork, "posted"));
        (ran.State, ran.NextRunAt).ShouldBe(once ? (JobState.Done, (DateTimeOffset?)null) : (JobState.On, NextMondayAt8NewYork));
        f.Model.Calls.Count.ShouldBe(1);
        (await JobMessagesAsync()).ShouldHaveSingleItem();
    }

    /// <summary>
    /// Between the run's commit and its turn's start, the room is archived (and later restored), the owner leaves the private room, or
    /// the agent is deleted: the turn's start is skipped and it never runs. The lease closes the run, and the job runs at its next
    /// time. Nothing holds the run lease after lease. When the lease closes it, an owner who is still out of the room or an agent still
    /// gone is the job's own fault (Task 6): the sentence says so, and that the job is paused at its next time if it is still so. The
    /// restored room is not.
    /// </summary>
    [Theory]
    [InlineData("archived", "The run didn't start. The job runs again at its next time.")]
    [InlineData("owner-left", "The run didn't start. The person it runs for is no longer in its private chat with the agent. If that is still so at its next time, the job is paused.")]
    [InlineData("agent-deleted", "The run didn't start. Its agent is no longer in the private chat. If that is still so at its next time, the job is paused.")]
    public async Task a_job_turn_that_never_starts_does_not_hold_its_run(string change, string error)
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        await OpenBriefsChatAsync(w);
        var job = Weekly(w);
        await InsertAsync(job);
        // The run's commit (its trigger, its queued turn and its turn id) waits while the change lands.
        var held = f.CommitFailure.HoldNextCommit(u => u.UpdatesFor<Job>().Any(j => j.Id == job.Id && j.Run?.TurnId is not null));
        var ticking = TickAsync(MondayAt8NewYork.AddSeconds(5));
        await held.Reached;
        switch (change)
        {
            case "archived":
                await ChangeRoomAsync(w.PrivateA, r => (r.ArchivedAt, r.ArchivedBy) = (MondayAt8NewYork, w.MemberA));
                break;
            case "owner-left":
                await ChangeRoomAsync(w.PrivateA, r => r.People.Remove(w.MemberA));
                break;
            case "agent-deleted":
                await using (var session = Store.LightweightSession())
                {
                    session.Delete<Meshstead.Agents.AgentDefinition>(SkillWorld.Agent);
                    await session.SaveChangesAsync();
                }
                break;
        }
        held.Release();
        await ticking;
        var turn = (await JobAsync(job.Id)).Run.ShouldNotBeNull().TurnId.ShouldNotBeNull();
        await using (var q = Store.QuerySession())
            (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull().Status.ShouldBe(TurnStatus.Queued, "precondition: its start was skipped");
        if (change == "archived")
            await ChangeRoomAsync(w.PrivateA, r => (r.ArchivedAt, r.ArchivedBy) = (null, null));

        await TickAsync(MondayAt8NewYork.AddMinutes(16));

        var closed = await JobAsync(job.Id);
        closed.Run.ShouldBeNull();
        closed.Last.ShouldNotBeNull();
        (closed.Last.DueAt, closed.Last.Outcome, closed.Last.Error).ShouldBe((MondayAt8NewYork, "failed", (string?)error));
        (closed.State, closed.NextRunAt).ShouldBe((JobState.On, (DateTimeOffset?)NextMondayAt8NewYork));

        // Later sweeps find nothing to take back.
        await TickAsync(MondayAt8NewYork.AddMinutes(32));
        await TickAsync(MondayAt8NewYork.AddMinutes(48));
        (await JobAsync(job.Id)).Version.ShouldBe(closed.Version);
        f.Model.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_job_turn_whose_start_was_dead_lettered_does_not_hold_its_run()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var once = Weekly(w, "Defrost", "Remind me to defrost the ham.");
        once.Schedule = new JobSchedule(null, MondayAt8NewYork);
        await InsertAsync(once);
        // The turn's start cannot be stored, with an error that is not a passing fault: its RunTurn goes to the error queue.
        f.CommitFailure.Arm(e => e is TurnStarted s && s.Speaker == w.MemberA, () => new InvalidOperationException("Test: the start could not be stored."));

        var tick = await TickAsync(MondayAt8NewYork.AddSeconds(5), exceptionsExpected: true);
        tick.MovedToErrorQueue.MessagesOf<RunTurn>().ShouldHaveSingleItem();

        await TickAsync(MondayAt8NewYork.AddMinutes(16));

        // A one-shot goes on its ladder (Task 6).
        var closed = await JobAsync(once.Id);
        (closed.State, closed.Run, closed.Attempt).ShouldBe((JobState.On, (JobRun?)null, 1));
        closed.Last.ShouldNotBeNull();
        (closed.Last.Outcome, closed.Last.Error).ShouldBe(("failed", (string?)"The run didn't start. It will be tried again in 5 minutes."));
        f.Model.Calls.ShouldBeEmpty();
    }

    /// <summary>The room's Briefs chat as a first run leaves it: a chat in the owner's private room, named on the room.</summary>
    private async Task<Guid> OpenBriefsChatAsync(SkillWorld w)
    {
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA, "Briefs & alerts");
        await ChangeRoomAsync(w.PrivateA, r => r.BriefsThreadId = thread);
        return thread;
    }

    /// <summary>The job once <paramref name="until"/> holds, read every 50 ms for up to 30 s.</summary>
    private async Task<Job> JobWhenAsync(Guid id, Func<Job, bool> until)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            var job = await JobAsync(id);
            if (until(job)) return job;
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Job {id} never reached the state the test waits for.");
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task a_run_whose_end_was_lost_is_closed_with_its_outcome()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA, "Briefs & alerts");
        // The room names the chat, as the runs that posted there left it (a close's notice goes to it, Task 6).
        await ChangeRoomAsync(w.PrivateA, r => r.BriefsThreadId = thread);
        // Three runs whose turns ended without their JobRunEnded reaching the job: one posted, one was silent, one failed.
        var posted = Weekly(w, "Posted");
        var silent = Weekly(w, "Silent");
        var failed = Weekly(w, "Failed");
        var startedAt = MondayAt8NewYork.AddSeconds(3);
        await using (var session = Store.LightweightSession())
        {
            foreach (var (job, ending) in new[] { (posted, (object)"completed"), (silent, "passed"), (failed, "failed") })
            {
                var trigger = Guid.NewGuid();
                var turn = TurnIds.ForTrigger(trigger, SkillWorld.Agent).Value;
                job.Run = new JobRun(Guid.NewGuid(), MondayAt8NewYork, MondayAt8NewYork, turn, null);
                session.Insert(job);
                List<object> events =
                [
                    new MessagePosted(trigger, thread, w.PrivateA, w.Org, AuthorKind.Job, job.Id.ToString(), "Summarise the week.", $"room:{w.PrivateA}",
                        [], [], MondayAt8NewYork, null, Job: new JobPost(JobPart.Trigger, w.MemberA, job.Name)),
                    new TurnQueued(turn, SkillWorld.Agent, trigger, TurnMode.Required),
                    new TurnStarted(turn, w.MemberA, SkillWorld.Agent, trigger, At: startedAt, Audience: [w.MemberA],
                        InitiatedBy: [new Initiator(InitiatorKind.Job, job.Id.ToString())]),
                    new TurnStepDecided(turn, 1, trigger, SkillWorld.Agent, "Here is your week.", [], new TokenUsage("fake", "m", 100, 20, null), [], startedAt),
                ];
                events.Add((string)ending switch
                {
                    "completed" => new TurnCompleted(turn),
                    "passed" => new TurnPassed(turn, JobTools.SilentReason),
                    _ => new TurnFailed(turn, "the model is down"),
                });
                session.Events.Append(thread, [.. events]);
            }
            await session.SaveChangesAsync();
        }

        await TickAsync(MondayAt8NewYork.AddMinutes(15).AddSeconds(5));

        foreach (var (id, outcome, error) in new[] { (posted.Id, "posted", (string?)null), (silent.Id, "nothing-new", null), (failed.Id, "failed", "The run didn't finish. The job runs again at its next time.") })
        {
            var after = await JobAsync(id);
            after.Run.ShouldBeNull();
            after.Last.ShouldNotBeNull();
            (after.Last.DueAt, after.Last.RanAt, after.Last.Outcome, after.Last.Error).ShouldBe((MondayAt8NewYork, startedAt, outcome, error));
            (after.TokensToday, after.TokensDay).ShouldBe((120L, (DateOnly?)new DateOnly(2030, 11, 25)));
        }
    }

    // ---------------------------------------------------------------- Stops

    [Fact]
    public async Task jobs_paused_stops_the_tick_the_run_and_the_next_step()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var due = Weekly(w, "Due");
        var claimed = Weekly(w, "Claimed");
        var runId = Guid.NewGuid();
        claimed.Run = new JobRun(runId, MondayAt8NewYork, MondayAt8NewYork, null, null);
        await InsertAsync(due, claimed);
        // Two job turns already started in the owner's private room, one with a job initiator that names no job: the switch stops both.
        var turns = new List<(Guid Thread, Guid Turn)>();
        foreach (var initiator in new[] { new Initiator(InitiatorKind.Job, Guid.NewGuid().ToString()), new Initiator(InitiatorKind.Job, "not-a-job-id") })
        {
            var chat = await f.StartThreadAsync(w.MemberA, w.PrivateA, "Briefs & alerts");
            turns.Add((chat, await StartedJobTurnAsync(w, chat, [initiator])));
        }
        await PauseJobsForEveryoneAsync(w.Org);

        // The tick claims nothing.
        var tick = await TickAsync(MondayAt8NewYork.AddSeconds(5));
        tick.Sent.MessagesOf<ClaimJob>().ShouldBeEmpty();
        (await JobAsync(due.Id)).Run.ShouldBeNull();

        // A run already claimed posts nothing: it gives the job back, due when the run was due.
        await SendAsync(new RunJob(claimed.Id, runId));
        var given = await JobAsync(claimed.Id);
        (given.Run, given.NextRunAt, given.Last).ShouldBe(((JobRun?)null, (DateTimeOffset?)MondayAt8NewYork, (JobLast?)null));
        (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldBeNull();

        // A job's turn ends at its next step, before the model is called.
        foreach (var (chat, turn) in turns)
        {
            await SendAsync(new DecideNext(chat, turn, 1));
            (await f.ThreadEventsAsync(chat)).OfType<TurnFailed>().ShouldHaveSingleItem().Reason
                .ShouldBe("Jobs are paused for everyone, so this run stopped before it finished.");
        }
        f.Model.Calls.ShouldBeEmpty();

        // Control: a person's own message in the same org still gets its answer.
        var own = await f.StartThreadAsync(w.MemberA, w.PrivateA);
        await f.PostAndWaitAsync(w.MemberA, own, "Are you there?");
        f.Model.Calls.Count.ShouldBe(1);
    }

    /// <summary>Test-only: a job's trigger in <paramref name="thread"/> with its turn started, storing <paramref name="initiatedBy"/>.</summary>
    private async Task<Guid> StartedJobTurnAsync(SkillWorld w, Guid thread, List<Initiator> initiatedBy)
    {
        var trigger = Guid.NewGuid();
        var turn = TurnIds.ForTrigger(trigger, SkillWorld.Agent).Value;
        var now = f.Clock.GetUtcNow();
        await using var session = Store.LightweightSession();
        session.Events.Append(thread,
            new MessagePosted(trigger, thread, w.PrivateA, w.Org, AuthorKind.Job, Guid.NewGuid().ToString(), "Summarise the week.", $"room:{w.PrivateA}",
                [], [], now, null, Job: new JobPost(JobPart.Trigger, w.MemberA, "Weekly summary")),
            new TurnStarted(turn, w.MemberA, SkillWorld.Agent, trigger, At: now, Audience: [w.MemberA], InitiatedBy: initiatedBy));
        await session.SaveChangesAsync();
        return turn;
    }

    [Fact]
    public async Task an_owner_who_left_the_room_pauses_the_job_with_the_reason()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        await ChangeRoomAsync(w.PrivateA, r => r.People.Remove(w.MemberA));
        var job = Weekly(w);
        await InsertAsync(job);

        await TickAsync(MondayAt8NewYork.AddSeconds(5));

        var after = await JobAsync(job.Id);
        (after.State, after.PausedBy, after.PausedWhy, after.Run).ShouldBe((JobState.Paused, (Guid?)null,
            (string?)"Paused because the person it runs for is no longer in its private chat with the agent. It won't run unless it is resumed.", (JobRun?)null));
        (await JobMessagesAsync()).ShouldBeEmpty();
        f.Model.Calls.ShouldBeEmpty();
    }

    /// <summary>
    /// The rest of the lifecycle (scheduling design §3): each change pauses the job at its next run, with what changed, and posts nothing.
    /// An owner whose stored role this build does not know (2, the removed role) is not in the org, so their job pauses as if they had left.
    /// </summary>
    [Theory]
    [InlineData("unknown-role", "Paused because the person it runs for is no longer in this organization. It won't run unless it is resumed.")]
    [InlineData("owner-elsewhere", "Paused because the person it runs for is no longer in this organization. It won't run unless it is resumed.")]
    [InlineData("agent-left", "Paused because its agent is no longer in the private chat. It won't run unless it is resumed.")]
    [InlineData("archived", "Paused because its private chat is archived. Restore the chat, then resume the job.")]
    public async Task a_changed_owner_agent_or_room_pauses_the_job_with_the_reason(string change, string reason)
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        switch (change)
        {
            case "unknown-role" or "owner-elsewhere":
                await using (var session = Store.LightweightSession())
                {
                    var owner = (await session.LoadAsync<Person>(w.MemberA)).ShouldNotBeNull();
                    if (change == "unknown-role") owner.Role = (OrgRole)2;
                    else owner.OrgId = Guid.NewGuid();
                    session.Store(owner);
                    await session.SaveChangesAsync();
                }
                break;
            case "agent-left":
                await ChangeRoomAsync(w.PrivateA, r => r.Agents.Remove(SkillWorld.Agent));
                break;
            case "archived":
                await ChangeRoomAsync(w.PrivateA, r => (r.ArchivedAt, r.ArchivedBy) = (MondayAt8NewYork.AddDays(-1), w.MemberA));
                break;
        }
        var job = Weekly(w);
        await InsertAsync(job);

        await TickAsync(MondayAt8NewYork.AddSeconds(5));

        var after = await JobAsync(job.Id);
        (after.State, after.PausedBy, after.PausedWhy, after.Run).ShouldBe((JobState.Paused, (Guid?)null, (string?)reason, (JobRun?)null));
        (await JobMessagesAsync()).ShouldBeEmpty();
        f.Model.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_job_whose_owner_has_no_private_chat_with_its_agent_posts_nowhere_else()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        // A member who shares a room with the agent but has never opened a private chat with it.
        var c = (await f.AddPersonAsync(w.Admin, "Member C")).PersonId;
        var shared = await f.CreateSharedRoomAsync(w.Admin, "With C", [c], [SkillWorld.Agent]);
        await f.StartThreadAsync(c, shared, "Chat");
        var job = Weekly(w);
        job.Owner = c;
        await InsertAsync(job);

        await TickAsync(MondayAt8NewYork.AddSeconds(5));

        (await JobMessagesAsync()).ShouldBeEmpty();
        (await RoomAsync(shared)).BriefsThreadId.ShouldBeNull();
        var after = await JobAsync(job.Id);
        (after.State, after.PausedWhy).ShouldBe((JobState.Paused, (string?)"Paused because its private chat with the agent is gone. It won't run unless it is resumed."));
        f.Model.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task over_the_cap_the_model_is_not_called()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        // Spent today (Monday in New York) up to the cap of 1,000,000.
        var spent = Weekly(w, "Spent");
        (spent.TokensToday, spent.TokensDay) = (1_000_000, new DateOnly(2030, 11, 25));
        // Control: a job that spent far more yesterday starts the day afresh.
        var yesterday = Weekly(w, "Yesterday");
        (yesterday.TokensToday, yesterday.TokensDay) = (500_000, new DateOnly(2030, 11, 24));
        // Control: 100,000 tokens spent today was the old cap; it is a tenth of the cap now, so this job runs.
        var under = Weekly(w, "Under");
        (under.TokensToday, under.TokensDay) = (100_000, new DateOnly(2030, 11, 25));
        await InsertAsync(spent, yesterday, under);

        await TickAsync(MondayAt8NewYork.AddSeconds(5));

        var over = await JobAsync(spent.Id);
        over.Run.ShouldBeNull();
        over.Last.ShouldNotBeNull();
        (over.Last.DueAt, over.Last.Outcome, over.Last.MessageId, over.Last.Error).ShouldBe(
            (MondayAt8NewYork, "over-budget", (Guid?)null, (string?)"It's over today's budget of 1,000,000 tokens, so this run was skipped."));
        (over.State, over.NextRunAt, over.TokensToday).ShouldBe((JobState.On, (DateTimeOffset?)NextMondayAt8NewYork, 1_000_000L));
        // Two triggers, the controls'; the spent job posts only its budget notice (Task 6).
        (await JobMessagesAsync()).Where(m => m.Job?.Part == JobPart.Trigger).Select(m => m.AuthorId)
            .ShouldBe([yesterday.Id.ToString(), under.Id.ToString()], ignoreOrder: true);
        f.Model.Calls.Count.ShouldBe(2);
        (await JobAsync(yesterday.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("posted");
        (await JobAsync(under.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("posted");
    }

    [Fact]
    public async Task a_one_shot_over_the_cap_is_done_and_says_it_did_not_run()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var once = Weekly(w, "Defrost", "Remind me to defrost the ham.");
        once.Schedule = new JobSchedule(null, MondayAt8NewYork);
        (once.TokensToday, once.TokensDay) = (1_000_000, new DateOnly(2030, 11, 25));
        await InsertAsync(once);

        await TickAsync(MondayAt8NewYork.AddSeconds(5));

        var after = await JobAsync(once.Id);
        (after.State, after.Run).ShouldBe((JobState.Done, (JobRun?)null));
        after.Last.ShouldNotBeNull();
        (after.Last.Outcome, after.Last.Error).ShouldBe(("over-budget",
            (string?)"It's over today's budget of 1,000,000 tokens, so it didn't run. A one-time job isn't run again; make a new one to run it."));
        f.Model.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task the_days_count_is_the_owners_day_not_utcs()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        // 22:00 on Monday in New York is already Tuesday in UTC: the count spent earlier that Monday still holds.
        var late = Weekly(w, "Late");
        late.Schedule = new JobSchedule("0 22 * * 1", null);
        var at = new DateTimeOffset(2030, 11, 26, 3, 0, 0, TimeSpan.Zero);
        late.NextRunAt = at;
        (late.TokensToday, late.TokensDay) = (1_000_000, new DateOnly(2030, 11, 25));
        await InsertAsync(late);

        await TickAsync(at.AddSeconds(5));

        var after = await JobAsync(late.Id);
        after.Last.ShouldNotBeNull().Outcome.ShouldBe("over-budget");
        (after.TokensToday, after.TokensDay).ShouldBe((1_000_000L, (DateOnly?)new DateOnly(2030, 11, 25)));
        f.Model.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task the_first_run_of_a_day_starts_its_count_afresh()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var job = Weekly(w);
        (job.TokensToday, job.TokensDay) = (50_000, new DateOnly(2030, 11, 24));
        await InsertAsync(job);
        f.Model.Script(new FakeStep("Here is your week.", InputTokens: 1200, OutputTokens: 300));

        await TickAsync(MondayAt8NewYork.AddSeconds(5));

        var after = await JobAsync(job.Id);
        (after.TokensToday, after.TokensDay).ShouldBe((1500L, (DateOnly?)new DateOnly(2030, 11, 25)));
    }

    [Fact]
    public async Task a_run_end_that_loses_to_a_pause_is_retried_and_keeps_its_reply()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var job = Weekly(w);
        var turn = Guid.NewGuid();
        var reply = Guid.NewGuid();
        job.Run = new JobRun(Guid.NewGuid(), MondayAt8NewYork, MondayAt8NewYork, turn, null);
        await InsertAsync(job);
        At(MondayAt8NewYork.AddMinutes(1));

        // The owner pauses the job while its run ends: the pause is held until the end has loaded the job and reached its commit.
        f.JobSaveGate.Arm();
        await using var person = Store.LightweightSession();
        var mine = (await person.LoadAsync<Job>(job.Id)).ShouldNotBeNull();
        JobChanges.Pause(mine, w.MemberA, "On holiday.").Refusal.ShouldBeNull();
        person.Store(mine);
        var pausing = person.SaveChangesAsync();
        await f.JobSaveGate.FirstHeld;

        var tracked = await SendAsync(new JobRunEnded(job.Id, turn, JobEndings.Completed, reply), exceptionsExpected: true);
        await pausing;

        f.JobSaveGate.Held.ShouldBe(2, "the end loaded the job before the pause committed");
        tracked.MovedToErrorQueue.Envelopes().ShouldBeEmpty();
        var after = await JobAsync(job.Id);
        (after.State, after.PausedWhy, after.Run).ShouldBe((JobState.Paused, (string?)"On holiday.", (JobRun?)null));
        after.Last.ShouldNotBeNull();
        (after.Last.Outcome, after.Last.MessageId).ShouldBe(("posted", (Guid?)reply));
    }

    // ---------------------------------------------------------------- The chat

    [Fact]
    public async Task a_closed_briefs_chat_is_not_posted_in()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var closed = await OpenBriefsChatAsync(w);
        // Deleted, and not yet erased: the chat is closed and its events are still there.
        await using (var session = Store.LightweightSession())
        {
            session.Events.Append(closed, new ThreadClosed(w.MemberA, MondayAt8NewYork.AddDays(-1)));
            await session.SaveChangesAsync();
        }
        var job = Weekly(w);
        await InsertAsync(job);

        await TickAsync(MondayAt8NewYork.AddSeconds(5));

        var fresh = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        fresh.ShouldNotBe(closed);
        (await JobMessagesAsync()).ShouldHaveSingleItem().ThreadId.ShouldBe(fresh);
        (await JobAsync(job.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("posted");
    }


    [Fact]
    public async Task two_jobs_of_one_agent_share_one_briefs_chat()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var first = Weekly(w, "First");
        var second = Weekly(w, "Second");
        await InsertAsync(first, second);
        // Both runs find no chat; the first's write of the room waits until the second has loaded the room and reached its commit.
        f.RoomGate.Arm();

        await TickAsync(MondayAt8NewYork.AddSeconds(5));

        f.RoomGate.Held.ShouldBe(2, "both runs found no chat and wrote the room");
        var room = await RoomAsync(w.PrivateA);
        var briefs = room.BriefsThreadId.ShouldNotBeNull();
        await using (var q = Store.QuerySession())
            (await q.Query<ConversationThread>().Where(t => t.RoomId == w.PrivateA).ToListAsync()).ShouldHaveSingleItem().Id.ShouldBe(briefs);
        (await JobMessagesAsync()).Select(m => (m.ThreadId, m.AuthorId)).Order().ShouldBe(
            new[] { (briefs, first.Id.ToString()), (briefs, second.Id.ToString()) }.Order());
        f.Model.Calls.Count.ShouldBe(2);
        (await JobAsync(first.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("posted");
        (await JobAsync(second.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("posted");
    }

    [Fact]
    public async Task a_deleted_briefs_chat_is_made_afresh()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var job = Weekly(w);
        await InsertAsync(job);
        await TickAsync(MondayAt8NewYork.AddSeconds(5));
        var gone = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Delete.Url($"/api/threads/{gone}"); s.StatusCodeShouldBe(202); })));

        await TickAsync(NextMondayAt8NewYork.AddSeconds(5));

        var fresh = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        fresh.ShouldNotBe(gone);
        await using (var q = Store.QuerySession())
        {
            var chat = (await q.LoadAsync<ConversationThread>(fresh)).ShouldNotBeNull();
            (chat.Title, chat.Closed).ShouldBe(("Briefs & alerts", false));
        }
        (await f.ThreadEventsAsync(fresh)).OfType<MessagePosted>().Count(m => m.AuthorKind == AuthorKind.Job).ShouldBe(1);
        var after = await JobAsync(job.Id);
        (after.Last.ShouldNotBeNull().DueAt, after.Last.Outcome).ShouldBe((NextMondayAt8NewYork, "posted"));
    }

    // ---------------------------------------------------------------- Wiring

    [Fact]
    public void the_tick_is_on_the_timer_agent_and_skips_while_running()
    {
        var schedule = f.Host.GetRuntime().Options.Schedules.FindByName("jobs-tick").ShouldNotBeNull();
        schedule.MessageType.ShouldBe(typeof(JobsTick));
        schedule.OverlapPolicy.ShouldBe(RecurringOverlapPolicy.SkipWhileRunning);
        schedule.ExecutionPath.ShouldBe(RecurringExecutionPath.Timer);
        schedule.TimerAgentUri.ShouldNotBeNull().ToString().ShouldBe("wolverine-recurring-timer:///jobs-tick");
    }

    [Fact]
    public void the_job_messages_run_on_the_jobs_queue()
    {
        var runtime = f.Host.GetRuntime();
        foreach (var message in new object[] { new ClaimJob(Guid.NewGuid()), new RunJob(Guid.NewGuid(), Guid.NewGuid()), new JobRunEnded(Guid.NewGuid(), Guid.NewGuid(), JobEndings.Completed),
                     new JobPausedByAdmin(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UnixEpoch) })
            runtime.RoutingFor(message.GetType()).RouteForPublish(message, null).ShouldHaveSingleItem().Destination!.ToString().ShouldBe("local://jobs/");
        // Durable, so a claimed run survives a restart; four at a time.
        var queue = runtime.Endpoints.EndpointFor(new Uri("local://jobs/")).ShouldNotBeNull();
        queue.Mode.ShouldBe(Wolverine.Configuration.EndpointMode.Durable);
        queue.MaxDegreeOfParallelism.ShouldBe(4);
    }
}
