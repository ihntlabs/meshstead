using JasperFx.Events;
using Marten;
using Porchlight.Rooms;
using Porchlight.Turns;
using Wolverine.Tracking;

namespace Porchlight.Web.Tests.Api;

/// <summary>
/// A finished reply survives a lock conflict on the thread stream. Another writer holds the stream's
/// exclusive lock while the model's answer arrives, so the turn's commit collides with it; the turn
/// must retry the commit rather than discard the reply as a failed turn.
/// </summary>
[Collection("porchlight")]
public class TurnCommitRetryTests(PorchlightFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>The delays list the handler is given. Reading one means an attempt failed and a retry is about to wait.</summary>
    private sealed class WatchedDelays(int count, TimeSpan each) : IReadOnlyList<TimeSpan>
    {
        private int _reads;
        public int Reads => Volatile.Read(ref _reads);
        public int Count => count;
        public TimeSpan this[int index] { get { Interlocked.Increment(ref _reads); return each; } }
        public IEnumerator<TimeSpan> GetEnumerator() => Enumerable.Repeat(each, count).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for {what}.");
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// Runs the turn, parks it at the model, takes the thread stream's exclusive lock, and lets the model
    /// answer so the commit meets the held lock. Returns the lock holder (still open) and the running turn.
    /// </summary>
    private async Task<(IDocumentSession Holder, IEventStream<ConversationThread> Stream, Task Turn)> RunIntoHeldLockAsync(Guid thread, Guid trigger, string mode = "required")
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.BlockNextCall(gate);
        var calls = f.Model.Calls.Count;
        var turn = Task.Run(() => f.Host.InvokeMessageAndWaitAsync(new RunTurn(thread, trigger, "jules",
            mode == "optional" ? TurnMode.Optional : TurnMode.Required), 30_000));
        await UntilAsync(() => f.Model.Calls.Count == calls + 1, "the model call");

        var holder = f.Host.DocumentStore().LightweightSession();
        var stream = await holder.Events.FetchForExclusiveWriting<ConversationThread>(thread);
        gate.SetResult();
        return (holder, stream, turn);
    }

    [Fact]
    public async Task a_reply_finished_while_the_thread_is_locked_is_still_posted()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "hello?");
        var delays = new WatchedDelays(50, TimeSpan.FromMilliseconds(50));
        f.Host.Services.GetRequiredService<TurnSettings>().CommitDelays = delays;
        f.Model.Reply = _ => "worth waiting for";

        var (holder, _, turn) = await RunIntoHeldLockAsync(fam.GThread, trigger);
        await using (holder)
        {
            // The commit has collided with the lock at least once; only now does the other writer let go.
            await UntilAsync(() => delays.Reads > 0, "the first lock conflict");
            turn.IsCompleted.ShouldBeFalse();
        }
        await turn;

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnFailed>().ShouldBeEmpty();
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        (await f.AgentMessagesAsync(fam.GThread)).Select(m => m.Text).ShouldBe(["worth waiting for"]);
    }

    [Fact]
    public async Task a_reply_that_cannot_be_saved_fails_the_turn_and_is_not_posted()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "hello?");
        var delays = new WatchedDelays(2, TimeSpan.FromMilliseconds(10));
        f.Host.Services.GetRequiredService<TurnSettings>().CommitDelays = delays;
        f.Model.Reply = _ => "never saved";

        var (holder, _, turn) = await RunIntoHeldLockAsync(fam.GThread, trigger);
        await using (holder)
        {
            // Every attempt collides while the lock is held. Recording the failure needs the lock too, so the
            // other writer lets go only after the last attempt has timed out (one command timeout after the
            // last retry began waiting) and before that failure write gives up.
            await UntilAsync(() => delays.Reads == 2, "the last retry");
            await Task.Delay(PorchlightFixture.CommandTimeout + TimeSpan.FromMilliseconds(700));
        }
        await turn;

        delays.Reads.ShouldBe(2);
        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnFailed>().ShouldHaveSingleItem().Reason.ShouldBe("could not save the reply");
        events.OfType<TurnCompleted>().ShouldBeEmpty();
        (await f.AgentMessagesAsync(fam.GThread)).ShouldBeEmpty();
    }

    [Fact]
    public async Task an_optional_reply_is_dropped_if_the_agent_was_sent_away_while_its_commit_waited()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi"); // jules is now listening
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "how about 4?");
        await using (var queue = f.Host.DocumentStore().LightweightSession())
        {
            // As posting would have queued it: this trigger is the newest message jules is to look at.
            queue.Events.Append(fam.GThread, new TurnQueued(TurnIds.ForTrigger(trigger, "jules").Value, "jules", trigger, TurnMode.Optional));
            await queue.SaveChangesAsync();
        }
        var delays = new WatchedDelays(50, TimeSpan.FromMilliseconds(50));
        f.Host.Services.GetRequiredService<TurnSettings>().CommitDelays = delays;
        f.Model.SendMessage = _ => "4 works";

        var (holder, stream, turn) = await RunIntoHeldLockAsync(fam.GThread, trigger, "optional");
        await using (holder)
        {
            await UntilAsync(() => delays.Reads > 0, "the first lock conflict");
            // The send-away lands while the reply waits for the lock: the retry must see it.
            stream.AppendOne(new AgentDisengaged("jules", DisengageReason.Dismissed, fam.Amanda, DateTimeOffset.UtcNow));
            await holder.SaveChangesAsync();
        }
        await turn;

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnPassed>().ShouldHaveSingleItem().Reason.ShouldBe("sent-away");
        events.OfType<TurnFailed>().ShouldBeEmpty();
        (await f.AgentMessagesAsync(fam.GThread)).Count.ShouldBe(1); // only the earlier @jules reply
    }

    // A turn can be closed under its runner: another claim saw it past its lease and marked it interrupted
    // while the model was still thinking. Whatever the runner then has to say must not land on it.

    /// <summary>Parks the turn at the model, closes it as interrupted from outside, then lets the model answer.</summary>
    private async Task RunClosedWhileThinkingAsync(Guid thread, Guid trigger, TurnMode mode)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.BlockNextCall(gate);
        var calls = f.Model.Calls.Count;
        var turn = Task.Run(() => f.Host.InvokeMessageAndWaitAsync(new RunTurn(thread, trigger, "jules", mode), 30_000));
        await UntilAsync(() => f.Model.Calls.Count == calls + 1, "the model call");

        await using (var other = f.Host.DocumentStore().LightweightSession())
        {
            other.Events.Append(thread, new TurnFailed(TurnIds.ForTrigger(trigger, "jules").Value, "interrupted"));
            await other.SaveChangesAsync();
        }
        gate.SetResult();
        await turn;
    }

    private async Task ShouldStayInterruptedAsync(Guid thread, Guid turn)
    {
        var events = await f.ThreadEventsAsync(thread);
        events.OfType<TurnFailed>().Where(e => e.TurnId == turn).ShouldHaveSingleItem().Reason.ShouldBe("interrupted");
        events.OfType<TurnCompleted>().ShouldNotContain(e => e.TurnId == turn);
        events.OfType<TurnPassed>().ShouldNotContain(e => e.TurnId == turn);
        events.OfType<MessagePosted>().ShouldNotContain(e => e.TurnId == turn);
        await using var q = f.Query();
        (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull().Status.ShouldBe(TurnStatus.Failed);
    }

    [Fact]
    public async Task a_required_reply_is_dropped_if_its_turn_was_closed_while_the_model_thought()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "hello?");
        f.Model.Reply = _ => "too late";

        await RunClosedWhileThinkingAsync(fam.GThread, trigger, TurnMode.Required);

        await ShouldStayInterruptedAsync(fam.GThread, TurnIds.ForTrigger(trigger, "jules").Value);
        (await f.AgentMessagesAsync(fam.GThread)).ShouldBeEmpty();
    }

    private async Task<Guid> QueueOptionalAsync(Family fam)
    {
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi"); // jules is now listening
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "how about 4?");
        await using var queue = f.Host.DocumentStore().LightweightSession();
        queue.Events.Append(fam.GThread, new TurnQueued(TurnIds.ForTrigger(trigger, "jules").Value, "jules", trigger, TurnMode.Optional));
        await queue.SaveChangesAsync();
        return trigger;
    }

    [Fact]
    public async Task an_optional_reply_is_dropped_if_its_turn_was_closed_while_the_model_thought()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var trigger = await QueueOptionalAsync(fam);
        f.Model.SendMessage = _ => "4 works";

        await RunClosedWhileThinkingAsync(fam.GThread, trigger, TurnMode.Optional);

        await ShouldStayInterruptedAsync(fam.GThread, TurnIds.ForTrigger(trigger, "jules").Value);
        (await f.AgentMessagesAsync(fam.GThread)).Count.ShouldBe(1); // only the earlier @jules reply
    }

    [Fact]
    public async Task an_optional_silence_is_not_recorded_on_a_turn_closed_while_the_model_thought()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var trigger = await QueueOptionalAsync(fam);
        f.Model.SendMessage = _ => null; // the agent chooses to say nothing

        await RunClosedWhileThinkingAsync(fam.GThread, trigger, TurnMode.Optional);

        await ShouldStayInterruptedAsync(fam.GThread, TurnIds.ForTrigger(trigger, "jules").Value);
    }

    [Fact]
    public async Task a_model_failure_does_not_fail_a_turn_twice()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "hello?");
        f.Model.ThrowAfterChunks = 0;

        await RunClosedWhileThinkingAsync(fam.GThread, trigger, TurnMode.Required);

        await ShouldStayInterruptedAsync(fam.GThread, TurnIds.ForTrigger(trigger, "jules").Value);
    }

    [Fact]
    public async Task a_reply_that_cannot_be_saved_does_not_fail_a_turn_closed_meanwhile()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "hello?");
        var delays = new WatchedDelays(2, TimeSpan.FromMilliseconds(10));
        f.Host.Services.GetRequiredService<TurnSettings>().CommitDelays = delays;
        f.Model.Reply = _ => "never saved";
        var turnId = TurnIds.ForTrigger(trigger, "jules").Value;

        var (holder, stream, turn) = await RunIntoHeldLockAsync(fam.GThread, trigger);
        await using (holder)
        {
            // Every commit attempt collides; the failure write is waiting for the lock when the holder,
            // having closed the turn as interrupted, lets go.
            await UntilAsync(() => delays.Reads == 2, "the last retry");
            await Task.Delay(PorchlightFixture.CommandTimeout + TimeSpan.FromMilliseconds(700));
            stream.AppendOne(new TurnFailed(turnId, "interrupted"));
            await holder.SaveChangesAsync();
        }
        await turn;

        delays.Reads.ShouldBe(2);
        await ShouldStayInterruptedAsync(fam.GThread, turnId);
        (await f.AgentMessagesAsync(fam.GThread)).ShouldBeEmpty();
    }
}
