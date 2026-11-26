using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// Failures that show, and limits that hold (scheduling S1, Task 6): a one-time job tried again on its ladder (5 minutes, 30 minutes,
/// 2 hours) and then posted as it was set; one notice per outage that is not the jobs' own fault, and one when they work again; a job's
/// own faults counted, five in a row pausing it; one budget notice a day. Every state is driven through the tick, the run and the turn;
/// only the job itself is seeded.
/// </summary>
[Collection("meshstead")]
public class JobFailureTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly DateTimeOffset T0 = JobTestData.MondayAt8NewYork;

    private IDocumentStore Store => f.Host.DocumentStore();

    private static Job Weekly(SkillWorld w, string name = "Weekly summary", string instruction = "Summarise the week.") =>
        JobTestData.Weekly(w, name, instruction);

    private static Job Every(SkillWorld w, string cron, string name, string instruction = "Tell me what changed.")
    {
        var job = Weekly(w, name, instruction);
        job.Schedule = new JobSchedule(cron, null);
        return job;
    }

    private static Job Once(SkillWorld w, DateTimeOffset at)
    {
        var job = Weekly(w, "Defrost", "Remind me to defrost the ham.");
        job.Schedule = new JobSchedule(null, at);
        job.NextRunAt = at;
        return job;
    }

    private Task InsertAsync(params Job[] jobs) => f.InsertJobsAsync(jobs);
    private Task<Job> JobAsync(Guid id) => f.JobAsync(id);
    private Task<ITrackedSession> TickAsync(DateTimeOffset at, bool exceptionsExpected = false) => f.TickJobsAsync(at, exceptionsExpected);

    private async Task<ITrackedSession> SendAsync(object message, bool exceptionsExpected = false)
    {
        var tracking = f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout);
        if (exceptionsExpected) tracking = tracking.DoNotAssertOnExceptionsDetected();
        return await tracking.SendMessageAndWaitAsync(message);
    }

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

    private async Task SetJobsPausedAsync(Guid org, bool paused)
    {
        await using var session = Store.LightweightSession();
        var o = (await session.LoadAsync<Organization>(org)).ShouldNotBeNull();
        o.JobsPaused = paused;
        session.Store(o);
        await session.SaveChangesAsync();
    }

    /// <summary>The room's Briefs chat as a first run leaves it: a chat in the owner's private room, named on the room.</summary>
    private async Task<Guid> OpenBriefsChatAsync(Guid owner, Guid room)
    {
        var thread = await f.StartThreadAsync(owner, room, "Briefs & alerts");
        await ChangeRoomAsync(room, r => r.BriefsThreadId = thread);
        return thread;
    }

    private async Task<List<MessageRecord>> JobMessagesAsync(JobPart part)
    {
        await using var q = Store.QuerySession();
        var all = await q.Query<MessageRecord>().Where(m => m.AuthorKind == AuthorKind.Job).ToListAsync();
        return [.. all.Where(m => m.Job?.Part == part).OrderBy(m => m.At).ThenBy(m => m.Text, StringComparer.Ordinal)];
    }

    private Task<List<MessageRecord>> NoticesAsync() => JobMessagesAsync(JobPart.Notice);
    private Task<List<MessageRecord>> TriggersAsync() => JobMessagesAsync(JobPart.Trigger);

    /// <summary>The owner's outage with <paramref name="agent"/>: read by its owner and agent, so a second one for them would fail the read.</summary>
    private async Task<JobOutage?> OutageAsync(Guid owner, string agent = SkillWorld.Agent)
    {
        await using var q = Store.QuerySession();
        return await q.Query<JobOutage>().Where(o => o.Owner == owner && o.Agent == agent).SingleOrDefaultAsync();
    }

    private static void ShouldBeAround(DateTimeOffset? actual, DateTimeOffset expected) =>
        actual.ShouldNotBeNull().ShouldBeInRange(expected, expected + TimeSpan.FromSeconds(30));

    private static string Opened(string name) =>
        $"Scheduled jobs here couldn't run just now, starting with {name}. Each is tried again at its next time.";

    private static string WorkingAgain(string name) => $"Scheduled jobs here are working again: {name} ran.";

    private static FakeStep Down() => new(Throw: new InvalidOperationException("the model is down"));

    // ---------------------------------------------------------------- The one-shot ladder

    /// <summary>
    /// A reminder whose turn's start was lost (its RunTurn dead-lettered, so nothing will ever start it) is closed by the lease and
    /// tried again five minutes later, as a new run: a new trigger and a new turn, still due when it was due. It then runs, and is done.
    /// </summary>
    [Fact]
    public void a_job_run_a_person_stopped_ends_failed_not_as_nothing_new()
    {
        // A silent run says nothing changed and moves the job past what it saw; a stopped one never got to say.
        JobEndings.ForPass(StopReasons.Stopped).ShouldBe(JobEndings.Failed);
        JobEndings.ForPass(JobTools.SilentReason).ShouldBe(JobEndings.Silent);
    }

    [Fact]
    public async Task a_lost_one_shot_is_tried_again_on_the_ladder()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var once = Once(w, T0);
        await InsertAsync(once);
        f.CommitFailure.Arm(e => e is TurnStarted s && s.Speaker == w.MemberA, () => new InvalidOperationException("Test: the start could not be stored."));
        f.Model.Reply = _ => "Time to defrost the ham.";

        var first = await TickAsync(T0.AddSeconds(5), exceptionsExpected: true);
        first.MovedToErrorQueue.MessagesOf<RunTurn>().ShouldHaveSingleItem();
        (await TriggersAsync()).ShouldHaveSingleItem();

        var closedAt = T0.AddMinutes(16);
        await TickAsync(closedAt);
        var waiting = await JobAsync(once.Id);
        (waiting.State, waiting.Run, waiting.Attempt).ShouldBe((JobState.On, (JobRun?)null, 1));
        ShouldBeAround(waiting.NextRunAt, closedAt.AddMinutes(5));
        waiting.Last.ShouldNotBeNull();
        (waiting.Last.DueAt, waiting.Last.Outcome, waiting.Last.Error).ShouldBe(
            (T0, "failed", (string?)"The run didn't start. It will be tried again in 5 minutes."));

        // Control: four minutes on, nothing is due yet.
        (await TickAsync(closedAt.AddMinutes(4))).Sent.MessagesOf<ClaimJob>().ShouldBeEmpty();

        await TickAsync(closedAt.AddMinutes(6));

        var done = await JobAsync(once.Id);
        (done.State, done.Run, done.NextRunAt).ShouldBe((JobState.Done, (JobRun?)null, (DateTimeOffset?)null));
        done.Last.ShouldNotBeNull();
        (done.Last.DueAt, done.Last.Outcome, done.Last.Error).ShouldBe((T0, "posted", (string?)null));
        ShouldBeAround(done.Last.RanAt, closedAt.AddMinutes(6));
        // The retry is a run of its own: a second trigger, with an id of its own, whose turn answered.
        var triggers = await TriggersAsync();
        triggers.Count.ShouldBe(2);
        triggers.Select(t => t.Id).Distinct().Count().ShouldBe(2);
        f.Model.Calls.Count.ShouldBe(1);
        var briefs = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        (await f.AgentMessagesAsync(briefs)).ShouldHaveSingleItem().Text.ShouldBe("Time to defrost the ham.");
    }

    /// <summary>
    /// The model is down for the reminder's time and every retry: tried at its time, then 5 minutes, 30 minutes and 2 hours after each
    /// failure, each a new run due at the reminder's own time. After the fourth try the reminder is posted as it was set, and the job is
    /// done. The outage is told once.
    /// </summary>
    [Fact]
    public async Task after_the_ladder_the_reminder_is_posted_as_written()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var once = Once(w, T0);
        await InsertAsync(once);
        f.Model.Script(Down(), Down(), Down(), Down());

        var at = T0.AddSeconds(5);
        foreach (var (wait, words) in new[] { (5, "5 minutes"), (30, "30 minutes"), (120, "2 hours") })
        {
            await TickAsync(at);
            var failed = await JobAsync(once.Id);
            (failed.State, failed.Run).ShouldBe((JobState.On, (JobRun?)null));
            failed.Last.ShouldNotBeNull();
            (failed.Last.DueAt, failed.Last.Outcome, failed.Last.Error).ShouldBe(
                (T0, "failed", (string?)$"The run didn't finish. It will be tried again in {words}."));
            ShouldBeAround(failed.NextRunAt, at.AddMinutes(wait));

            // Control: a minute before the next try, nothing is claimed.
            (await TickAsync(at.AddMinutes(wait - 1))).Sent.MessagesOf<ClaimJob>().ShouldBeEmpty();
            at = at.AddMinutes(wait + 1);
        }

        await TickAsync(at);

        var done = await JobAsync(once.Id);
        (done.State, done.Run, done.NextRunAt).ShouldBe((JobState.Done, (JobRun?)null, (DateTimeOffset?)null));
        var notices = await NoticesAsync();
        notices.Select(n => n.Text).ShouldBe([
            Opened("Defrost"),
            "Defrost couldn't run after 4 tries, so here it is as you set it: Remind me to defrost the ham.",
        ]);
        done.Last.ShouldNotBeNull();
        (done.Last.DueAt, done.Last.Outcome, done.Last.MessageId, done.Last.Error).ShouldBe(
            (T0, "failed", (Guid?)notices[1].Id, (string?)"It couldn't run after 4 tries, so it was posted as it was set."));
        // Four tries, four runs: each its own trigger, each answered by one model call.
        var triggers = await TriggersAsync();
        triggers.Select(t => t.Id).Distinct().Count().ShouldBe(4);
        f.Model.Calls.Count.ShouldBe(4);
        // Everything went to the owner's Briefs chat.
        var briefs = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        notices.Concat(triggers).ShouldAllBe(m => m.ThreadId == briefs);

        // Nothing more happens to a done job.
        (await TickAsync(at.AddHours(3))).Sent.MessagesOf<ClaimJob>().ShouldBeEmpty();
    }

    /// <summary>
    /// A reminder claimed two days late (the app was down) keeps that due time on every retry, but each retry is a new run whose age
    /// counts from its own claim: a retry held by a card is renewed lease after lease, never closed by the bound, and never run twice
    /// beside itself.
    /// </summary>
    [Fact]
    public async Task a_one_shots_retry_is_bounded_from_its_own_claim_and_never_runs_twice()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: ["danger_tool"]);
        var due = T0.AddDays(-2);
        var once = Once(w, due);
        await InsertAsync(once);
        f.Model.Script(Down(), new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));
        f.Model.Reply = _ => "Time to defrost the ham.";

        await TickAsync(T0);
        (await JobAsync(once.Id)).Attempt.ShouldBe(1, "precondition: the first try failed");

        var retryAt = T0.AddMinutes(6);
        await TickAsync(retryAt);
        var claimed = (await JobAsync(once.Id)).Run.ShouldNotBeNull();
        claimed.DueAt.ShouldBe(due, "a retry keeps the reminder's own due time");
        ShouldBeAround(claimed.ClaimedFirstAt, retryAt);
        var briefs = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        var asked = (await f.ThreadEventsAsync(briefs)).OfType<ApprovalRequested>().ShouldHaveSingleItem();

        // Two leases later, the retry still waits for its card: each renewal keeps its first claim, and nothing else runs.
        foreach (var later in new[] { retryAt.AddMinutes(16), retryAt.AddMinutes(32) })
        {
            var tick = await TickAsync(later);
            tick.Sent.MessagesOf<RunJob>().ShouldBeEmpty();
            var kept = await JobAsync(once.Id);
            var run = kept.Run.ShouldNotBeNull("the bound counts from the retry's own claim");
            (run.RunId, run.ClaimedFirstAt).ShouldBe((claimed.RunId, claimed.ClaimedFirstAt));
            ShouldBeAround(run.ClaimedAt, later);
        }
        (await TriggersAsync()).Count.ShouldBe(2);
        f.Model.Calls.Count.ShouldBe(2);

        // The owner answers the card; the retry carries on and posts, and the reminder is done.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s =>
            {
                s.AsPerson(w.MemberA);
                s.Post.Url($"/api/threads/{briefs}/approvals/{asked.TurnId}/{asked.CallId}/grant");
                s.StatusCodeShouldBe(204);
            })));

        var done = await JobAsync(once.Id);
        (done.State, done.Run).ShouldBe((JobState.Done, (JobRun?)null));
        (done.Last.ShouldNotBeNull().DueAt, done.Last.Outcome).ShouldBe((due, "posted"));
        (await TriggersAsync()).Select(t => t.Id).Distinct().Count().ShouldBe(2);
        f.Model.Calls.Count.ShouldBe(3);
        (await f.AgentMessagesAsync(briefs)).ShouldHaveSingleItem().Text.ShouldBe("Time to defrost the ham.");
    }

    /// <summary>
    /// A reminder on its ladder (its first try failed, and its last run says it will be tried again in 5 minutes) that its owner runs now,
    /// and that run posts: the reminder is done, and the waiting rung is cancelled, so it is not posted a second time.
    /// </summary>
    [Fact]
    public async Task a_run_now_that_posts_a_reminder_on_its_ladder_ends_the_ladder()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var once = Once(w, T0);
        await InsertAsync(once);
        f.Model.Script(Down());
        await TickAsync(T0.AddSeconds(5));
        var waiting = await JobAsync(once.Id);
        (waiting.Attempt, waiting.Last.ShouldNotBeNull().Error).ShouldBe((1, (string?)"The run didn't finish. It will be tried again in 5 minutes."));

        await using (var session = Store.LightweightSession())
        {
            var job = (await JobStore.LoadAsync(session, once.Id, CancellationToken.None)).ShouldNotBeNull();
            f.ClockAt(T0.AddMinutes(2));
            JobChanges.RunNow(job, T0.AddMinutes(2), orgPaused: false).Refusal.ShouldBeNull();
            session.Update(job);
            await session.SaveChangesAsync();
        }
        f.Model.Reply = _ => "Time to defrost the ham.";
        await SendAsync(new RunJob(once.Id, (await JobAsync(once.Id)).Run.ShouldNotBeNull().RunId));

        var done = await JobAsync(once.Id);
        (done.State, done.NextRunAt, done.Last.ShouldNotBeNull().Outcome).ShouldBe((JobState.Done, (DateTimeOffset?)null, "posted"));
        (await TickAsync(T0.AddMinutes(10))).Sent.MessagesOf<ClaimJob>().ShouldBeEmpty();
        f.Model.Calls.Count.ShouldBe(2);
        var briefs = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        (await f.AgentMessagesAsync(briefs)).ShouldHaveSingleItem().Text.ShouldBe("Time to defrost the ham.");
    }

    /// <summary>
    /// A reminder's last try stopped by the org's switch: the switch is no one's fault, so it does not use up the try. Nothing is posted
    /// while jobs are paused for everyone, and once they are back on the reminder is tried again. That try fails too, so it is posted as
    /// it was set, counting the five tries it had (the stopped one included).
    /// </summary>
    [Fact]
    public async Task the_switch_on_a_reminders_last_try_does_not_use_it_up()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: ["danger_tool"]);
        var once = Once(w, T0);
        await InsertAsync(once);
        f.Model.Script(Down(), Down(), Down(), new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));
        var at = T0.AddSeconds(5);
        foreach (var wait in new[] { 5, 30, 120 })
        {
            await TickAsync(at);
            at = at.AddMinutes(wait + 1);
        }
        await TickAsync(at);
        var briefs = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        var asked = (await f.ThreadEventsAsync(briefs)).OfType<ApprovalRequested>().ShouldHaveSingleItem("precondition: the last try waits on a card");
        await SetJobsPausedAsync(w.Org, true);
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s =>
            {
                s.AsPerson(w.MemberA);
                s.Post.Url($"/api/threads/{briefs}/approvals/{asked.TurnId}/{asked.CallId}/grant");
                s.StatusCodeShouldBe(204);
            })));

        var stopped = await JobAsync(once.Id);
        (stopped.State, stopped.Run).ShouldBe((JobState.On, (JobRun?)null));
        stopped.Last.ShouldNotBeNull().Error.ShouldBe("The run didn't finish. Jobs are paused for everyone. It will be tried again after they are turned back on.");
        (await NoticesAsync()).Select(n => n.Text).ShouldBe([Opened("Defrost")]);

        await SetJobsPausedAsync(w.Org, false);
        f.Model.Script(Down());
        await TickAsync(at.AddMinutes(30));
        var done = await JobAsync(once.Id);
        (done.State, done.Last.ShouldNotBeNull().DueAt, done.Last.Error).ShouldBe((JobState.Done, T0, (string?)"It couldn't run after 5 tries, so it was posted as it was set."));
        (await NoticesAsync()).Select(n => n.Text).ShouldBe([Opened("Defrost"),
            "Defrost couldn't run after 5 tries, so here it is as you set it: Remind me to defrost the ham."]);
        (await TriggersAsync()).Select(t => t.Id).Distinct().Count().ShouldBe(5);
    }

    /// <summary>
    /// A reminder whose private chat is archived when its retry comes is paused, and its time has passed, so it cannot be resumed: the
    /// reason says it isn't run again, not "resume the job".
    /// </summary>
    [Fact]
    public async Task a_reminder_paused_at_a_retry_says_it_is_not_run_again()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var once = Once(w, T0);
        await InsertAsync(once);
        f.Model.Script(Down());
        await TickAsync(T0.AddSeconds(5));
        await ChangeRoomAsync(w.PrivateA, r => (r.ArchivedAt, r.ArchivedBy) = (T0.AddMinutes(1), w.MemberA));

        await TickAsync(T0.AddMinutes(6));

        var paused = await JobAsync(once.Id);
        (paused.State, paused.PausedWhy).ShouldBe((JobState.Paused,
            (string?)"Paused because its private chat is archived. A one-time job isn't run again; make a new one to run it."));
        JobChanges.Resume(paused, T0.AddMinutes(7)).Refusal.ShouldNotBeNull("precondition: a reminder whose time has passed can't be resumed");
    }

    /// <summary>
    /// A run whose turn posted, but whose end never reached the job (test-only: the turn's events as TurnWriter writes them, and no
    /// JobRunEnded), is closed by the lease with what the turn did, however old the run: posted, with no outage and no "didn't finish".
    /// Its run was claimed two days late (an old due time, a young claim), or was itself claimed longer ago than the bound. The bound is
    /// for turns still under way; an ended turn's own outcome decides.
    /// </summary>
    [Theory]
    [InlineData("claimed-late")]
    [InlineData("older-than-the-bound")]
    public async Task a_run_whose_turn_posted_and_whose_end_was_lost_is_closed_as_posted(string age)
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var briefs = await OpenBriefsChatAsync(w.MemberA, w.PrivateA);
        var due = T0.AddDays(-2);
        var claimed = age == "claimed-late" ? T0 : due;
        var job = Weekly(w);
        var trigger = Guid.NewGuid();
        var turn = TurnIds.ForTrigger(trigger, SkillWorld.Agent).Value;
        job.Run = new JobRun(Guid.NewGuid(), due, claimed, turn, null, ClaimedFirstAt: claimed);
        job.NextRunAt = JobTestData.NextMondayAt8NewYork;
        await InsertAsync(job);
        var startedAt = claimed.AddSeconds(3);
        await using (var session = Store.LightweightSession())
        {
            session.Events.Append(briefs,
                new MessagePosted(trigger, briefs, w.PrivateA, w.Org, AuthorKind.Job, job.Id.ToString(), "Summarise the week.", $"room:{w.PrivateA}",
                    [], [], claimed, null, Job: new JobPost(JobPart.Trigger, w.MemberA, job.Name)),
                new TurnQueued(turn, SkillWorld.Agent, trigger, TurnMode.Required),
                new TurnStarted(turn, w.MemberA, SkillWorld.Agent, trigger, At: startedAt, Audience: [w.MemberA],
                    InitiatedBy: [new Initiator(InitiatorKind.Job, job.Id.ToString())]),
                new TurnStepDecided(turn, 1, trigger, SkillWorld.Agent, "Here is your week.", [], new TokenUsage("fake", "m", 100, 20, null), [], startedAt),
                new TurnCompleted(turn));
            await session.SaveChangesAsync();
        }

        await TickAsync(claimed.AddMinutes(16) > T0 ? claimed.AddMinutes(16) : T0);

        var closed = await JobAsync(job.Id);
        closed.Run.ShouldBeNull();
        closed.Last.ShouldNotBeNull();
        (closed.Last.DueAt, closed.Last.RanAt, closed.Last.Outcome, closed.Last.Error).ShouldBe((due, startedAt, "posted", (string?)null));
        (await NoticesAsync()).ShouldBeEmpty();
        (await OutageAsync(w.MemberA)).ShouldBeNull();
    }

    // ---------------------------------------------------------------- An outage is not the job's fault

    [Fact]
    public async Task a_model_outage_posts_one_notice_for_three_jobs_and_one_working_again()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var briefs = await OpenBriefsChatAsync(w.MemberA, w.PrivateA);
        var jobs = new[] { Every(w, "*/10 * * * *", "First"), Every(w, "*/10 * * * *", "Second"), Every(w, "*/10 * * * *", "Third") };
        await InsertAsync(jobs);
        f.Model.Script(Down(), Down(), Down());

        await TickAsync(T0.AddSeconds(5));

        foreach (var job in jobs)
        {
            var failed = await JobAsync(job.Id);
            (failed.State, failed.FaultStreak, failed.Run).ShouldBe((JobState.On, 0, (JobRun?)null));
            (failed.Last.ShouldNotBeNull().Outcome, failed.Last.Error).ShouldBe(("failed", (string?)"The run didn't finish. The job runs again at its next time."));
        }
        var opened = (await NoticesAsync()).ShouldHaveSingleItem();
        opened.Text.ShouldBeOneOf(Opened("First"), Opened("Second"), Opened("Third"));
        (opened.ThreadId, opened.RoomId, opened.Job).ShouldBe((briefs, w.PrivateA, new JobPost(JobPart.Notice, w.MemberA, opened.Job!.Name)));
        opened.Scope.ShouldBe($"room:{w.PrivateA}");
        var outage = (await OutageAsync(w.MemberA)).ShouldNotBeNull();
        ShouldBeAround(outage.Since, T0.AddSeconds(5));
        outage.Jobs.Order().ShouldBe(jobs.Select(j => j.Id).Order());

        // The model is back: the next runs post, and the first of them says so, once.
        f.Model.Reply = _ => "All quiet.";
        await TickAsync(T0.AddMinutes(10).AddSeconds(5));

        foreach (var job in jobs) (await JobAsync(job.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("posted");
        var notices = await NoticesAsync();
        notices.Count.ShouldBe(2);
        notices[1].Text.ShouldBeOneOf(WorkingAgain("First"), WorkingAgain("Second"), WorkingAgain("Third"));
        notices[1].ThreadId.ShouldBe(briefs);
        var closed = (await OutageAsync(w.MemberA)).ShouldNotBeNull();
        (closed.Since, closed.Jobs.Count).ShouldBe(((DateTimeOffset?)null, 0));

        // Working runs after that say nothing more.
        await TickAsync(T0.AddMinutes(20).AddSeconds(5));
        (await NoticesAsync()).Count.ShouldBe(2);
    }

    /// <summary>
    /// One owner's two agents (two private chats, two models) fail at the same moment: each agent's outage is its own, told once in its
    /// own chat, naming its own job.
    /// </summary>
    [Fact]
    public async Task two_agents_failing_at_once_each_open_their_own_outage()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        await f.CreateAgentAsync(w.Admin, SkillWorld.OtherAgent, provider: "fake", displayName: "Other helper", soul: "# Other helper");
        var privateOther = await f.PrivateRoomAsync(w.MemberA, SkillWorld.OtherAgent);
        var first = Weekly(w, "First");
        var second = Weekly(w, "Second");
        second.Agent = SkillWorld.OtherAgent;
        await InsertAsync(first, second);
        f.Model.Script(Down(), Down());

        var tick = await TickAsync(T0.AddSeconds(5), exceptionsExpected: true);

        tick.MovedToErrorQueue.Envelopes().ShouldBeEmpty();
        var notices = await NoticesAsync();
        notices.Count.ShouldBe(2);
        notices.Single(n => n.RoomId == w.PrivateA).Text.ShouldBe(Opened("First"));
        notices.Single(n => n.RoomId == privateOther).Text.ShouldBe(Opened("Second"));
        (await OutageAsync(w.MemberA)).ShouldNotBeNull().Jobs.ShouldBe([first.Id]);
        (await OutageAsync(w.MemberA, SkillWorld.OtherAgent)).ShouldNotBeNull().Jobs.ShouldBe([second.Id]);
    }

    /// <summary>
    /// One agent's model is down for good and another's works, both every ten minutes. The failing agent's outage is told once, in its
    /// own chat; the other agent's working runs are not the ones that failed, so they never say "working again". When the failing job
    /// works again, its own chat says so, once.
    /// </summary>
    [Fact]
    public async Task one_agent_down_and_another_up_tell_the_outage_once_and_only_its_own_job_closes_it()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        await f.CreateAgentAsync(w.Admin, SkillWorld.OtherAgent, provider: "fake", displayName: "Other helper", soul: "# Other helper");
        await f.PrivateRoomAsync(w.MemberA, SkillWorld.OtherAgent);
        var down = Every(w, "*/10 * * * *", "Alpha", "Check the alpha page.");
        var up = Every(w, "*/10 * * * *", "Beta", "Check the beta page.");
        up.Agent = SkillWorld.OtherAgent;
        await InsertAsync(down, up);
        var alphaDown = true;
        f.Model.Reply = n =>
            alphaDown && f.Model.Calls[n - 1].Any(m => (m.Text ?? "").Contains("alpha page")) ? throw new InvalidOperationException("the model is down") : "All quiet.";

        for (var run = 0; run < 3; run++)
        {
            await TickAsync(T0.AddMinutes(10 * run).AddSeconds(5), exceptionsExpected: true);
            (await JobAsync(down.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("failed");
            (await JobAsync(up.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("posted");
        }

        var alphaChat = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        var opened = (await NoticesAsync()).ShouldHaveSingleItem();
        (opened.Text, opened.ThreadId).ShouldBe((Opened("Alpha"), alphaChat));

        alphaDown = false;
        await TickAsync(T0.AddMinutes(30).AddSeconds(5));
        var notices = await NoticesAsync();
        notices.Select(n => n.Text).ShouldBe([Opened("Alpha"), WorkingAgain("Alpha")]);
        notices[1].ThreadId.ShouldBe(alphaChat);
    }

    /// <summary>
    /// An outage that nothing closed (its only job, a reminder, ran out its ladder and is done) is not open for good: a week later the
    /// owner's next failure with that agent opens a new one, with its own notice and its own start.
    /// </summary>
    [Fact]
    public async Task an_outage_left_open_for_over_a_day_does_not_silence_the_next()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var once = Once(w, T0);
        await InsertAsync(once);
        f.Model.Script(Down(), Down(), Down(), Down());
        var at = T0.AddSeconds(5);
        foreach (var wait in new[] { 5, 30, 120 })
        {
            await TickAsync(at);
            at = at.AddMinutes(wait + 1);
        }
        await TickAsync(at);
        (await JobAsync(once.Id)).State.ShouldBe(JobState.Done, "precondition: the ladder ran out");
        (await OutageAsync(w.MemberA)).ShouldNotBeNull().Since.ShouldNotBeNull("precondition: nothing closed the outage");

        var weekly = Weekly(w);
        weekly.NextRunAt = JobTestData.NextMondayAt8NewYork;
        await InsertAsync(weekly);
        f.Model.Script(Down());
        await TickAsync(JobTestData.NextMondayAt8NewYork.AddSeconds(5));

        (await NoticesAsync()).Where(n => n.Text.StartsWith("Scheduled jobs here couldn't run")).Select(n => n.Text)
            .ShouldBe([Opened("Defrost"), Opened("Weekly summary")]);
        var reopened = (await OutageAsync(w.MemberA)).ShouldNotBeNull();
        ShouldBeAround(reopened.Since, JobTestData.NextMondayAt8NewYork.AddSeconds(5));
        reopened.Jobs.ShouldBe([weekly.Id]);
    }

    /// <summary>
    /// The outage is open for a job; that job's next run works, but by the time its end is handled its private chat is archived, or its
    /// owner has left it. The outage closes, and nothing is posted into a room the job may not post in.
    /// </summary>
    [Theory]
    [InlineData("archived")]
    [InlineData("owner-left")]
    public async Task working_again_is_never_posted_into_a_room_the_job_may_not_post_in(string change)
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var job = Weekly(w);
        await InsertAsync(job);
        f.Model.Script(Down());
        await TickAsync(T0.AddSeconds(5));
        (await NoticesAsync()).ShouldHaveSingleItem().Text.ShouldBe(Opened("Weekly summary"));

        // Its next run's turn worked (test-only: the run and its end, as TurnWriter would send it), and meanwhile the room changed.
        var turn = Guid.NewGuid();
        await using (var session = Store.LightweightSession())
        {
            var stored = (await session.LoadAsync<Job>(job.Id)).ShouldNotBeNull();
            stored.Run = new JobRun(Guid.NewGuid(), JobTestData.NextMondayAt8NewYork, JobTestData.NextMondayAt8NewYork, turn, null,
                ClaimedFirstAt: JobTestData.NextMondayAt8NewYork);
            session.Store(stored);
            await session.SaveChangesAsync();
        }
        await ChangeRoomAsync(w.PrivateA, r =>
        {
            if (change == "archived") (r.ArchivedAt, r.ArchivedBy) = (T0, w.MemberA);
            else r.People.Remove(w.MemberA);
        });
        f.ClockAt(JobTestData.NextMondayAt8NewYork.AddMinutes(1));

        await SendAsync(new JobRunEnded(job.Id, turn, JobEndings.Completed));

        (await JobAsync(job.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("posted");
        (await NoticesAsync()).Select(n => n.Text).ShouldBe([Opened("Weekly summary")]);
        (await OutageAsync(w.MemberA)).ShouldNotBeNull().Since.ShouldBeNull();
    }

    /// <summary>
    /// Two lost runs of one owner closed by the same tick, with no Briefs chat yet: the first close's outage write is held until the second
    /// has read that there is none and reached its own. The second loses its insert (and its new chat), and is tried again from the top,
    /// not dropped: both runs are closed by this tick, one outage is opened, and one notice is posted, in one chat.
    /// </summary>
    [Fact]
    public async Task two_lost_runs_closed_at_once_both_close_and_open_one_outage()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var first = Weekly(w, "First");
        var second = Weekly(w, "Second");
        foreach (var job in new[] { first, second })
        {
            job.Run = new JobRun(Guid.NewGuid(), T0, T0, null, null, ClaimedFirstAt: T0);
            job.NextRunAt = JobTestData.NextMondayAt8NewYork;
        }
        await InsertAsync(first, second);
        f.OutageGate.Arm();

        var tick = await TickAsync(T0.AddMinutes(16), exceptionsExpected: true);

        f.OutageGate.Held.ShouldBe(2, "both closes read no outage and reached their write");
        tick.Discarded.Envelopes().ShouldBeEmpty();
        tick.MovedToErrorQueue.Envelopes().ShouldBeEmpty();
        foreach (var id in new[] { first.Id, second.Id })
        {
            var closed = await JobAsync(id);
            (closed.Run, closed.Last.ShouldNotBeNull().Error).ShouldBe(((JobRun?)null, (string?)"The run didn't start. The job runs again at its next time."));
        }
        var briefs = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        var notice = (await NoticesAsync()).ShouldHaveSingleItem();
        notice.Text.ShouldBeOneOf(Opened("First"), Opened("Second"));
        notice.ThreadId.ShouldBe(briefs);
        await using (var q = Store.QuerySession())
            (await q.Query<ConversationThread>().Where(t => t.RoomId == w.PrivateA).ToListAsync()).ShouldHaveSingleItem().Id.ShouldBe(briefs);
        (await OutageAsync(w.MemberA)).ShouldNotBeNull().Jobs.Order().ShouldBe(new[] { first.Id, second.Id }.Order());
    }

    [Fact]
    public async Task a_model_outage_never_pauses_a_job()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var job = Every(w, "*/10 * * * *", "Price check");
        await InsertAsync(job);
        f.Model.Script(Down(), Down(), Down(), Down(), Down(), Down());

        for (var run = 0; run < 6; run++)
        {
            await TickAsync(T0.AddMinutes(10 * run).AddSeconds(5));
            var after = await JobAsync(job.Id);
            (after.State, after.PausedWhy, after.FaultStreak).ShouldBe((JobState.On, (string?)null, 0));
            after.Last.ShouldNotBeNull().Outcome.ShouldBe("failed");
        }
        f.Model.Calls.Count.ShouldBe(6);
        (await NoticesAsync()).ShouldHaveSingleItem().Text.ShouldBe(Opened("Price check"));
    }

    /// <summary>
    /// A job's turn interrupted by another job's turn: the first started and its runner was lost (seeded: a started turn with nothing
    /// running it), and the second job's run, an hour on, closes it as interrupted in its own start. The failure is the first job's, read
    /// from that turn's own stored initiator, so the notice names the job that failed, and the job that ran is the one that says it works
    /// again. (RunTurnHandler announces the interrupted turn live with the interrupting turn's context; only its thread, room and turn
    /// are used there.)
    /// </summary>
    [Fact]
    public async Task an_interrupted_job_turn_is_named_as_the_failure_not_the_turn_that_interrupted_it()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var briefs = await OpenBriefsChatAsync(w.MemberA, w.PrivateA);
        var interrupted = Weekly(w, "First");
        var trigger = Guid.NewGuid();
        var turn = TurnIds.ForTrigger(trigger, SkillWorld.Agent).Value;
        // Claimed recently, so the tick does not take it back: only the other job's start meets it.
        interrupted.Run = new JobRun(Guid.NewGuid(), T0, T0.AddMinutes(50), turn, null, ClaimedFirstAt: T0);
        interrupted.NextRunAt = JobTestData.NextMondayAt8NewYork;
        var runs = Weekly(w, "Second");
        await InsertAsync(interrupted, runs);
        await using (var session = Store.LightweightSession())
        {
            session.Events.Append(briefs,
                new MessagePosted(trigger, briefs, w.PrivateA, w.Org, AuthorKind.Job, interrupted.Id.ToString(), "Summarise the week.",
                    $"room:{w.PrivateA}", [], [], T0, null, Job: new JobPost(JobPart.Trigger, w.MemberA, interrupted.Name)),
                new TurnQueued(turn, SkillWorld.Agent, trigger, TurnMode.Required),
                new TurnStarted(turn, w.MemberA, SkillWorld.Agent, trigger, At: T0, Audience: [w.MemberA],
                    InitiatedBy: [new Initiator(InitiatorKind.Job, interrupted.Id.ToString())]));
            await session.SaveChangesAsync();
        }
        f.Model.Reply = _ => "Here is your week.";

        await TickAsync(T0.AddHours(1));

        (await f.ThreadEventsAsync(briefs)).OfType<TurnFailed>().ShouldHaveSingleItem().TurnId.ShouldBe(turn, "precondition: the second job's start interrupted it");
        var failed = await JobAsync(interrupted.Id);
        (failed.Run, failed.Last.ShouldNotBeNull().Outcome, failed.Last.Error).ShouldBe(
            ((JobRun?)null, "failed", (string?)"The run didn't finish. The job runs again at its next time."));
        (await JobAsync(runs.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("posted");
        // The job that ran was not one that failed, so it does not close the outage: it is still open, for the job that failed.
        (await NoticesAsync()).Select(n => n.Text).ShouldBe([Opened("First")]);
        (await OutageAsync(w.MemberA)).ShouldNotBeNull().Jobs.ShouldBe([interrupted.Id]);
        f.Model.Calls.Count.ShouldBe(1);
    }

    /// <summary>
    /// A job's turn stopped by the org's switch (its card was answered while jobs were paused for everyone): that is neither an
    /// outage nor the job's fault, so nothing is posted, and what comes next says the switch is on. A reminder is tried again after.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_job_turn_stopped_by_the_switch_posts_nothing_and_says_jobs_are_paused(bool once)
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: ["danger_tool"]);
        var job = once ? Once(w, T0) : Weekly(w);
        await InsertAsync(job);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));
        await TickAsync(T0.AddSeconds(5));
        var briefs = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        var asked = (await f.ThreadEventsAsync(briefs)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        await SetJobsPausedAsync(w.Org, true);

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s =>
            {
                s.AsPerson(w.MemberA);
                s.Post.Url($"/api/threads/{briefs}/approvals/{asked.TurnId}/{asked.CallId}/grant");
                s.StatusCodeShouldBe(204);
            })));

        (await f.ThreadEventsAsync(briefs)).OfType<TurnFailed>().ShouldHaveSingleItem().Reason
            .ShouldBe("Jobs are paused for everyone, so this run stopped before it finished.");
        var after = await JobAsync(job.Id);
        (after.State, after.Run, after.FaultStreak).ShouldBe((JobState.On, (JobRun?)null, 0));
        after.Last.ShouldNotBeNull();
        (after.Last.Outcome, after.Last.Error).ShouldBe(("failed", (string?)(once
            ? "The run didn't finish. Jobs are paused for everyone. It will be tried again after they are turned back on."
            : "The run didn't finish. Jobs are paused for everyone. The job runs again at its next time after they are turned back on.")));
        (await NoticesAsync()).ShouldBeEmpty();
        (await OutageAsync(w.MemberA)).ShouldBeNull();
        if (!once) return;

        // The reminder's retry waits for the switch: while it is on nothing is claimed, and once it is off the retry runs, once.
        after.Attempt.ShouldBe(1);
        (await TickAsync(T0.AddMinutes(30))).Sent.MessagesOf<ClaimJob>().ShouldBeEmpty();
        await SetJobsPausedAsync(w.Org, false);
        f.Model.Reply = _ => "Time to defrost the ham.";
        await TickAsync(T0.AddMinutes(31));
        var done = await JobAsync(job.Id);
        (done.State, done.Last.ShouldNotBeNull().DueAt, done.Last.Outcome).ShouldBe((JobState.Done, T0, "posted"));
        (await TriggersAsync()).Count.ShouldBe(2);
    }

    // ---------------------------------------------------------------- A one-shot whose time is still ahead

    /// <summary>
    /// A one-shot run now, before its own time, whose turn fails: it still has its time ahead, so it is neither done nor on its ladder,
    /// and its last run says it runs again then, never that it isn't run again.
    /// </summary>
    [Fact]
    public async Task a_run_now_of_a_one_shot_still_ahead_that_fails_says_it_runs_at_its_time()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var ahead = T0.AddDays(1);
        var once = Once(w, ahead);
        f.ClockAt(T0);
        JobChanges.RunNow(once, T0, orgPaused: false).Refusal.ShouldBeNull();
        await InsertAsync(once);
        f.Model.Script(Down());

        await SendAsync(new RunJob(once.Id, once.Run!.RunId));

        var after = await JobAsync(once.Id);
        (after.State, after.Run, after.Attempt, after.NextRunAt).ShouldBe((JobState.On, (JobRun?)null, 0, (DateTimeOffset?)ahead));
        (after.Last.ShouldNotBeNull().Outcome, after.Last.Error).ShouldBe(("failed", (string?)"The run didn't finish. The job runs again at its next time."));
    }

    /// <summary>
    /// The same sentence rule for a paused one-shot: still ahead, it runs once it is resumed; its time spent, it isn't run again (it
    /// cannot be resumed). Each run's turn fails while the job is paused.
    /// </summary>
    [Theory]
    [InlineData(true, "The run didn't finish. The job is paused. It runs again once it is resumed.")]
    [InlineData(false, "The run didn't finish. A one-time job isn't run again; make a new one to run it.")]
    public async Task a_paused_one_shots_failed_run_says_what_comes_next(bool stillAhead, string error)
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var once = Once(w, stillAhead ? T0.AddDays(1) : T0);
        var turn = Guid.NewGuid();
        once.Run = new JobRun(Guid.NewGuid(), T0, T0, turn, null, ClaimedFirstAt: T0);
        if (!stillAhead) once.NextRunAt = null;
        JobChanges.Pause(once, w.MemberA, "On holiday.").Refusal.ShouldBeNull();
        await InsertAsync(once);
        f.ClockAt(T0.AddMinutes(1));

        await SendAsync(new JobRunEnded(once.Id, turn, JobEndings.Failed));

        var after = await JobAsync(once.Id);
        (after.State, after.Run, after.Attempt).ShouldBe((JobState.Paused, (JobRun?)null, 0));
        (after.Last.ShouldNotBeNull().Outcome, after.Last.Error).ShouldBe(("failed", (string?)error));
    }

    /// <summary>A one-shot run now over the day's cap, before its own time: this run was skipped, and its own time is still to come.</summary>
    [Fact]
    public async Task a_run_now_of_a_one_shot_still_ahead_over_the_cap_says_this_run_was_skipped()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var ahead = T0.AddDays(1);
        var once = Once(w, ahead);
        (once.TokensToday, once.TokensDay) = (1_000_000, new DateOnly(2030, 11, 25));
        f.ClockAt(T0);
        JobChanges.RunNow(once, T0, orgPaused: false).Refusal.ShouldBeNull();
        await InsertAsync(once);

        await SendAsync(new RunJob(once.Id, once.Run!.RunId));

        var after = await JobAsync(once.Id);
        (after.State, after.NextRunAt).ShouldBe((JobState.On, (DateTimeOffset?)ahead));
        after.Last.ShouldNotBeNull().Error.ShouldBe("It's over today's budget of 1,000,000 tokens, so this run was skipped.");
        (await NoticesAsync()).ShouldHaveSingleItem().Text.ShouldBe("Defrost is over today's budget of 1,000,000 tokens, so this run was skipped.");
        f.Model.Calls.ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- A job's own faults

    /// <summary>
    /// The job's own fault: each run's private chat is archived between the run's post and its turn's start, and restored before the
    /// next run, so each run's turn never starts and the lease finds the chat archived. Five in a row pause the job with the reason; a run
    /// that works in between starts the count again. None of it is an outage.
    /// </summary>
    [Fact]
    public async Task five_own_faults_in_a_row_pause_the_job_with_the_reason()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        await OpenBriefsChatAsync(w.MemberA, w.PrivateA);
        var job = Every(w, "*/30 * * * *", "Price check");
        await InsertAsync(job);
        f.Model.Reply = _ => "All quiet.";
        const string archived = "The run didn't start. Its private chat is archived. If that is still so at its next time, the job is paused.";

        // A fault, then a run that works: the count starts again.
        await OwnFaultAsync(w, job, T0);
        (await JobAsync(job.Id)).FaultStreak.ShouldBe(1);
        await TickAsync(T0.AddMinutes(30).AddSeconds(5));
        var worked = await JobAsync(job.Id);
        (worked.Last.ShouldNotBeNull().Outcome, worked.FaultStreak).ShouldBe(("posted", 0));

        for (var fault = 1; fault <= 4; fault++)
        {
            await OwnFaultAsync(w, job, T0.AddMinutes(30 * (fault + 1)));
            var after = await JobAsync(job.Id);
            (after.State, after.FaultStreak, after.Last.ShouldNotBeNull().Error).ShouldBe((JobState.On, fault, (string?)archived));
        }

        await OwnFaultAsync(w, job, T0.AddMinutes(30 * 6));

        var paused = await JobAsync(job.Id);
        (paused.State, paused.PausedBy, paused.PausedWhy, paused.FaultStreak).ShouldBe((JobState.Paused, (Guid?)null,
            (string?)"Paused after 5 failures in a row: Its private chat is archived. It won't run unless it is resumed.", 5));
        paused.Last.ShouldNotBeNull().Error.ShouldBe("The run didn't start. Its private chat is archived. The job is paused. It runs again once it is resumed.");
        (await NoticesAsync()).ShouldBeEmpty();
        (await OutageAsync(w.MemberA)).ShouldBeNull();
        f.Model.Calls.Count.ShouldBe(1);
    }

    /// <summary>
    /// One own fault at <paramref name="due"/>: the run's commit waits while the room is archived, so its turn's start is skipped; the
    /// lease then closes the run with the chat still archived, and the chat is restored.
    /// </summary>
    private async Task OwnFaultAsync(SkillWorld w, Job job, DateTimeOffset due)
    {
        var held = f.CommitFailure.HoldNextCommit(u => u.UpdatesFor<Job>().Any(j => j.Id == job.Id && j.Run?.TurnId is not null));
        var ticking = TickAsync(due.AddSeconds(5));
        await held.Reached;
        await ChangeRoomAsync(w.PrivateA, r => (r.ArchivedAt, r.ArchivedBy) = (due, w.MemberA));
        held.Release();
        await ticking;
        await TickAsync(due.AddMinutes(16));
        await ChangeRoomAsync(w.PrivateA, r => (r.ArchivedAt, r.ArchivedBy) = (null, null));
    }

    // ---------------------------------------------------------------- Over the cap

    [Fact]
    public async Task the_budget_notice_comes_once_a_day()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var job = Every(w, "*/10 * * * *", "Price check");
        (job.TokensToday, job.TokensDay) = (1_000_000, new DateOnly(2030, 11, 25));
        await InsertAsync(job);
        const string skipped = "Price check is over today's budget of 1,000,000 tokens, so this run was skipped.";

        await TickAsync(T0.AddSeconds(5));
        await TickAsync(T0.AddMinutes(10).AddSeconds(5));
        (await JobAsync(job.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("over-budget");
        (await NoticesAsync()).Select(n => n.Text).ShouldBe([skipped]);

        // The owner's next day (00:05 in New York): the count starts afresh, and this run spends the whole day's budget.
        var tomorrow = new DateTimeOffset(2030, 11, 26, 5, 5, 0, TimeSpan.Zero);
        f.Model.Script(new FakeStep("All quiet.", InputTokens: 990_000, OutputTokens: 10_000));
        await TickAsync(tomorrow);
        var spent = await JobAsync(job.Id);
        (spent.Last.ShouldNotBeNull().Outcome, spent.TokensToday, spent.TokensDay).ShouldBe(("posted", 1_000_000L, (DateOnly?)new DateOnly(2030, 11, 26)));
        await TickAsync(tomorrow.AddMinutes(10));
        await TickAsync(tomorrow.AddMinutes(20));

        (await NoticesAsync()).Select(n => n.Text).ShouldBe([skipped, skipped]);
        f.Model.Calls.Count.ShouldBe(1);
        var briefs = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        (await NoticesAsync()).ShouldAllBe(n => n.ThreadId == briefs && n.Job!.Part == JobPart.Notice);
    }

    /// <summary>The once-a-day budget notice counts the owner's day: 18:00 and 20:00 in New York are one day there and two in UTC.</summary>
    [Fact]
    public async Task the_budget_notice_day_is_the_owners_not_utcs()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var job = Every(w, "0 */2 * * *", "Price check");
        var six = new DateTimeOffset(2030, 11, 25, 23, 0, 0, TimeSpan.Zero); // 18:00 on Monday in New York
        job.NextRunAt = six;
        (job.TokensToday, job.TokensDay) = (1_000_000, new DateOnly(2030, 11, 25));
        await InsertAsync(job);

        await TickAsync(six.AddSeconds(5));
        await TickAsync(six.AddHours(2).AddSeconds(5)); // 20:00 on Monday in New York, Tuesday in UTC

        (await JobAsync(job.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("over-budget");
        (await NoticesAsync()).ShouldHaveSingleItem().Text.ShouldBe("Price check is over today's budget of 1,000,000 tokens, so this run was skipped.");
    }

    [Fact]
    public async Task a_one_shots_budget_notice_says_it_did_not_run()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var once = Once(w, T0);
        (once.TokensToday, once.TokensDay) = (1_000_000, new DateOnly(2030, 11, 25));
        await InsertAsync(once);

        await TickAsync(T0.AddSeconds(5));

        (await JobAsync(once.Id)).State.ShouldBe(JobState.Done);
        (await NoticesAsync()).ShouldHaveSingleItem().Text.ShouldBe(
            "Defrost is over today's budget of 1,000,000 tokens, so it didn't run. A one-time job isn't run again; make a new one to run it.");
        f.Model.Calls.ShouldBeEmpty();
    }
}
