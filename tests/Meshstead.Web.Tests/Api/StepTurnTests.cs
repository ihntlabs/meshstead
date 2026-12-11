using Meshstead.Orgs;
using Meshstead.Messages;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Microsoft.Extensions.Logging.Abstractions;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A turn is a claim (<see cref="RunTurn"/>) and then decisions (<see cref="DecideNext"/>), each one message,
/// with the turn's state in the thread stream. Retries are scheduled messages; a watchdog (<see cref="CheckTurn"/>)
/// closes a turn whose next step never arrived.
/// </summary>
[Collection("meshstead")]
public class StepTurnTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static TimeSpan Lease => TurnSettings.Lease(TurnSettings.DefaultTimeout);
    private TurnSettings Settings => f.Host.Services.GetRequiredService<TurnSettings>();

    private async Task AppendAsync(Guid thread, params object[] events)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.Append(thread, events);
        await session.SaveChangesAsync();
    }

    private static Guid TurnFor(Guid trigger) => TurnIds.ForTrigger(trigger, "jules").Value;

    private async Task<TurnRecord> RecordAsync(Guid turn)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
    }

    private static TurnStepDecided Decided(Guid turn, Guid trigger, int step, DateTimeOffset at, params RequestedCall[] calls) =>
        new(turn, step, trigger, "jules", null, [.. calls], null, at);

    [Fact]
    public async Task a_turn_is_a_claim_then_a_decision()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Reply = _ => "hello";

        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.PJThread, "hi");

        tracked.Executed.MessagesOf<RunTurn>().Count(r => r.ThreadId == fam.PJThread).ShouldBe(1);
        tracked.Executed.MessagesOf<DecideNext>().Where(d => d.ThreadId == fam.PJThread).ShouldHaveSingleItem().Step.ShouldBe(1);
        // The watchdog is set at the claim, for when the lease runs out.
        var watchdog = tracked.Scheduled.Envelopes().Where(e => e.Message is CheckTurn { ThreadId: var t } && t == fam.PJThread).ShouldHaveSingleItem();
        watchdog.ScheduledTime.ShouldNotBeNull().ShouldBeGreaterThan(DateTimeOffset.UtcNow + Lease - TimeSpan.FromSeconds(30));

        var events = await f.ThreadEventsAsync(fam.PJThread);
        var tail = events.TakeLast(4).ToList();
        var started = tail[0].ShouldBeOfType<TurnStarted>();
        var decided = tail[1].ShouldBeOfType<TurnStepDecided>();
        decided.TurnId.ShouldBe(started.TurnId);
        decided.Step.ShouldBe(1);
        decided.Calls.ShouldBeEmpty();
        var posted = tail[2].ShouldBeOfType<MessagePosted>();
        posted.AuthorKind.ShouldBe(AuthorKind.Agent);
        posted.Text.ShouldBe("hello");
        tail[3].ShouldBe(new TurnCompleted(started.TurnId));
    }

    [Fact]
    public async Task usage_from_the_provider_is_recorded_on_the_step()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Script(new FakeStep("hi", InputTokens: 120, OutputTokens: 7, CachedInputTokens: 100));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hello");

        var decided = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnStepDecided>().ShouldHaveSingleItem();
        decided.Usage.ShouldBe(new TokenUsage("fake", "m", 120, 7, 100, CacheTtlSeconds: 300, CacheTier: "interactive"));
    }

    [Fact]
    public async Task usage_the_provider_did_not_report_is_null_not_zero()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Script(new FakeStep("hi"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hello");

        var decided = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnStepDecided>().ShouldHaveSingleItem();
        decided.Usage.ShouldBe(new TokenUsage("fake", "m", null, null, null));
    }

    [Fact]
    public async Task a_repeated_decision_for_a_finished_step_does_nothing()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");
        var turn = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnStarted>().Single().TurnId;

        await f.Host.InvokeMessageAndWaitAsync(new DecideNext(fam.PJThread, turn, 1));

        f.Model.Calls.Count.ShouldBe(1);
        (await f.AgentMessagesAsync(fam.PJThread)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_decision_for_a_closed_turn_does_nothing()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "hello?");
        await AppendAsync(fam.GThread,
            new TurnStarted(TurnFor(trigger), fam.Jeff, "jules", trigger, At: DateTimeOffset.UtcNow),
            new TurnFailed(TurnFor(trigger), "interrupted"));
        var before = (await f.ThreadEventsAsync(fam.GThread)).Count;

        await f.Host.InvokeMessageAndWaitAsync(new DecideNext(fam.GThread, TurnFor(trigger), 1));

        f.Model.Calls.ShouldBeEmpty();
        (await f.ThreadEventsAsync(fam.GThread)).Count.ShouldBe(before);
    }

    [Fact]
    public async Task a_transient_provider_error_is_retried_by_a_scheduled_message()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        // Far off, so the stored retry can't come due by itself mid-test; the test plays it.
        Settings.RetryDelays = [TimeSpan.FromHours(1)];
        f.Model.Script(new FakeStep(Throw: new HttpRequestException("boom")), new FakeStep("ok"));

        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.PJThread, "hi");

        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<TurnFailed>().ShouldBeEmpty();
        var retried = events.OfType<TurnStepRetried>().ShouldHaveSingleItem();
        retried.Step.ShouldBe(1);
        retried.Attempt.ShouldBe(1);
        (await RecordAsync(retried.TurnId)).Status.ShouldBe(TurnStatus.Started);
        var next = tracked.Scheduled.Envelopes().Where(e => e.Message is DecideNext).ShouldHaveSingleItem();
        var again = next.Message.ShouldBeOfType<DecideNext>();
        again.Step.ShouldBe(1);
        again.Attempt.ShouldBe(1);
        next.ScheduledTime.ShouldNotBeNull().ShouldBeInRange(DateTimeOffset.UtcNow.AddHours(1).AddSeconds(-10), DateTimeOffset.UtcNow.AddHours(1).AddSeconds(1));

        await tracked.PlayScheduledMessagesAsync(TurnTestData.TrackingTimeout);

        events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<TurnCompleted>().ShouldHaveSingleItem().TurnId.ShouldBe(retried.TurnId);
        f.Model.Calls.Count.ShouldBe(2);
        (await f.AgentMessagesAsync(fam.PJThread)).Select(m => m.Text).ShouldBe(["ok"]);
    }

    [Fact]
    public async Task a_retry_keeps_the_turn_inside_its_lease()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var now = DateTimeOffset.UtcNow;
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "hello?");
        // Started almost a lease ago, but a retry just now: the lease runs from the retry.
        await AppendAsync(fam.GThread,
            new TurnStarted(TurnFor(trigger), fam.Jeff, "jules", trigger, At: now - Lease + TimeSpan.FromSeconds(5)),
            new TurnStepRetried(TurnFor(trigger), 1, 1, "HttpRequestException: boom", now));

        var tracked = await f.Host.InvokeMessageAndWaitAsync(new CheckTurn(fam.GThread, TurnFor(trigger)));

        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnFailed>().ShouldBeEmpty();
        var again = tracked.Scheduled.Envelopes().Where(e => e.Message is CheckTurn).ShouldHaveSingleItem();
        // Due a whole lease after the retry, not five seconds after the start would have run out.
        again.ScheduledTime.ShouldNotBeNull().ShouldBeGreaterThan(now + Lease - TimeSpan.FromSeconds(1));

        // The same CheckTurn six seconds later, had there been no retry: the lease from the start is over.
        var other = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "hello?");
        await AppendAsync(fam.PJThread,
            new TurnStarted(TurnFor(other), fam.Jeff, "jules", other, At: now - Lease - TimeSpan.FromSeconds(1)));

        tracked = await f.Host.InvokeMessageAndWaitAsync(new CheckTurn(fam.PJThread, TurnFor(other)));

        (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnFailed>().ShouldHaveSingleItem()
            .ShouldBe(new TurnFailed(TurnFor(other), "interrupted"));
        tracked.Scheduled.Envelopes().ShouldAllBe(e => e.Message is Meshstead.Skills.ReviewSkills || e.Message is Meshstead.Memories.LearnFromChat, "nothing of the turn's is left to come");
    }

    [Fact]
    public void the_longest_retry_delay_plus_one_call_fits_the_lease() =>
        (ErrorDecisions.ProductionRetryDelays.Max() + TurnSettings.DefaultTimeout)
            .ShouldBeLessThan(TurnSettings.Lease(TurnSettings.DefaultTimeout));

    [Fact]
    public async Task retries_run_out_and_the_turn_fails_once()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        Settings.RetryDelays = [TimeSpan.FromHours(1)]; // played by the test, never due by itself
        f.Model.Script(new FakeStep(Throw: new HttpRequestException("boom")), new FakeStep(Throw: new HttpRequestException("boom again")));

        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.PJThread, "hi");
        await tracked.PlayScheduledMessagesAsync(TurnTestData.TrackingTimeout);

        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<TurnFailed>().ShouldHaveSingleItem();
        events.OfType<TurnStepRetried>().ShouldHaveSingleItem();
        f.Model.Calls.Count.ShouldBe(2);
        (await f.AgentMessagesAsync(fam.PJThread)).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_timeout_is_not_retried()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        Settings.RetryDelays = [TimeSpan.FromHours(1)];
        Settings.Timeout = TimeSpan.FromMilliseconds(200);
        f.Model.BlockNextCall(new TaskCompletionSource()); // never released
        // A real HTTP stack cancelled mid-call may surface as a transport error, which on its own would be
        // retried: the timeout must be recognised by whose token fired, not by the exception's type.
        f.Model.CancelledThrows = new IOException("The connection was aborted.");

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<TurnFailed>().ShouldHaveSingleItem().Reason.ShouldStartWith("timeout:");
        events.OfType<TurnStepRetried>().ShouldBeEmpty();
    }

    [Fact]
    public async Task the_lease_runs_from_the_last_step_not_the_start()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var now = DateTimeOffset.UtcNow;
        var triggerA = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "first");
        var triggerB = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "second");
        // Turn A started longer ago than a lease, but decided a step (waiting on a tool) just now.
        await AppendAsync(fam.GThread,
            new TurnStarted(TurnFor(triggerA), fam.Jeff, "jules", triggerA, At: now - Lease - TimeSpan.FromSeconds(1)),
            Decided(TurnFor(triggerA), triggerA, 1, now, new RequestedCall("c1", "some_tool", "{}")));

        var tracked = await f.Host.InvokeMessageAndWaitAsync(new RunTurn(fam.GThread, triggerB, "jules"));

        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnFailed>().ShouldBeEmpty();
        f.Model.Calls.ShouldBeEmpty();
        tracked.Scheduled.Envelopes().Where(e => e.Message is RunTurn).ShouldHaveSingleItem()
            .Message.ShouldBeOfType<RunTurn>().TriggerMessageId.ShouldBe(triggerB);
    }

    [Fact]
    public async Task the_watchdog_closes_a_turn_whose_step_never_came_back()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var long_ago = DateTimeOffset.UtcNow - Lease - TimeSpan.FromSeconds(1);
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "hello?");
        // A step asked for a tool a lease ago, and nothing has happened since.
        await AppendAsync(fam.GThread,
            new TurnStarted(TurnFor(trigger), fam.Jeff, "jules", trigger, At: long_ago),
            Decided(TurnFor(trigger), trigger, 1, long_ago, new RequestedCall("c1", "some_tool", "{}")));

        var tracked = await f.Host.InvokeMessageAndWaitAsync(new CheckTurn(fam.GThread, TurnFor(trigger)));

        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnFailed>().ShouldHaveSingleItem()
            .ShouldBe(new TurnFailed(TurnFor(trigger), "interrupted"));
        (await RecordAsync(TurnFor(trigger))).Status.ShouldBe(TurnStatus.Failed);
        await using (var q = f.Query())
            (await q.LoadAsync<ConversationThread>(fam.GThread))!.ActiveTurn.ShouldBeNull();
        tracked.Scheduled.Envelopes().ShouldAllBe(e => e.Message is Meshstead.Skills.ReviewSkills || e.Message is Meshstead.Memories.LearnFromChat, "nothing of the turn's is left to come");
    }

    [Fact]
    public async Task the_watchdog_leaves_a_live_turn_alone()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var long_ago = DateTimeOffset.UtcNow - Lease - TimeSpan.FromSeconds(1);

        // Finished: nothing to watch.
        var done = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "one");
        await AppendAsync(fam.GThread,
            new TurnStarted(TurnFor(done), fam.Jeff, "jules", done, At: long_ago),
            new TurnCompleted(TurnFor(done)));
        // Parked on an approval: waiting on a person is not a dead runner, however long it takes.
        var parked = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "two");
        await AppendAsync(fam.PJThread,
            new TurnStarted(TurnFor(parked), fam.Jeff, "jules", parked, At: long_ago),
            Decided(TurnFor(parked), parked, 1, long_ago, new RequestedCall("c1", "some_tool", "{}")),
            new TurnParked(TurnFor(parked), long_ago));
        var before = (await f.ThreadEventsAsync(fam.GThread)).Count + (await f.ThreadEventsAsync(fam.PJThread)).Count;

        var first = await f.Host.InvokeMessageAndWaitAsync(new CheckTurn(fam.GThread, TurnFor(done)));
        var second = await f.Host.InvokeMessageAndWaitAsync(new CheckTurn(fam.PJThread, TurnFor(parked)));

        ((await f.ThreadEventsAsync(fam.GThread)).Count + (await f.ThreadEventsAsync(fam.PJThread)).Count).ShouldBe(before);
        (await RecordAsync(TurnFor(parked))).Status.ShouldBe(TurnStatus.AwaitingApproval);
        first.Scheduled.Envelopes().ShouldBeEmpty();
        second.Scheduled.Envelopes().ShouldBeEmpty();

        // Running and inside its lease: left alone, and looked at again when the lease would end.
        var running = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "three");
        await AppendAsync(fam.GThread, new TurnStarted(TurnFor(running), fam.Jeff, "jules", running, At: DateTimeOffset.UtcNow));
        var third = await f.Host.InvokeMessageAndWaitAsync(new CheckTurn(fam.GThread, TurnFor(running)));
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnFailed>().ShouldBeEmpty();
        third.Scheduled.Envelopes().Where(e => e.Message is CheckTurn).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_repeat_for_a_parked_turn_does_nothing()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var long_ago = DateTimeOffset.UtcNow - Lease - TimeSpan.FromSeconds(1);
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "hello?");
        await AppendAsync(fam.GThread,
            new TurnStarted(TurnFor(trigger), fam.Jeff, "jules", trigger, At: long_ago),
            Decided(TurnFor(trigger), trigger, 1, long_ago, new RequestedCall("c1", "some_tool", "{}")),
            new TurnParked(TurnFor(trigger), long_ago));
        var before = (await f.ThreadEventsAsync(fam.GThread)).Count;

        var tracked = await f.Host.InvokeMessageAndWaitAsync(new RunTurn(fam.GThread, trigger, "jules"));

        // Not a second TurnStarted, not closed as interrupted, not retried: it waits for its approval.
        (await f.ThreadEventsAsync(fam.GThread)).Count.ShouldBe(before);
        (await RecordAsync(TurnFor(trigger))).Status.ShouldBe(TurnStatus.AwaitingApproval);
        f.Model.Calls.ShouldBeEmpty();
        tracked.Scheduled.Envelopes().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_parked_turn_does_not_hold_the_thread()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var long_ago = DateTimeOffset.UtcNow - Lease - TimeSpan.FromSeconds(1);
        var parked = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "first");
        var next = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "second");
        await AppendAsync(fam.GThread,
            new TurnStarted(TurnFor(parked), fam.Jeff, "jules", parked, At: long_ago),
            Decided(TurnFor(parked), parked, 1, long_ago, new RequestedCall("c1", "some_tool", "{}")),
            new TurnParked(TurnFor(parked), long_ago));

        await f.Host.InvokeMessageAndWaitAsync(new RunTurn(fam.GThread, next, "jules"));

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnFailed>().ShouldBeEmpty();
        events.OfType<TurnCompleted>().ShouldHaveSingleItem().TurnId.ShouldBe(TurnFor(next));
        (await RecordAsync(TurnFor(parked))).Status.ShouldBe(TurnStatus.AwaitingApproval);
    }

    [Fact]
    public async Task a_resume_takes_only_a_parked_turn_with_no_open_calls()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var now = DateTimeOffset.UtcNow;
        var writer = f.Host.Services.GetRequiredService<TurnWriter>();

        async Task<ClaimResult> ResumeAsync(Guid thread, Guid turn) =>
            await ThreadClaim.TakeAsync(writer, thread, turn, ClaimKind.Resume, null,
                w => { w.Stream.AppendOne(new TurnResumed(turn, DateTimeOffset.UtcNow)); return ValueTask.CompletedTask; },
                Settings, TimeProvider.System, NullLogger.Instance, CancellationToken.None);

        // Parked, and its one call has been answered: the turn takes its thread back.
        var ready = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "one");
        await AppendAsync(fam.GThread,
            new TurnStarted(TurnFor(ready), fam.Jeff, "jules", ready, At: now),
            Decided(TurnFor(ready), ready, 1, now, new RequestedCall("c1", "some_tool", "{}")),
            new TurnParked(TurnFor(ready), now),
            new ToolCallCompleted(TurnFor(ready), 1, "c1", ToolOutcome.Denied, "no", $"room:{fam.G}", false, now));
        (await ResumeAsync(fam.GThread, TurnFor(ready))).Outcome.ShouldBe(ClaimOutcome.Taken);
        (await RecordAsync(TurnFor(ready))).Status.ShouldBe(TurnStatus.Started);

        // Parked and still waiting on a call, or running: nothing to resume.
        var waiting = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "two");
        await AppendAsync(fam.PJThread,
            new TurnStarted(TurnFor(waiting), fam.Jeff, "jules", waiting, At: now),
            Decided(TurnFor(waiting), waiting, 1, now, new RequestedCall("c2", "some_tool", "{}")),
            new TurnParked(TurnFor(waiting), now));
        var before = (await f.ThreadEventsAsync(fam.PJThread)).Count;
        (await ResumeAsync(fam.PJThread, TurnFor(waiting))).Outcome.ShouldBe(ClaimOutcome.Done);
        (await ResumeAsync(fam.GThread, TurnFor(ready))).Outcome.ShouldBe(ClaimOutcome.Done); // Started now
        (await f.ThreadEventsAsync(fam.PJThread)).Count.ShouldBe(before);
    }

    // The thread hand-off: a turn that finds the thread busy waits in line, and the turn that frees the
    // thread hands it to the first in line at once. The scheduled retry is only a backstop.

    [Fact]
    public async Task a_waiting_turn_starts_when_the_thread_frees()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.CreateAgentAsync(fam.Jeff, id: "sage", provider: "fake", displayName: "Sage");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var room = (await s.LoadAsync<Room>(fam.G))!;
            room.Agents = ["jules", "sage"];
            s.Store(room);
            await s.SaveChangesAsync();
        }

        // One message, two turns: both RunTurns reach the thread's partition before the first turn's
        // decision does, so sage's claim always finds the thread busy.
        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.GThread, "@jules and @sage, thoughts?");

        var events = (await f.ThreadEventsAsync(fam.GThread)).ToList();
        var starts = events.OfType<TurnStarted>().ToList();
        starts.Select(x => x.Agent).ShouldBe(["jules", "sage"]);
        var second = starts[1].TurnId;
        // It went through the line, not around it.
        events.OfType<TurnWaiting>().ShouldHaveSingleItem().TurnId.ShouldBe(second);
        events.IndexOf(starts[1]).ShouldBeGreaterThan(events.IndexOf(new TurnCompleted(starts[0].TurnId)));
        events.OfType<TurnCompleted>().Select(c => c.TurnId).ShouldBe([starts[0].TurnId, second]);
        // Started inside the tracked session, with no scheduled message played: sage's RunTurn ran twice,
        // once to wait and once handed on.
        tracked.Executed.MessagesOf<RunTurn>().Count(r => r.Agent == "sage").ShouldBe(2);
        await using var q = f.Query();
        (await q.LoadAsync<ConversationThread>(fam.GThread))!.Waiting.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_parked_turn_hands_the_thread_on()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var now = DateTimeOffset.UtcNow;
        var a = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "first");
        var b = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "second");
        await AppendAsync(fam.GThread,
            new TurnStarted(TurnFor(a), fam.Jeff, "jules", a, At: now),
            Decided(TurnFor(a), a, 1, now, new RequestedCall("c1", "some_tool", "{}")),
            new TurnWaiting(TurnFor(b), b, "jules", TurnMode.Required, false, now));
        var writer = f.Host.Services.GetRequiredService<TurnWriter>();

        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _context =>
            await writer.WriteAsync(fam.GThread, TurnFor(a), _ => true,
                w => { w.Stream.AppendOne(new TurnParked(TurnFor(a), DateTimeOffset.UtcNow)); return ValueTask.CompletedTask; },
                CancellationToken.None)));

        tracked.Executed.MessagesOf<RunTurn>().ShouldHaveSingleItem().TriggerMessageId.ShouldBe(b);
        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnCompleted>().ShouldHaveSingleItem().TurnId.ShouldBe(TurnFor(b));
        (await RecordAsync(TurnFor(a))).Status.ShouldBe(TurnStatus.AwaitingApproval);
    }

    [Fact]
    public async Task a_skipped_turn_in_line_hands_the_thread_to_the_next()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var now = DateTimeOffset.UtcNow;
        var b = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "second");
        var c = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "third");
        // The thread is free; B was handed it and is about to be skipped, C waits behind it.
        await AppendAsync(fam.GThread,
            new TurnWaiting(TurnFor(b), b, "jules", TurnMode.Optional, false, now),
            new TurnWaiting(TurnFor(c), c, "jules", TurnMode.Required, false, now));
        var writer = f.Host.Services.GetRequiredService<TurnWriter>();

        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _context =>
            await writer.WriteAsync(fam.GThread, TurnFor(b), _ => true,
                w => { w.Stream.AppendOne(new TurnSkipped(TurnFor(b), "jules", b, "superseded")); return ValueTask.CompletedTask; },
                CancellationToken.None)));

        tracked.Executed.MessagesOf<RunTurn>().ShouldHaveSingleItem().TriggerMessageId.ShouldBe(c);
    }

    [Fact]
    public async Task writing_a_thread_without_a_turn_takes_the_lock_and_hands_on()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var now = DateTimeOffset.UtcNow;
        var b = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "second");
        var c = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "third");
        // The thread is free; B was handed it, C waits behind it. A write for the thread as a whole (no turn of its own, as an
        // archive's skips are) skips B: the thread is handed to C in the same commit, as any turn write would hand it.
        await AppendAsync(fam.GThread,
            new TurnWaiting(TurnFor(b), b, "jules", TurnMode.Required, false, now),
            new TurnWaiting(TurnFor(c), c, "jules", TurnMode.Required, false, now));
        var writer = f.Host.Services.GetRequiredService<TurnWriter>();
        var ran = false;
        TurnRecord? seen = null;
        await using var holder = f.Host.DocumentStore().LightweightSession();
        _ = await holder.Events.FetchForExclusiveWriting<ConversationThread>(fam.GThread);

        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _context =>
        {
            var write = writer.WriteThreadAsync(fam.GThread,
                w => { ran = true; seen = w.Record; w.Stream.AppendOne(new TurnSkipped(TurnFor(b), "jules", b, "room-archived")); return ValueTask.CompletedTask; },
                CancellationToken.None);
            // It waits for the thread's lock before it looks at the thread: nothing of the write has run while another holds it.
            await f.UntilWaitingOnLockAsync("the thread write to wait for the thread's lock", orDone: write);
            write.IsCompleted.ShouldBeFalse("the write waits for the thread's lock");
            ran.ShouldBeFalse("the write runs only once it has the lock");
            await holder.DisposeAsync(); // rolls back: the lock goes to the write
            (await write).ShouldBeTrue();
        }));

        tracked.Sent.MessagesOf<RunTurn>().ShouldHaveSingleItem().TriggerMessageId.ShouldBe(c);
        seen.ShouldBeNull("a thread write reads no turn's record");
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnSkipped>().ShouldHaveSingleItem().TurnId.ShouldBe(TurnFor(b));
    }

    /// <summary>A passed turn may have run tools (a listener that worked and stayed quiet, or one sent away): it is settled too, once.</summary>
    [Fact]
    public void settled_includes_a_passed_turn()
    {
        Guid passed = Guid.NewGuid(), completed = Guid.NewGuid(), failed = Guid.NewGuid(), skipped = Guid.NewGuid();

        TurnWriter.Settled([
            new TurnPassed(passed, "sent-away"), new TurnCompleted(completed), new TurnFailed(failed, "x"),
            new TurnSkipped(skipped, "jules", Guid.NewGuid(), "superseded"), new TurnPassed(passed),
        ]).ShouldBe([passed, completed, failed]);
    }

    [Fact]
    public async Task the_busy_backstop_waits_for_the_lease()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var a = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "first");
        var b = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "second");
        // A has been running for a minute: two of its three minutes are left.
        await AppendAsync(fam.GThread, new TurnStarted(TurnFor(a), fam.Jeff, "jules", a, At: DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1)));

        var tracked = await f.Host.InvokeMessageAndWaitAsync(new RunTurn(fam.GThread, b, "jules"));

        var due = tracked.Scheduled.Envelopes().Where(e => e.Message is RunTurn).ShouldHaveSingleItem().ScheduledTime.ShouldNotBeNull();
        var remaining = Lease - TimeSpan.FromMinutes(1);
        due.ShouldBeInRange(DateTimeOffset.UtcNow + remaining - TimeSpan.FromSeconds(10), DateTimeOffset.UtcNow + remaining + TimeSpan.FromSeconds(1));
        var waiting = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnWaiting>().ShouldHaveSingleItem();
        waiting.ShouldBe(new TurnWaiting(TurnFor(b), b, "jules", TurnMode.Required, false, waiting.At));
    }

    [Fact]
    public async Task a_turn_queues_once()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var a = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "first");
        var b = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "second");
        await AppendAsync(fam.GThread, new TurnStarted(TurnFor(a), fam.Jeff, "jules", a, At: DateTimeOffset.UtcNow));

        await f.Host.InvokeMessageAndWaitAsync(new RunTurn(fam.GThread, b, "jules"));
        await f.Host.InvokeMessageAndWaitAsync(new RunTurn(fam.GThread, b, "jules"));

        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnWaiting>().Count().ShouldBe(1);
        await using var q = f.Query();
        (await q.LoadAsync<ConversationThread>(fam.GThread))!.Waiting.Select(w => w.TurnId).ShouldBe([TurnFor(b)]);
        // Waiting makes no turn record: B still reads as a turn that has not begun.
        (await q.LoadAsync<TurnRecord>(TurnFor(b))).ShouldBeNull();
    }

    [Fact]
    public async Task a_waiting_turn_that_cannot_run_hands_on()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var now = DateTimeOffset.UtcNow;
        var a = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "first");
        var gone = Guid.NewGuid(); // B's trigger message no longer exists
        var c = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "third");
        await AppendAsync(fam.GThread,
            new TurnStarted(TurnFor(a), fam.Jeff, "jules", a, At: now),
            new TurnWaiting(TurnFor(gone), gone, "jules", TurnMode.Required, false, now),
            new TurnWaiting(TurnFor(c), c, "jules", TurnMode.Required, false, now));
        var writer = f.Host.Services.GetRequiredService<TurnWriter>();

        // A ends: the thread goes to B, which can't run, and must go straight on to C.
        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _context =>
            await writer.WriteAsync(fam.GThread, TurnFor(a), _ => true,
                w => { w.Stream.AppendOne(new TurnCompleted(TurnFor(a))); return ValueTask.CompletedTask; },
                CancellationToken.None)));

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnSkipped>().ShouldHaveSingleItem().ShouldBe(new TurnSkipped(TurnFor(gone), "jules", gone, "cannot-run"));
        tracked.Executed.MessagesOf<RunTurn>().Select(r => r.TriggerMessageId).ShouldBe([gone, c]);
        events.OfType<TurnCompleted>().Select(e => e.TurnId).ShouldBe([TurnFor(a), TurnFor(c)]);
        await using var q = f.Query();
        (await q.LoadAsync<ConversationThread>(fam.GThread))!.Waiting.ShouldBeEmpty();
    }

    /// <summary>An org snapshot source whose database call fails, as a dropped connection would.</summary>
    private sealed class BrokenSnapshots : IOrgSnapshotSource
    {
        public Task<OrgSnapshot> GetAsync(OrgId org, CancellationToken ct) =>
            throw new InvalidOperationException("Connection is not open");
    }

    [Fact]
    public async Task a_database_fault_while_loading_a_step_is_not_a_failed_turn()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var trigger = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "hello?");
        await AppendAsync(fam.PJThread, new TurnStarted(TurnFor(trigger), fam.Jeff, "jules", trigger, At: DateTimeOffset.UtcNow));
        var services = f.Host.Services;
        await using var scope = services.CreateAsyncScope();

        // The fault is the message's to retry (Wolverine's error policy), not the turn's to fail for good.
        await Should.ThrowAsync<InvalidOperationException>(() => DecideNextHandler.Handle(
            new DecideNext(fam.PJThread, TurnFor(trigger), 1),
            services.GetRequiredService<IDocumentStore>(), new BrokenSnapshots(),
            scope.ServiceProvider.GetRequiredService<IConversationReader>(),
            services.GetRequiredService<IAgentChatClientFactory>(), services.GetRequiredService<IToolCatalog>(), services.GetRequiredService<ITurnNotifier>(),
            services.GetRequiredService<TurnWriter>(), Settings, services.GetRequiredService<CompactionSettings>(),
            services.GetRequiredService<ContextWindows>(), services.GetServices<Meshstead.Secrets.IKnownSecrets>(), services.GetRequiredService<Meshstead.Skills.IBundledSkills>(), services.GetRequiredService<Meshstead.Memories.IEmbedder>(), services.GetRequiredService<Meshstead.Memories.TurnQueryEmbeddings>(), TimeProvider.System, new Wolverine.Envelope(),
            NullLogger<DecideNext>.Instance, CancellationToken.None));

        (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnFailed>().ShouldBeEmpty();
        (await RecordAsync(TurnFor(trigger))).Status.ShouldBe(TurnStatus.Started);
    }

    /// <summary>A provider directory whose database call fails, as a dropped connection would.</summary>
    private sealed class BrokenProviders : IAgentChatClientFactory
    {
        public Task<bool> HasProviderAsync(string provider, CancellationToken ct) => throw new InvalidOperationException("Connection is not open");
        public Task<Microsoft.Extensions.AI.IChatClient> CreateAsync(Meshstead.Agents.AgentDefinition agent, CancellationToken ct) =>
            throw new InvalidOperationException("Connection is not open");
        public Task<ProviderModels> ListModelsAsync(string provider, CancellationToken ct) => throw new InvalidOperationException("Connection is not open");
        public Task<int?> ContextWindowAsync(string provider, string model, CancellationToken ct) => throw new InvalidOperationException("Connection is not open");
    }

    [Fact]
    public async Task a_database_fault_while_finding_the_provider_is_not_a_failed_turn()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var trigger = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "hello?");
        await AppendAsync(fam.PJThread, new TurnStarted(TurnFor(trigger), fam.Jeff, "jules", trigger, At: DateTimeOffset.UtcNow));
        var services = f.Host.Services;
        await using var scope = services.CreateAsyncScope();

        // Providers are looked up in the database now; that lookup failing is the message's to retry.
        await Should.ThrowAsync<InvalidOperationException>(() => DecideNextHandler.Handle(
            new DecideNext(fam.PJThread, TurnFor(trigger), 1),
            services.GetRequiredService<IDocumentStore>(), scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>(),
            scope.ServiceProvider.GetRequiredService<IConversationReader>(),
            new BrokenProviders(), services.GetRequiredService<IToolCatalog>(), services.GetRequiredService<ITurnNotifier>(),
            services.GetRequiredService<TurnWriter>(), Settings, services.GetRequiredService<CompactionSettings>(),
            services.GetRequiredService<ContextWindows>(), services.GetServices<Meshstead.Secrets.IKnownSecrets>(), services.GetRequiredService<Meshstead.Skills.IBundledSkills>(), services.GetRequiredService<Meshstead.Memories.IEmbedder>(), services.GetRequiredService<Meshstead.Memories.TurnQueryEmbeddings>(), TimeProvider.System, new Wolverine.Envelope(),
            NullLogger<DecideNext>.Instance, CancellationToken.None));

        (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnFailed>().ShouldBeEmpty();
        (await RecordAsync(TurnFor(trigger))).Status.ShouldBe(TurnStatus.Started);
    }

    public static TheoryData<string> ThreadMessages => new() { nameof(RunTurn), nameof(DecideNext), nameof(CompactThread), nameof(CheckTurn), nameof(ToolExecuted), nameof(ToolApprovalNeeded), nameof(ResumeTurn), nameof(ExpireApproval) };

    private static Meshstead.Messages.IThreadMessage For(string type, Guid thread) => type switch
    {
        nameof(RunTurn) => new RunTurn(thread, Guid.NewGuid(), "jules"),
        nameof(DecideNext) => new DecideNext(thread, Guid.NewGuid(), 1),
        nameof(CompactThread) => new CompactThread(thread, Guid.NewGuid(), 1),
        nameof(CheckTurn) => new CheckTurn(thread, Guid.NewGuid()),
        nameof(ToolExecuted) => new ToolExecuted(thread, Guid.NewGuid(), 1, "c1", ToolOutcome.Succeeded, "", "", false),
        nameof(ToolApprovalNeeded) => new ToolApprovalNeeded(thread, Guid.NewGuid(), 1, "c1", "why", ""),
        nameof(ResumeTurn) => new ResumeTurn(thread, Guid.NewGuid()),
        nameof(ExpireApproval) => new ExpireApproval(thread, Guid.NewGuid(), "c1"),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    [Theory]
    [MemberData(nameof(ThreadMessages))]
    public void every_thread_message_goes_to_the_threads_partition(string type)
    {
        var runtime = f.Host.GetRuntime();
        var thread = Guid.NewGuid();
        Uri DestinationOf(object message) =>
            runtime.RoutingFor(message.GetType()).RouteForPublish(message, null).ShouldHaveSingleItem().Destination.ShouldNotBeNull();

        var one = DestinationOf(For(type, thread));
        one.Scheme.ShouldBe("local");
        one.Host.ShouldStartWith("turns");
        DestinationOf(For(type, thread)).ShouldBe(one);
        // Keyed by thread: many threads spread over the partitions.
        Enumerable.Range(0, 64).Select(_ => DestinationOf(For(type, Guid.NewGuid()))).Distinct().Count().ShouldBeGreaterThan(1);
    }

    // A job's turn (scheduling S1, Task 2): what it is offered, and the reply that says it has nothing to say.

    private static List<string> OfferedNames(IList<Microsoft.Extensions.AI.AITool> tools) => [.. tools.Select(t => t.Name)];

    [Fact]
    public async Task a_job_turn_is_not_offered_job_or_skill_management()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: ["echo_tool", Meshstead.Skills.SkillTools.View, Meshstead.Skills.SkillTools.Manage]);
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA);
        f.Model.Script(new FakeStep("done"), new FakeStep("done"));

        await f.PostJobTriggerAsync(thread, w.MemberA, Guid.NewGuid(), "Summarise the week.", agent: SkillWorld.Agent);
        // Control: the owner's own message in the same chat is offered every tool.
        await f.PostAndWaitAsync(w.MemberA, thread, "and now this");

        f.Model.OfferedTools.Count.ShouldBe(2);
        OfferedNames(f.Model.OfferedTools[0]).ShouldBe(["artifact_read", "echo_tool", "react_to_message", "skill_view"], ignoreOrder: true);
        OfferedNames(f.Model.OfferedTools[1]).ShouldBe(["artifact_read", "echo_tool", "react_to_message", "skill_manage", "skill_view"], ignoreOrder: true);
    }

    [Fact]
    public async Task a_turn_whose_job_initiator_is_malformed_is_not_offered_skill_management()
    {
        // The turn stored a job initiator whose id is not a job's: it is still a job's turn, never a person's.
        var w = await f.SkillWorldAsync(provider: "fake", tools: ["echo_tool", Meshstead.Skills.SkillTools.View, Meshstead.Skills.SkillTools.Manage]);
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA);
        var trigger = Guid.NewGuid();
        var turn = TurnIds.ForTrigger(trigger, SkillWorld.Agent).Value;
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var chat = (await session.LoadAsync<ConversationThread>(thread))!;
            var now = DateTimeOffset.UtcNow;
            session.Events.Append(thread,
                new MessagePosted(trigger, thread, chat.RoomId, chat.OrgId, AuthorKind.Job, Guid.NewGuid().ToString(), "Tidy up.", $"room:{chat.RoomId}",
                    now, null, Job: new JobPost(JobPart.Trigger, w.MemberA, "Weekly summary")),
                new TurnStarted(turn, w.MemberA, SkillWorld.Agent, trigger, At: now, Audience: [w.MemberA],
                    InitiatedBy: [new Initiator(InitiatorKind.Job, "not-a-job-id")]));
            await session.SaveChangesAsync();
        }
        f.Model.Script(new FakeStep("done"));

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).SendMessageAndWaitAsync(new DecideNext(thread, turn, 1));

        OfferedNames(f.Model.OfferedTools.ShouldHaveSingleItem()).ShouldBe(["artifact_read", "echo_tool", "react_to_message", "skill_view"], ignoreOrder: true);
    }

    [Theory]
    [InlineData("[SILENT]", true)]
    [InlineData("[SILENT]\n", true)]
    [InlineData("[SILENT] x", false)]
    [InlineData("ok [SILENT]", false)]
    public async Task a_silent_job_reply_posts_nothing_and_passes(string reply, bool silent)
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA);
        f.Model.Reply = _ => reply;

        await f.PostJobTriggerAsync(thread, w.MemberA, Guid.NewGuid(), "Tell me if anything changed.", agent: SkillWorld.Agent);

        var events = await f.ThreadEventsAsync(thread);
        if (silent)
        {
            (await f.AgentMessagesAsync(thread)).ShouldBeEmpty();
            events.OfType<TurnPassed>().ShouldHaveSingleItem().Reason.ShouldBe("silent");
            events.OfType<TurnCompleted>().ShouldBeEmpty();
        }
        else
        {
            (await f.AgentMessagesAsync(thread)).ShouldHaveSingleItem().Text.ShouldBe(reply);
            events.OfType<TurnPassed>().ShouldBeEmpty();
            events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        }
    }

    [Fact]
    public async Task a_persons_turn_that_replies_silent_posts_it()
    {
        // The rule is a job's: a person's turn is never told it, and its reply is posted as it is.
        var w = await f.SkillWorldAsync(provider: "fake");
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA);
        f.Model.Reply = _ => "[SILENT]";

        await f.PostAndWaitAsync(w.MemberA, thread, "say [SILENT]");

        (await f.AgentMessagesAsync(thread)).ShouldHaveSingleItem().Text.ShouldBe("[SILENT]");
        (await f.ThreadEventsAsync(thread)).OfType<TurnPassed>().ShouldBeEmpty();
    }
}
