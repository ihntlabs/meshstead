using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A turn claims its thread under the thread stream's lock. These invoke RunTurn directly, which
/// bypasses the partitioned queue: what they show holds without the queue's ordering.
/// </summary>
[Collection("meshstead")]
public class TurnClaimTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static TimeSpan Lease => TurnSettings.Lease(TurnSettings.DefaultTimeout);

    private async Task AppendAsync(Guid thread, params object[] events)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.Append(thread, events);
        await session.SaveChangesAsync();
    }

    private static Guid TurnFor(Guid trigger) => TurnIds.ForTrigger(trigger, "jules").Value;

    [Fact]
    public async Task a_second_turn_waits_while_another_is_running()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var triggerA = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "first");
        var triggerB = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "second");
        // Turn A is running right now (on this node or another): started, not ended, well inside its lease.
        await AppendAsync(fam.GThread, new TurnStarted(TurnFor(triggerA), fam.Jeff, "jules", triggerA, At: DateTimeOffset.UtcNow));

        var tracked = await f.Host.InvokeMessageAndWaitAsync(new RunTurn(fam.GThread, triggerB, "jules"));

        f.Model.Calls.ShouldBeEmpty();
        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnStarted>().ShouldNotContain(s => s.TurnId == TurnFor(triggerB));
        // Turn A is left alone: waiting never closes the turn it waits for.
        events.OfType<TurnFailed>().ShouldBeEmpty();
        await using (var q = f.Query())
            (await q.LoadAsync<TurnRecord>(TurnFor(triggerA))).ShouldNotBeNull().Status.ShouldBe(TurnStatus.Started);
        var retry = tracked.Scheduled.Envelopes().ShouldHaveSingleItem();
        retry.Message.ShouldBeOfType<RunTurn>().TriggerMessageId.ShouldBe(triggerB);
        // A backstop at the end of A's lease: A hands the thread on the moment it ends.
        retry.ScheduledTime.ShouldNotBeNull().ShouldBeInRange(DateTimeOffset.UtcNow + Lease - TimeSpan.FromSeconds(10), DateTimeOffset.UtcNow + Lease + TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task a_stale_active_turn_is_closed_and_the_next_one_runs()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var triggerA = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "first");
        var triggerB = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "second");
        // Turn A started longer ago than any turn may run: its runner is gone.
        await AppendAsync(fam.GThread, new TurnStarted(TurnFor(triggerA), fam.Jeff, "jules", triggerA,
            At: DateTimeOffset.UtcNow - Lease - TimeSpan.FromSeconds(1)));

        await f.Host.InvokeMessageAndWaitAsync(new RunTurn(fam.GThread, triggerB, "jules"));

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnFailed>().ShouldHaveSingleItem().ShouldBe(new TurnFailed(TurnFor(triggerA), "interrupted"));
        events.OfType<TurnCompleted>().ShouldHaveSingleItem().TurnId.ShouldBe(TurnFor(triggerB));
        f.Model.Calls.Count.ShouldBe(1);
        await using var q = f.Query();
        (await q.LoadAsync<ConversationThread>(fam.GThread))!.ActiveTurn.ShouldBeNull();
    }

    [Fact]
    public async Task a_repeat_of_a_running_turn_waits_out_the_lease()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "hello?");
        // The same turn is still running somewhere: a redelivery must not close it under its runner.
        await AppendAsync(fam.GThread, new TurnStarted(TurnFor(trigger), fam.Jeff, "jules", trigger, At: DateTimeOffset.UtcNow));

        var tracked = await f.Host.InvokeMessageAndWaitAsync(new RunTurn(fam.GThread, trigger, "jules"));

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnFailed>().ShouldBeEmpty();
        events.OfType<TurnStarted>().Count().ShouldBe(1);
        f.Model.Calls.ShouldBeEmpty();
        var retry = tracked.Scheduled.Envelopes().ShouldHaveSingleItem();
        retry.Message.ShouldBeOfType<RunTurn>().TriggerMessageId.ShouldBe(trigger);
        // It comes back when the lease has run out, not before.
        retry.ScheduledTime.ShouldNotBeNull().ShouldBeGreaterThan(DateTimeOffset.UtcNow + Lease - TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task a_turn_started_before_this_change_has_no_time_and_counts_as_expired()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "hello?");
        await AppendAsync(fam.GThread, new TurnStarted(TurnFor(trigger), fam.Jeff, "jules", trigger)); // At: null

        var tracked = await f.Host.InvokeMessageAndWaitAsync(new RunTurn(fam.GThread, trigger, "jules"));

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnFailed>().ShouldHaveSingleItem().ShouldBe(new TurnFailed(TurnFor(trigger), "interrupted"));
        f.Model.Calls.ShouldBeEmpty();
        tracked.Scheduled.Envelopes().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_turn_left_running_before_turn_records_existed_is_closed_not_rerun()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "hello?");
        await AppendAsync(fam.GThread, new TurnStarted(TurnFor(trigger), fam.Jeff, "jules", trigger));
        // Data from before this change: the thread names the turn active, but it has no TurnRecord.
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Delete<TurnRecord>(TurnFor(trigger));
            await session.SaveChangesAsync();
        }

        await f.Host.InvokeMessageAndWaitAsync(new RunTurn(fam.GThread, trigger, "jules"));

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnFailed>().ShouldHaveSingleItem().ShouldBe(new TurnFailed(TurnFor(trigger), "interrupted"));
        events.OfType<TurnStarted>().Count().ShouldBe(1);
        f.Model.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task each_turn_event_lands_on_the_turn_record()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        var started = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().ShouldHaveSingleItem();
        started.At.ShouldNotBeNull();
        await using var q = f.Query();
        var record = (await q.LoadAsync<TurnRecord>(started.TurnId)).ShouldNotBeNull();
        record.ThreadId.ShouldBe(fam.GThread);
        record.Agent.ShouldBe("jules");
        record.Status.ShouldBe(TurnStatus.Completed);
        record.StartedAt.ShouldBe(started.At);
        record.Mode.ShouldBe(TurnMode.Required);
    }

    [Fact]
    public async Task idempotency_is_scoped_to_the_turn()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var triggerX = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "in G");
        var triggerY = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "in PJ");
        TurnFor(triggerY).ShouldNotBe(TurnFor(triggerX));
        // Thread X already answered turn T.
        await AppendAsync(fam.GThread,
            new TurnStarted(TurnFor(triggerX), fam.Jeff, "jules", triggerX, At: DateTimeOffset.UtcNow),
            new TurnCompleted(TurnFor(triggerX)));

        // Same agent, same speaker, another thread and another turn id: it runs.
        await f.Host.InvokeMessageAndWaitAsync(new RunTurn(fam.PJThread, triggerY, "jules"));
        f.Model.Calls.Count.ShouldBe(1);
        (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnCompleted>().ShouldHaveSingleItem().TurnId.ShouldBe(TurnFor(triggerY));

        // The completed one, again: nothing.
        await f.Host.InvokeMessageAndWaitAsync(new RunTurn(fam.GThread, triggerX, "jules"));
        f.Model.Calls.Count.ShouldBe(1);
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().Count().ShouldBe(1);
    }
}
