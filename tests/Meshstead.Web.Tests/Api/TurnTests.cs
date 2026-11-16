using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class TurnTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public void decide_next_handler_outlives_the_turn_timeout()
    {
        var graph = f.Host.Services.GetRequiredService<HandlerGraph>();
        var chain = graph.ChainFor<DecideNext>().ShouldNotBeNull();

        // Wolverine's DefaultExecutionTimeout (60 s) applies to local queues when a chain sets none,
        // and would cancel a model call that TurnSettings still allows to run for 120 s.
        chain.ExecutionTimeoutInSeconds.ShouldNotBeNull();
        chain.ExecutionTimeoutInSeconds.Value.ShouldBeGreaterThan((int)TurnSettings.DefaultTimeout.TotalSeconds);
    }

    [Fact]
    public async Task agent_reply_is_room_scoped()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Reply = _ => "hello there";
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        var events = await f.ThreadEventsAsync(fam.GThread);
        var started = events.OfType<TurnStarted>().ShouldHaveSingleItem();
        var reply = events.OfType<MessagePosted>().Single(m => m.AuthorKind == AuthorKind.Agent);
        reply.Scope.ShouldBe($"room:{fam.G}");
        reply.AuthorId.ShouldBe("jules");
        reply.Text.ShouldBe("hello there");
        reply.TurnId.ShouldBe(started.TurnId);
        reply.Tags.ShouldBeEmpty();
        reply.SharedWith.ShouldBeEmpty();
        events.OfType<TurnCompleted>().ShouldHaveSingleItem().TurnId.ShouldBe(started.TurnId);

        (await f.MessagesAsync(fam.Amanda, fam.GThread)).Texts().ShouldBe(["@jules hi", "hello there"]);
    }

    [Fact]
    public async Task provider_failure_marks_turn_failed_and_stores_no_partial_reply()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Reply = _ => "this reply will be cut short";
        f.Model.ThrowAfterChunks = 2;

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        var events = await f.ThreadEventsAsync(fam.GThread);
        var failed = events.OfType<TurnFailed>().ShouldHaveSingleItem();
        failed.TurnId.ShouldBe(events.OfType<TurnStarted>().Single().TurnId);
        events.OfType<TurnCompleted>().ShouldBeEmpty();
        (await f.AgentMessagesAsync(fam.GThread)).ShouldBeEmpty();

        await using (var q = f.Query())
            (await q.LoadAsync<ConversationThread>(fam.GThread))!.ActiveTurn.ShouldBeNull();

        f.Model.Reply = _ => "recovered";
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules again");

        events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        (await f.AgentMessagesAsync(fam.GThread)).Select(m => m.Text).ShouldBe(["recovered"]);
    }

    [Fact]
    public async Task provider_timeout_marks_turn_failed()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Host.Services.GetRequiredService<TurnSettings>().Timeout = TimeSpan.FromMilliseconds(500);
        f.Model.BlockNextCall(new TaskCompletionSource()); // never released

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnFailed>().ShouldHaveSingleItem();
        (await f.AgentMessagesAsync(fam.GThread)).ShouldBeEmpty();
    }

    private async Task<Guid> TriggerOfOnlyTurnAsync(Guid thread) =>
        (await f.ThreadEventsAsync(thread)).OfType<TurnStarted>().Single().TriggerMessageId;

    [Fact]
    public async Task replayed_turn_after_completion_is_ignored()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");
        var trigger = await TriggerOfOnlyTurnAsync(fam.GThread);

        // A durable re-delivery or a retry of the same RunTurn must not answer twice.
        await f.Host.InvokeMessageAndWaitAsync(new RunTurn(fam.GThread, trigger, "jules"));

        f.Model.Calls.Count.ShouldBe(1);
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().Count().ShouldBe(1);
        (await f.AgentMessagesAsync(fam.GThread)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task interrupted_turn_is_closed_not_rerun()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "hello?");
        // A previous attempt started and then the process died: TurnStarted with no ending, longer ago
        // than any turn may run.
        var startedAt = DateTimeOffset.UtcNow - TurnSettings.Lease(TurnSettings.DefaultTimeout) - TimeSpan.FromSeconds(1);
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Events.Append(fam.GThread, new TurnStarted(TurnIds.ForTrigger(trigger, "jules").Value, fam.Jeff, "jules", trigger, At: startedAt));
            await session.SaveChangesAsync();
        }

        await f.Host.InvokeMessageAndWaitAsync(new RunTurn(fam.GThread, trigger, "jules"));

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnStarted>().Count().ShouldBe(1);
        events.OfType<TurnFailed>().ShouldHaveSingleItem().Reason.ShouldBe("interrupted");
        f.Model.Calls.ShouldBeEmpty();
        await using var q = f.Query();
        (await q.LoadAsync<ConversationThread>(fam.GThread))!.ActiveTurn.ShouldBeNull();
    }

    [Fact]
    public async Task two_quick_messages_get_two_ordered_turns()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        // Turn 1's model call is held until both messages are in: its call says when it is being made (reached), and the
        // test lets it go only after the second message was accepted, so turn 2's start waits behind a turn that is working.
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.HoldCall(1, reached, release);
        f.Model.Reply = n => $"reply {n}";

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _context =>
        {
            await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Post.Json(new { text = "@jules first" }).ToUrl($"/api/threads/{fam.GThread}/messages"); s.StatusCodeShouldBe(202); });
            await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Post.Json(new { text = "@jules second" }).ToUrl($"/api/threads/{fam.GThread}/messages"); s.StatusCodeShouldBe(202); });
            // A model call that never comes (no turn started) fails here, not by hanging the session out.
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
            release.SetResult();
        }));

        var events = await f.ThreadEventsAsync(fam.GThread);
        var turnEvents = events.Where(e => e is TurnStarted or TurnCompleted or TurnFailed).ToList();
        turnEvents.Count.ShouldBe(4);
        // Strictly Started, Completed, Started, Completed: turn 2 never begins before turn 1 ends.
        var t1 = turnEvents[0].ShouldBeOfType<TurnStarted>();
        var t2 = turnEvents[2].ShouldBeOfType<TurnStarted>();
        turnEvents[1].ShouldBe(new TurnCompleted(t1.TurnId));
        turnEvents[3].ShouldBe(new TurnCompleted(t2.TurnId));
        t1.TurnId.ShouldNotBe(t2.TurnId);
        t1.Speaker.ShouldBe(fam.Jeff);
        t2.Speaker.ShouldBe(fam.Amanda);

        var replies = await f.AgentMessagesAsync(fam.GThread);
        replies.Select(m => m.Text).ShouldBe(["reply 1", "reply 2"]);
        replies.Select(m => m.TurnId).ShouldBe([t1.TurnId, t2.TurnId]);
        f.Model.Calls.Count.ShouldBe(2);

        // Each turn answers its own trigger: the trigger is the last message the model sees before the tail,
        // and turn 2 sees reply 1 directly after the message it answered.
        f.Model.Calls[0][^2].Text.ShouldBe("[Jeff] @jules first");
        f.Model.Calls[0].TailText().ShouldStartWith("## This turn\nYou are talking with Jeff.");
        f.Model.Calls[0].AllText().ShouldNotContain("[Amanda] @jules second");
        var second = f.Model.Calls[1].Select(m => m.Text).ToList();
        second[^2].ShouldBe("[Amanda] @jules second");
        f.Model.Calls[1].TailText().ShouldStartWith("## This turn\nYou are talking with Amanda.");
        second.IndexOf("reply 1").ShouldBe(second.IndexOf("[Jeff] @jules first") + 1);
    }
}
