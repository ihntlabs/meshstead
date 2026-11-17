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
        (after.Last.Outcome, after.Last.Error).ShouldBe(("failed", (string?)"The run didn't finish."));
        (after.State, after.Run, after.NextRunAt).ShouldBe((JobState.On, (JobRun?)null, (DateTimeOffset?)NextMondayAt8NewYork));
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
        (w1.Last.DueAt, w1.Last.Outcome, w1.Last.Error).ShouldBe((MondayAt8NewYork, "failed", (string?)"The run was lost; it will be tried again."));
        (w1.State, w1.NextRunAt).ShouldBe((JobState.On, (DateTimeOffset?)NextMondayAt8NewYork));
        var o1 = await JobAsync(once.Id);
        (o1.State, o1.Run).ShouldBe((JobState.Done, (JobRun?)null));
        o1.Last.ShouldNotBeNull().Error.ShouldBe("The run was lost. A one-time job isn't run again; make a new one to run it.");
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

    [Fact]
    public async Task a_job_turn_queued_behind_others_keeps_its_run()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA, "Briefs & alerts");
        var job = Weekly(w);
        var (trigger, turn) = (Guid.NewGuid(), Guid.Empty);
        turn = TurnIds.ForTrigger(trigger, SkillWorld.Agent).Value;
        job.Run = new JobRun(Guid.NewGuid(), MondayAt8NewYork, MondayAt8NewYork, turn, null);
        await InsertAsync(job);
        // Its trigger was posted and its turn queued; other turns hold the chat, so it has not started.
        await using (var session = Store.LightweightSession())
        {
            session.Events.Append(thread,
                new MessagePosted(trigger, thread, w.PrivateA, w.Org, AuthorKind.Job, job.Id.ToString(), "Summarise the week.", $"room:{w.PrivateA}",
                    [], [], false, MondayAt8NewYork, null, Job: new JobPost(JobPart.Trigger, w.MemberA, job.Name)),
                new TurnQueued(turn, SkillWorld.Agent, trigger, TurnMode.Required));
            await session.SaveChangesAsync();
        }

        var later = MondayAt8NewYork.AddMinutes(16);
        var tick = await TickAsync(later);

        tick.Sent.MessagesOf<RunJob>().ShouldBeEmpty();
        var after = await JobAsync(job.Id);
        after.Run.ShouldNotBeNull().TurnId.ShouldBe(turn);
        ShouldBeAround(after.Run.ClaimedAt, later);
        after.Last.ShouldBeNull();
    }

    [Fact]
    public async Task a_run_whose_end_was_lost_is_closed_with_its_outcome()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA, "Briefs & alerts");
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
                        [], [], false, MondayAt8NewYork, null, Job: new JobPost(JobPart.Trigger, w.MemberA, job.Name)),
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

        foreach (var (id, outcome, error) in new[] { (posted.Id, "posted", (string?)null), (silent.Id, "nothing-new", null), (failed.Id, "failed", "The run didn't finish.") })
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

        // A run already claimed posts nothing and writes nothing.
        var before = (await JobAsync(claimed.Id)).Version;
        await SendAsync(new RunJob(claimed.Id, runId));
        (await JobAsync(claimed.Id)).Version.ShouldBe(before);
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
                [], [], false, now, null, Job: new JobPost(JobPart.Trigger, w.MemberA, "Weekly summary")),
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
            (string?)"Paused because its private chat with the agent is gone. It won't run unless it is resumed.", (JobRun?)null));
        (await JobMessagesAsync()).ShouldBeEmpty();
        f.Model.Calls.ShouldBeEmpty();
    }

    /// <summary>The rest of the lifecycle (scheduling design §3): each change pauses the job at its next run, with what changed, and posts nothing.</summary>
    [Theory]
    [InlineData("guest", "Paused because the person it runs for is now a guest, and guests can't have jobs. It won't run unless it is resumed.")]
    [InlineData("owner-elsewhere", "Paused because the person it runs for is no longer in this organization. It won't run unless it is resumed.")]
    [InlineData("agent-left", "Paused because its agent is no longer in the private chat. It won't run unless it is resumed.")]
    [InlineData("archived", "Paused because its private chat is archived. Restore the chat, then resume the job.")]
    public async Task a_changed_owner_agent_or_room_pauses_the_job_with_the_reason(string change, string reason)
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        switch (change)
        {
            case "guest" or "owner-elsewhere":
                await using (var session = Store.LightweightSession())
                {
                    var owner = (await session.LoadAsync<Person>(w.MemberA)).ShouldNotBeNull();
                    if (change == "guest") owner.Role = OrgRole.Guest;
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
        // Spent today (Monday in New York) up to the cap of 100,000.
        var spent = Weekly(w, "Spent");
        (spent.TokensToday, spent.TokensDay) = (100_000, new DateOnly(2030, 11, 25));
        // Control: a job that spent far more yesterday starts the day afresh.
        var yesterday = Weekly(w, "Yesterday");
        (yesterday.TokensToday, yesterday.TokensDay) = (500_000, new DateOnly(2030, 11, 24));
        await InsertAsync(spent, yesterday);

        await TickAsync(MondayAt8NewYork.AddSeconds(5));

        var over = await JobAsync(spent.Id);
        over.Run.ShouldBeNull();
        over.Last.ShouldNotBeNull();
        (over.Last.DueAt, over.Last.Outcome, over.Last.MessageId, over.Last.Error).ShouldBe(
            (MondayAt8NewYork, "over-budget", (Guid?)null, (string?)"It's over today's budget of 100,000 tokens, so it runs again tomorrow."));
        (over.State, over.NextRunAt, over.TokensToday).ShouldBe((JobState.On, (DateTimeOffset?)NextMondayAt8NewYork, 100_000L));
        (await JobMessagesAsync()).ShouldHaveSingleItem().AuthorId.ShouldBe(yesterday.Id.ToString());
        f.Model.Calls.Count.ShouldBe(1);
        (await JobAsync(yesterday.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("posted");
    }

    // ---------------------------------------------------------------- The chat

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
        foreach (var message in new object[] { new ClaimJob(Guid.NewGuid()), new RunJob(Guid.NewGuid(), Guid.NewGuid()), new JobRunEnded(Guid.NewGuid(), Guid.NewGuid(), JobEndings.Completed) })
            runtime.RoutingFor(message.GetType()).RouteForPublish(message, null).ShouldHaveSingleItem().Destination!.ToString().ShouldBe("local://jobs/");
        // Durable, so a claimed run survives a restart; four at a time.
        var queue = runtime.Endpoints.EndpointFor(new Uri("local://jobs/")).ShouldNotBeNull();
        queue.Mode.ShouldBe(Wolverine.Configuration.EndpointMode.Durable);
        queue.MaxDegreeOfParallelism.ShouldBe(4);
    }
}
