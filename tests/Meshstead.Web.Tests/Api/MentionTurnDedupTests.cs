using Meshstead.Boards;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class MentionTurnDedupTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Family> TwoAgentFamilyAsync(params string[] tools)
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: tools);
        await f.CreateAgentAsync(fam.Jeff, id: "sage", provider: "fake", displayName: "Sage");
        await using var s = f.Host.DocumentStore().LightweightSession();
        var room = (await s.LoadAsync<Room>(fam.G))!;
        room.Agents = ["jules", "sage"];
        s.Store(room);
        await s.SaveChangesAsync();
        return fam;
    }

    private async Task AppendAsync(Guid thread, params object[] events)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.Append(thread, events);
        await session.SaveChangesAsync();
    }

    [Fact]
    public async Task mentioning_an_agent_with_a_queued_or_waiting_required_turn_does_not_queue_a_duplicate()
    {
        var fam = await TwoAgentFamilyAsync();
        var cardId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var julesTrigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "@jules check with sage");
        var julesTurn = TurnIds.ForTrigger(julesTrigger, "jules").Value;

        // Sage already has a queued (in-outbox) Required turn and another waiting Required turn.
        var queuedSageMsg = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "@sage queued");
        var queuedSageTurn = TurnIds.ForTrigger(queuedSageMsg, "sage").Value;
        var waitingSageMsg = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "@sage waiting");
        var waitingSageTurn = TurnIds.ForTrigger(waitingSageMsg, "sage").Value;

        await AppendAsync(fam.GThread,
            new TurnQueued(queuedSageTurn, "sage", queuedSageMsg, TurnMode.Required),
            new TurnWaiting(waitingSageTurn, waitingSageMsg, "sage", TurnMode.Required, false, now),
            new TurnStarted(julesTurn, fam.Jeff, "jules", julesTrigger, At: now,
                InitiatedBy: [Initiators.BoardCard(cardId)]));

        f.Model.Script(new FakeStep("Hey @sage please look at this"));
        // TurnWriter hands the thread to waitingSageTurn when julesTurn completes; script its reply so it finishes cleanly.
        f.Model.Script(new FakeStep("Already on it"));

        var tracked = await f.Host.InvokeMessageAndWaitAsync(new DecideNext(fam.GThread, julesTurn, 1));

        var events = await f.ThreadEventsAsync(fam.GThread);
        var julesPost = events.OfType<MessagePosted>().Single(m => m.TurnId == julesTurn);
        events.OfType<TurnQueued>().Where(q => q.Agent == "sage").Select(q => q.TurnId)
            .ShouldBe([queuedSageTurn]);
        tracked.Sent.MessagesOf<RunTurn>()
            .Where(r => r.Agent == "sage" && r.TriggerMessageId == julesPost.MessageId)
            .ShouldBeEmpty();
        tracked.Sent.MessagesOf<CardAgentMentionQueued>().ShouldBeEmpty();
    }

    [Fact]
    public async Task mentioning_an_agent_parked_on_an_approval_does_not_queue_a_duplicate_turn()
    {
        var fam = await TwoAgentFamilyAsync();
        var now = DateTimeOffset.UtcNow;
        var sageMsg = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "@sage run danger");
        var sageTurn = TurnIds.ForTrigger(sageMsg, "sage").Value;
        var julesTrigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "@jules ask sage");
        var julesTurn = TurnIds.ForTrigger(julesTrigger, "jules").Value;

        await AppendAsync(fam.GThread,
            new TurnStarted(sageTurn, fam.Amanda, "sage", sageMsg, At: now),
            new ApprovalRequested(sageTurn, 1, "c1", "sage", "danger_tool", "{}", fam.Amanda, "person",
                [fam.Amanda], "needs approval", now.AddMinutes(10), now),
            new TurnParked(sageTurn, now),
            new TurnStarted(julesTurn, fam.Jeff, "jules", julesTrigger, At: now));

        f.Model.Script(new FakeStep("Hey @sage please follow up"));

        var tracked = await f.Host.InvokeMessageAndWaitAsync(new DecideNext(fam.GThread, julesTurn, 1));

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnQueued>().Where(q => q.Agent == "sage").ShouldBeEmpty();
        tracked.Sent.MessagesOf<RunTurn>().Where(r => r.Agent == "sage").ShouldBeEmpty();
    }

    [Fact]
    public async Task mentioning_an_agent_with_only_an_optional_waiting_turn_still_queues_a_required_turn()
    {
        var fam = await TwoAgentFamilyAsync();
        var now = DateTimeOffset.UtcNow;
        var optionalMsg = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "general chat");
        var optionalTurn = TurnIds.ForTrigger(optionalMsg, "sage").Value;
        var julesTrigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "@jules ask sage");
        var julesTurn = TurnIds.ForTrigger(julesTrigger, "jules").Value;

        await AppendAsync(fam.GThread,
            new TurnQueued(optionalTurn, "sage", optionalMsg, TurnMode.Optional),
            new TurnWaiting(optionalTurn, optionalMsg, "sage", TurnMode.Optional, false, now),
            new TurnStarted(julesTurn, fam.Jeff, "jules", julesTrigger, At: now));

        f.Model.Script(new FakeStep("Hey @sage please handle this"));
        // Sage's queued RunTurn will run after DecideNext finishes; script a reply for Sage too.
        f.Model.Script(new FakeStep("On it"));

        var tracked = await f.Host.InvokeMessageAndWaitAsync(new DecideNext(fam.GThread, julesTurn, 1));

        var events = await f.ThreadEventsAsync(fam.GThread);
        var julesPost = events.OfType<MessagePosted>().Single(m => m.TurnId == julesTurn);
        var expectedSageTurn = TurnIds.ForTrigger(julesPost.MessageId, "sage").Value;

        events.OfType<TurnQueued>()
            .ShouldContain(q => q.TurnId == expectedSageTurn && q.Agent == "sage" && q.Mode == TurnMode.Required);
        tracked.Executed.MessagesOf<RunTurn>()
            .ShouldContain(r => r.Agent == "sage" && r.TriggerMessageId == julesPost.MessageId && r.Mode == TurnMode.Required);
    }

    [Fact]
    public void turn_writer_prioritizes_resume_turns_when_handing_off_the_thread()
    {
        var active = Guid.NewGuid();
        var startTurn = Guid.NewGuid();
        var resumeTurn = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var thread = new ConversationThread
        {
            Id = Guid.NewGuid(),
            ActiveTurn = active,
            Waiting =
            [
                new QueuedTurn { TurnId = startTurn, TriggerMessageId = Guid.NewGuid(), Agent = "jules", Mode = TurnMode.Required, At = now, Resume = false },
                new QueuedTurn { TurnId = resumeTurn, TriggerMessageId = Guid.NewGuid(), Agent = "jules", Mode = TurnMode.Required, At = now, Resume = true },
            ],
        };

        var next = TurnWriter.NextInLine(thread, [new TurnCompleted(active)]);

        next.ShouldNotBeNull();
        next.TurnId.ShouldBe(resumeTurn);
        next.Resume.ShouldBeTrue();
    }
}
