using System.Text.Json;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Turns;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class SubagentTurnDedupTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task AppendAsync(Guid thread, params object[] events)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.Append(thread, events);
        await session.SaveChangesAsync();
    }

    private async Task<TurnRecord> RecordAsync(Guid turn)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<TurnRecord>(turn))!;
    }

    private Task<ITrackedSession> GrantAsync(Guid person, Guid thread, ApprovalRequested a) =>
        f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s =>
            {
                s.AsPerson(person);
                s.Post.Url($"/api/threads/{thread}/approvals/{a.TurnId}/{a.CallId}/grant");
                s.StatusCodeShouldBe(204);
            })));

    private async Task<SubagentRun> SeedCompletedSubagentAsync(Guid roomId, Guid orgId, Guid threadId, Guid speakerId, string parentAgent, Guid parentTurnId, string resultSummary)
    {
        var run = new SubagentRun
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            RoomId = roomId,
            ParentThreadId = threadId,
            ParentTurnId = parentTurnId,
            ParentAgentId = parentAgent,
            TargetAgentId = parentAgent,
            SpeakerId = speakerId,
            TaskPrompt = "Check something in isolation",
            Status = SubagentStatus.Completed,
            Depth = 1,
            MaxDepth = 2,
            Step = 1,
            MaxSteps = 10,
            ResultSummary = resultSummary,
            CreatedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
        };
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Store(run);
        await session.SaveChangesAsync();
        return run;
    }

    [Fact]
    public async Task subagent_completion_while_parent_is_parked_waits_until_parent_finishes_and_does_not_block_people()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["danger_tool"]);
        var org = await f.OrgOfAsync(fam.Jeff);

        // Parent turn parks on an approval card.
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "@jules please run danger");
        var asked = (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalRequested>().Single();
        var parentTurn = asked.TurnId;
        (await RecordAsync(parentTurn)).Status.ShouldBe(TurnStatus.AwaitingApproval);

        // A subagent completes while jules's turn is parked.
        var run = await SeedCompletedSubagentAsync(fam.G, org, fam.GThread, fam.Amanda, "jules", parentTurn, "Subagent verified result.");
        await f.Host.InvokeMessageAndWaitAsync(new SubagentRunCompleted(run.Id, fam.GThread));

        // The subagent follow-up turn MUST wait rather than starting a second jules turn alongside the parked turn.
        var eventsAfterSubagent = await f.ThreadEventsAsync(fam.GThread);
        var queued = eventsAfterSubagent.OfType<TurnQueued>().Single(q => q.TurnId != parentTurn);
        var followUpTurn = queued.TurnId;
        followUpTurn.ShouldNotBe(parentTurn);
        (await RecordAsync(followUpTurn)).Status.ShouldBe(TurnStatus.Queued);
        eventsAfterSubagent.OfType<TurnWaiting>().ShouldContain(w => w.TurnId == followUpTurn && w.WaitForAgentIdle);
        f.Model.Calls.Count.ShouldBe(1);

        // Another person's message to jules is NOT blocked by the deferred subagent turn.
        f.Model.Script(new FakeStep("hello Jeff"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");
        (await f.AgentMessagesAsync(fam.GThread)).ShouldContain(m => m.Text == "hello Jeff");
        (await RecordAsync(followUpTurn)).Status.ShouldBe(TurnStatus.Queued);

        // Now grant the parked parent turn: parent completes, then the deferred subagent follow-up runs and sees the subagent message.
        f.Model.Script(new FakeStep("parent approved and done"));
        f.Model.Script(new FakeStep("follow-up saw subagent result"));
        await GrantAsync(fam.Amanda, fam.GThread, asked);

        var finalEvents = (await f.ThreadEventsAsync(fam.GThread)).ToList();
        finalEvents.IndexOf(new TurnCompleted(parentTurn)).ShouldBeLessThan(finalEvents.IndexOf(finalEvents.OfType<TurnStarted>().Single(s => s.TurnId == followUpTurn)));
        finalEvents.OfType<TurnCompleted>().ShouldContain(c => c.TurnId == followUpTurn);
        (await f.AgentMessagesAsync(fam.GThread)).ShouldContain(m => m.Text == "follow-up saw subagent result");

        // Verify the follow-up turn's prompt included the subagent result.
        var followUpPrompt = string.Join("\n", f.Model.Calls[^1].Select(m => m.Text ?? ""));
        followUpPrompt.ShouldContain("Subagent verified result.");
    }

    [Fact]
    public async Task stopping_a_parked_turn_while_thread_is_free_immediately_unblocks_waiting_subagent_turn()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["danger_tool"]);
        var org = await f.OrgOfAsync(fam.Jeff);

        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "@jules please run danger");
        var asked = (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalRequested>().Single();
        var parentTurn = asked.TurnId;

        var run = await SeedCompletedSubagentAsync(fam.G, org, fam.GThread, fam.Amanda, "jules", parentTurn, "Subagent finished while parked.");
        await f.Host.InvokeMessageAndWaitAsync(new SubagentRunCompleted(run.Id, fam.GThread));
        var followUpTurn = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnQueued>().Single(q => q.TurnId != parentTurn).TurnId;
        (await RecordAsync(followUpTurn)).Status.ShouldBe(TurnStatus.Queued);

        // Stop the parked turn while ActiveTurn is null -> TurnWriter must unblock and hand off to followUpTurn.
        f.Model.Script(new FakeStep("follow-up ran after stop"));
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Amanda);
                s.Post.Url($"/api/threads/{fam.GThread}/turns/{parentTurn}/stop");
                s.StatusCodeShouldBe(204);
            })));

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnCompleted>().ShouldContain(c => c.TurnId == followUpTurn);
        (await f.AgentMessagesAsync(fam.GThread)).ShouldContain(m => m.Text == "follow-up ran after stop");
    }

    [Fact]
    public void turn_writer_next_in_line_defers_wait_for_agent_idle_on_turn_parked_and_unblocks_when_parked_ends()
    {
        var parentTurn = Guid.NewGuid();
        var subagentFollowUp = Guid.NewGuid();
        var otherAgentTurn = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        // 1. Active jules turn parks while a WaitForAgentIdle turn for jules is waiting: must NOT hand off to jules.
        var threadParking = new ConversationThread
        {
            Id = Guid.NewGuid(),
            ActiveTurn = parentTurn,
            ActiveAgent = "jules",
            Waiting =
            [
                new QueuedTurn { TurnId = subagentFollowUp, TriggerMessageId = Guid.NewGuid(), Agent = "jules", Mode = TurnMode.Required, At = now, WaitForAgentIdle = true },
            ],
        };
        TurnWriter.NextInLine(threadParking, [new TurnParked(parentTurn, now)]).ShouldBeNull();

        // 2. If another agent is also waiting, TurnParked hands off to the other agent instead of the deferred jules turn.
        threadParking.Waiting.Add(new QueuedTurn { TurnId = otherAgentTurn, TriggerMessageId = Guid.NewGuid(), Agent = "sage", Mode = TurnMode.Required, At = now, WaitForAgentIdle = false });
        var handedToOther = TurnWriter.NextInLine(threadParking, [new TurnParked(parentTurn, now)]);
        handedToOther.ShouldNotBeNull();
        handedToOther.TurnId.ShouldBe(otherAgentTurn);

        // 3. When the parked turn ends while ActiveTurn == null, the deferred jules turn is unblocked immediately.
        var threadParkedFree = new ConversationThread
        {
            Id = Guid.NewGuid(),
            ActiveTurn = null,
            ParkedTurns = new Dictionary<Guid, string> { [parentTurn] = "jules" },
            Waiting =
            [
                new QueuedTurn { TurnId = subagentFollowUp, TriggerMessageId = Guid.NewGuid(), Agent = "jules", Mode = TurnMode.Required, At = now, WaitForAgentIdle = true },
            ],
        };
        var unblocked = TurnWriter.NextInLine(threadParkedFree, [new TurnFailed(parentTurn, "stopped")]);
        unblocked.ShouldNotBeNull();
        unblocked.TurnId.ShouldBe(subagentFollowUp);
    }

    [Fact]
    public void turn_waiting_without_wait_for_agent_idle_in_json_deserializes_as_false()
    {
        var json = """{"TurnId":"11111111-1111-1111-1111-111111111111","TriggerMessageId":"22222222-2222-2222-2222-222222222222","Agent":"jules","Mode":0,"NamedPlainly":false,"At":"2026-12-08T00:00:00Z","Resume":true}""";
        var deserialized = JsonSerializer.Deserialize<TurnWaiting>(json)!;
        deserialized.Resume.ShouldBeTrue();
        deserialized.WaitForAgentIdle.ShouldBeFalse();
    }
}
