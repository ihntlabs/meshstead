using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Meshstead.Web.Chat;
using Meshstead.Web.Tests.Api;
using Microsoft.AspNetCore.SignalR;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Authority;

/// <summary>
/// Send away is the stop, and it holds while a listening turn waits on a card (plan v5, Task 2): Send away withdraws the agent's
/// cards, a grant pressed after it is a decline, and no card is asked after it. Each turn here is seeded, so that every race is
/// ordered: jules's listening turn in G for Amanda's message, parked on call c1 of step 1, a card Amanda owns. A real listening
/// turn parked on a real card is <c>EngagedWorkTests.send_away_stops_a_real_listener_parked_on_a_real_card</c>.
/// </summary>
[Collection("meshstead")]
public class SendAwayApprovalTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<Family> FamilyAsync() => f.FamilyAsync(provider: "fake", tools: ["danger_tool", "room_danger_tool"]);

    private async Task AppendAsync(Guid thread, params object[] events)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.Append(thread, events);
        await session.SaveChangesAsync();
    }

    /// <summary>
    /// <paramref name="agent"/>, listening in G, has a <paramref name="mode"/> turn for Amanda's message parked on call c1 of step 1:
    /// a card for <paramref name="tool"/> that Amanda owns, on <paramref name="target"/> (her own things unless said).
    /// </summary>
    private async Task<Guid> ParkedAsync(Family fam, TurnMode mode, string agent = "jules", string tool = "danger_tool", string? target = null)
    {
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "can you tidy up the notes?");
        var turn = TurnIds.ForTrigger(trigger, agent).Value;
        var now = DateTimeOffset.UtcNow;
        await AppendAsync(fam.GThread,
            new AgentEngaged(agent, fam.Jeff, Guid.NewGuid(), now),
            new TurnStarted(turn, fam.Amanda, agent, trigger, mode, now, Audience: [fam.Jeff, fam.Amanda]),
            new TurnStepDecided(turn, 1, trigger, agent, null, [new RequestedCall("c1", tool, "{}")], null, [], now),
            new ApprovalRequested(turn, 1, "c1", agent, tool, "{}", fam.Amanda, target ?? $"person:{fam.Amanda}", [fam.Jeff, fam.Amanda], [],
                $"{tool} can't be undone.", now.AddHours(24), now),
            new TurnParked(turn, now));
        return turn;
    }

    private Task SendAwayAsync(Guid person, Guid thread, string agent, int status) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Post.Url($"/api/threads/{thread}/agents/{agent}/send-away"); s.StatusCodeShouldBe(status); });

    private Task<ITrackedSession> TrackAsync(Func<Task> act) =>
        f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ => act()));

    private async Task<List<PendingApproval>> PendingAsync(Guid thread)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<ConversationThread>(thread))!.PendingApprovals.Values.ToList();
    }

    private Task DismissAsync(Family fam, string agent = "jules") =>
        AppendAsync(fam.GThread, new AgentDisengaged(agent, DisengageReason.Dismissed, fam.Amanda, DateTimeOffset.UtcNow));

    [Fact]
    public async Task send_away_withdraws_a_listening_turns_card_and_the_turn_stops()
    {
        var fam = await FamilyAsync();
        var turn = await ParkedAsync(fam, TurnMode.Optional);
        f.Model.Script(new FakeStep(Text: "REPLY-MARKER"));
        var before = (await f.ThreadEventsAsync(fam.GThread)).Count;
        var said = (await f.AgentMessagesAsync(fam.GThread)).Count;

        var tracked = await TrackAsync(() => SendAwayAsync(fam.Amanda, fam.GThread, "jules", 204));

        var tail = (await f.ThreadEventsAsync(fam.GThread)).Skip(before).ToList();
        tail.Select(e => e.GetType().Name).ShouldBe([nameof(AgentDisengaged), nameof(ApprovalDecided), nameof(ToolCallCompleted),
            nameof(TurnResumed), nameof(TurnStepDecided), nameof(TurnPassed)]);
        var decided = (ApprovalDecided)tail[1];
        decided.ShouldBe(new ApprovalDecided(turn, 1, "c1", false, null, null, "sent-away", decided.At));
        var denied = (ToolCallCompleted)tail[2];
        (denied.CallId, denied.Outcome, denied.Content).ShouldBe(("c1", ToolOutcome.Denied, "You were sent away, so this was not run."));
        ((TurnStepDecided)tail[4]).ShouldSatisfyAllConditions(d => d.Step.ShouldBe(2), d => d.Text.ShouldBe("REPLY-MARKER"));
        tail[5].ShouldBe(new TurnPassed(turn, "sent-away"));
        (await f.AgentMessagesAsync(fam.GThread)).Count.ShouldBe(said, "the reply is dropped");

        tracked.Sent.MessagesOf<ExpireApproval>().ShouldBe([new ExpireApproval(fam.GThread, turn, "c1", "sent-away")]);
        tracked.Sent.MessagesOf<ResumeTurn>().ShouldBe([new ResumeTurn(fam.GThread, turn)]);
        tracked.Sent.MessagesOf<ExecuteTool>().ShouldBeEmpty();
        tracked.Sent.MessagesOf<SettleCheckpoint>().ShouldContain(s => s.TurnId == turn);
        f.Tools.Danger.Runs.ShouldBe(0);
        (await PendingAsync(fam.GThread)).ShouldBeEmpty();
    }

    [Fact]
    public async Task send_away_leaves_a_named_turns_card()
    {
        var fam = await FamilyAsync();
        var turn = await ParkedAsync(fam, TurnMode.Required);
        var before = (await f.ThreadEventsAsync(fam.GThread)).Count;

        var tracked = await TrackAsync(() => SendAwayAsync(fam.Amanda, fam.GThread, "jules", 204));

        tracked.Sent.MessagesOf<ExpireApproval>().ShouldBe([new ExpireApproval(fam.GThread, turn, "c1", "sent-away")], "the handler decides");
        var tail = (await f.ThreadEventsAsync(fam.GThread)).Skip(before).ToList();
        tail.ShouldHaveSingleItem().ShouldBeOfType<AgentDisengaged>().Reason.ShouldBe(DisengageReason.Dismissed);
        (await PendingAsync(fam.GThread)).ShouldHaveSingleItem().TurnId.ShouldBe(turn);
        tracked.Sent.MessagesOf<ResumeTurn>().ShouldBeEmpty();
        f.Tools.Danger.Runs.ShouldBe(0);
    }

    [Fact]
    public async Task send_away_withdraws_only_that_agents_cards()
    {
        var fam = await FamilyAsync();
        await f.CreateAgentAsync(fam.Jeff, id: "sage", provider: "fake", displayName: "Sage", tools: ["danger_tool"]);
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var room = (await s.LoadAsync<Room>(fam.G))!;
            room.Agents = ["jules", "sage"];
            s.Store(room);
            await s.SaveChangesAsync();
        }
        var jules = await ParkedAsync(fam, TurnMode.Optional);
        var sage = await ParkedAsync(fam, TurnMode.Optional, agent: "sage");
        (await PendingAsync(fam.GThread)).Count.ShouldBe(2);
        f.Model.Script(new FakeStep(Text: "REPLY-MARKER"));

        var tracked = await TrackAsync(() => SendAwayAsync(fam.Amanda, fam.GThread, "jules", 204));

        tracked.Sent.MessagesOf<ExpireApproval>().ShouldBe([new ExpireApproval(fam.GThread, jules, "c1", "sent-away")]);
        (await PendingAsync(fam.GThread)).ShouldHaveSingleItem().ShouldSatisfyAllConditions(p => p.TurnId.ShouldBe(sage), p => p.Agent.ShouldBe("sage"));
    }

    [Fact]
    public async Task a_send_away_whose_commit_fails_sends_nothing()
    {
        var fam = await FamilyAsync();
        await ParkedAsync(fam, TurnMode.Optional);
        var before = (await f.ThreadEventsAsync(fam.GThread)).Count;
        f.CommitFailure.Arm(e => e is AgentDisengaged);

        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync(
            (Func<IMessageContext, Task>)(_ => SendAwayAsync(fam.Amanda, fam.GThread, "jules", 409)));

        f.CommitFailure.Fired.ShouldBe(1);
        tracked.Sent.MessagesOf<EngagementChanged>().ShouldBeEmpty();
        tracked.Sent.MessagesOf<ExpireApproval>().ShouldBeEmpty();
        (await f.ThreadEventsAsync(fam.GThread)).Count.ShouldBe(before, "nothing of the Send away was stored");
        (await PendingAsync(fam.GThread)).ShouldHaveSingleItem();
    }

    public enum Approver { Owner, AdminForTheOwner }

    /// <summary>
    /// S1: no race. The dismissal is appended straight to the thread (no endpoint, so no withdrawal is sent and the card is still
    /// waiting), then a person who may approve the card grants it. The owner grants her own; an admin grants a room-owned card for
    /// her, which would tell her "Jeff declined this for you" were the decline recorded as his.
    /// </summary>
    [Theory]
    [InlineData(Approver.Owner)]
    [InlineData(Approver.AdminForTheOwner)]
    public async Task a_grant_after_send_away_is_a_decline(Approver approver)
    {
        var fam = await FamilyAsync();
        var (by, tool, target) = approver == Approver.Owner
            ? (fam.Amanda, "danger_tool", $"person:{fam.Amanda}")
            : (fam.Jeff, "room_danger_tool", $"room:{fam.G}");
        var turn = await ParkedAsync(fam, TurnMode.Optional, tool: tool, target: target);
        await DismissAsync(fam);
        (await PendingAsync(fam.GThread)).ShouldHaveSingleItem("the dismissal sent no withdrawal");
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);
        f.Model.Script(new FakeStep(Text: "REPLY-MARKER"));

        var status = 0;
        var tracked = await TrackAsync(async () =>
        {
            var r = await f.Host.Scenario(s => { s.AsPerson(by); s.Post.Url($"/api/threads/{fam.GThread}/approvals/{turn}/c1/grant"); s.IgnoreStatusCode(); });
            status = r.Context.Response.StatusCode;
        });

        status.ShouldBe(204);
        tracked.Sent.MessagesOf<ExecuteTool>().ShouldNotContain(e => e.TurnId == turn && e.Call.CallId == "c1");
        var decided = (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldHaveSingleItem();
        decided.ShouldBe(new ApprovalDecided(turn, 1, "c1", false, null, null, "sent-away", decided.At));
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem().Content.ShouldBe(Approvals.SentAway);
        (f.Tools.Danger.Runs, f.Tools.RoomDanger.Runs).ShouldBe((0, 0));
        await f.Host.Services.GetRequiredService<IHubContext<ChatHub>>().Clients.Client(amanda.Connection.ConnectionId!).SendAsync("sentinel", new { });
        await amanda.WaitForAsync((n, _) => n == "sentinel");
        amanda.Received.Select(r => r.Name).ShouldNotContain("approvalDecidedForYou");
    }

    public enum NotStopped { NamedTurnSentAway, ListeningLapsedNotSentAway }

    /// <summary>
    /// The controls for the grant: Send away stops only a listening turn, and only by a dismissal. A named turn whose agent was sent
    /// away, and a listening turn whose listening merely lapsed (drift: neither listening nor sent away), are granted and the call runs.
    /// </summary>
    [Theory]
    [InlineData(NotStopped.NamedTurnSentAway)]
    [InlineData(NotStopped.ListeningLapsedNotSentAway)]
    public async Task a_grant_that_send_away_does_not_stop_runs(NotStopped row)
    {
        var fam = await FamilyAsync();
        var named = row == NotStopped.NamedTurnSentAway;
        var turn = await ParkedAsync(fam, named ? TurnMode.Required : TurnMode.Optional);
        if (named) await DismissAsync(fam);
        else await AppendAsync(fam.GThread, new AgentDisengaged("jules", DisengageReason.Drift, null, DateTimeOffset.UtcNow));
        await using (var q = f.Query())
        {
            var thread = (await q.LoadAsync<ConversationThread>(fam.GThread))!;
            thread.Dismissed.Contains("jules").ShouldBe(named, "the row's premise");
            thread.Engaged.ShouldNotContainKey("jules", "the row's premise");
        }
        f.Model.Script(new FakeStep(Text: "REPLY-MARKER"));

        var tracked = await TrackAsync(() => f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Url($"/api/threads/{fam.GThread}/approvals/{turn}/c1/grant");
            s.StatusCodeShouldBe(204);
        }));

        tracked.Sent.MessagesOf<ExecuteTool>().ShouldContain(e => e.TurnId == turn && e.Call.CallId == "c1");
        var decided = (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldHaveSingleItem();
        (decided.Granted, decided.By, decided.Reason).ShouldBe((true, (Guid?)fam.Amanda, "granted"));
        f.Tools.Danger.Runs.ShouldBe(1);
    }

    /// <summary>
    /// The controls for ask time: Send away stops only a listening turn, and only by a dismissal. A named turn whose agent was sent
    /// away, and a listening turn whose listening merely lapsed (drift: neither listening nor sent away), are still put a card (its
    /// expiry scheduled), not refused.
    /// </summary>
    [Theory]
    [InlineData(NotStopped.NamedTurnSentAway)]
    [InlineData(NotStopped.ListeningLapsedNotSentAway)]
    public async Task a_turn_that_send_away_does_not_stop_still_gets_its_card(NotStopped row)
    {
        var fam = await FamilyAsync();
        var named = row == NotStopped.NamedTurnSentAway;
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Amanda, (named ? "@jules " : "") + "can you tidy up the notes?");
        var turn = TurnIds.ForTrigger(trigger, "jules").Value;
        var now = DateTimeOffset.UtcNow;
        await AppendAsync(fam.GThread,
            new AgentEngaged("jules", fam.Amanda, trigger, now),
            new TurnStarted(turn, fam.Amanda, "jules", trigger, named ? TurnMode.Required : TurnMode.Optional, now, Audience: [fam.Jeff, fam.Amanda]),
            new TurnStepDecided(turn, 1, trigger, "jules", null, [new RequestedCall("c1", "danger_tool", "{}")], null, [], now),
            new AgentDisengaged("jules", named ? DisengageReason.Dismissed : DisengageReason.Drift, named ? fam.Jeff : null, now));
        await using (var q = f.Query())
        {
            var thread = (await q.LoadAsync<ConversationThread>(fam.GThread))!;
            thread.Dismissed.Contains("jules").ShouldBe(named, "the row's premise");
            thread.Engaged.ShouldNotContainKey("jules", "the row's premise");
        }

        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(
            new ToolApprovalNeeded(fam.GThread, turn, 1, "c1", "danger_tool can't be undone.", $"person:{fam.Amanda}"));

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<ApprovalRequested>().ShouldHaveSingleItem().ShouldSatisfyAllConditions(a => a.CallId.ShouldBe("c1"), a => a.Owner.ShouldBe(fam.Amanda));
        events.OfType<ToolCallCompleted>().ShouldNotContain(c => c.CallId == "c1");
        tracked.Scheduled.MessagesOf<ExpireApproval>().ShouldContain(e => e.TurnId == turn && e.CallId == "c1");
        (await PendingAsync(fam.GThread)).ShouldHaveSingleItem().CallId.ShouldBe("c1");
    }

    [Fact]
    public async Task a_deny_after_send_away_is_still_a_deny()
    {
        var fam = await FamilyAsync();
        var turn = await ParkedAsync(fam, TurnMode.Optional);
        await DismissAsync(fam);
        f.Model.Script(new FakeStep(Text: "REPLY-MARKER"));

        await TrackAsync(() => f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Url($"/api/threads/{fam.GThread}/approvals/{turn}/c1/deny");
            s.StatusCodeShouldBe(204);
        }));

        var decided = (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldHaveSingleItem();
        decided.ShouldBe(new ApprovalDecided(turn, 1, "c1", false, fam.Amanda, null, "denied", decided.At));
        f.Tools.Danger.Runs.ShouldBe(0);
    }

    /// <summary>
    /// The turn holds an allowance that covers the call, and its agent is sent away before the card is asked: no card, no cover
    /// (no <see cref="ExecuteTool"/>), and the model is told it was sent away. The ask-time Send-away check is first in the refusal
    /// chain, before every cover; with it gone, or after the covers, the allowance would run the call (M1, re-run in Task 3).
    /// </summary>
    [Fact]
    public async Task sent_away_before_the_card_is_asked_gets_no_card()
    {
        var fam = await FamilyAsync();
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "can you tidy up the notes?");
        var turn = TurnIds.ForTrigger(trigger, "jules").Value;
        var now = DateTimeOffset.UtcNow;
        var target = $"person:{fam.Amanda}";
        await AppendAsync(fam.GThread,
            new AgentEngaged("jules", fam.Jeff, Guid.NewGuid(), now),
            new TurnStarted(turn, fam.Amanda, "jules", trigger, TurnMode.Optional, now, Audience: [fam.Jeff, fam.Amanda]),
            // Step 1's card was allowed for the turn: it covers step 2's call.
            new ApprovalDecided(turn, 1, "c0", true, fam.Amanda, null, "granted", now, null, ApprovalModes.Turn, null, "danger_tool", target, "danger:tidy"),
            new TurnStepDecided(turn, 2, trigger, "jules", null, [new RequestedCall("c2", "danger_tool", "{}")], null, [], now),
            new AgentDisengaged("jules", DisengageReason.Dismissed, fam.Amanda, now));
        await using (var q = f.Query())
            (await q.LoadAsync<TurnRecord>(turn))!.Allowances.ShouldBe([new TurnAllowance("danger_tool", target, "danger:tidy", fam.Amanda)],
                "the premise: an allowance that would cover c2");
        f.Model.Script(new FakeStep(Text: "REPLY-MARKER"));

        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(
            new ToolApprovalNeeded(fam.GThread, turn, 2, "c2", "danger_tool can't be undone.", target, TurnKey: "danger:tidy"));

        // First: the allowance was not used. (A cover writes the card it stands for beside its grant, so "no card" alone would
        // not say whether the call was sent.)
        tracked.Sent.MessagesOf<ExecuteTool>().ShouldBeEmpty();
        f.Tools.Danger.Runs.ShouldBe(0);
        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<ApprovalDecided>().ShouldNotContain(d => d.CallId == "c2");
        events.OfType<ApprovalRequested>().ShouldBeEmpty();
        var denied = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        (denied.CallId, denied.Outcome, denied.Content).ShouldBe(("c2", ToolOutcome.Denied, Approvals.SentAway));
    }

    /// <summary>
    /// F1: the agent is named again between the Send away and its withdrawal landing. Naming brings it back for later turns, not for
    /// the turn it was sent away from: the card is still withdrawn, and the turn stops.
    /// </summary>
    [Fact]
    public async Task a_withdrawal_still_lands_when_the_agent_was_named_again_since()
    {
        var fam = await FamilyAsync();
        var turn = await ParkedAsync(fam, TurnMode.Optional);
        await DismissAsync(fam);
        await AppendAsync(fam.GThread, new AgentEngaged("jules", fam.Jeff, Guid.NewGuid(), DateTimeOffset.UtcNow));
        await using (var q = f.Query())
        {
            var thread = (await q.LoadAsync<ConversationThread>(fam.GThread))!;
            thread.Dismissed.ShouldNotContain("jules", "the premise: named again");
            thread.Engaged.ShouldContainKey("jules", "the premise: named again");
        }
        f.Model.Script(new FakeStep(Text: "REPLY-MARKER"));

        var tracked = await TrackAsync(() => f.Host.InvokeMessageAndWaitAsync(new ExpireApproval(fam.GThread, turn, "c1", "sent-away")));

        var events = await f.ThreadEventsAsync(fam.GThread);
        var decided = events.OfType<ApprovalDecided>().ShouldHaveSingleItem();
        decided.ShouldBe(new ApprovalDecided(turn, 1, "c1", false, null, null, "sent-away", decided.At));
        events.OfType<TurnPassed>().ShouldHaveSingleItem().ShouldBe(new TurnPassed(turn, "sent-away"));
        tracked.Sent.MessagesOf<ExecuteTool>().ShouldBeEmpty();
        (await PendingAsync(fam.GThread)).ShouldBeEmpty();
        f.Tools.Danger.Runs.ShouldBe(0);
    }

    /// <summary>F1 at the grant: the agent was named again after the Send away; a yes on the stopped turn's card is still a decline.</summary>
    [Fact]
    public async Task a_grant_after_send_away_and_a_re_naming_is_still_a_decline()
    {
        var fam = await FamilyAsync();
        var turn = await ParkedAsync(fam, TurnMode.Optional);
        await DismissAsync(fam);
        await AppendAsync(fam.GThread, new AgentEngaged("jules", fam.Jeff, Guid.NewGuid(), DateTimeOffset.UtcNow));
        await using (var q = f.Query())
            (await q.LoadAsync<ConversationThread>(fam.GThread))!.Dismissed.ShouldNotContain("jules", "the premise: named again");
        f.Model.Script(new FakeStep(Text: "REPLY-MARKER"));

        var tracked = await TrackAsync(() => f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Url($"/api/threads/{fam.GThread}/approvals/{turn}/c1/grant");
            s.StatusCodeShouldBe(204);
        }));

        tracked.Sent.MessagesOf<ExecuteTool>().ShouldBeEmpty();
        var decided = (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldHaveSingleItem();
        decided.ShouldBe(new ApprovalDecided(turn, 1, "c1", false, null, null, "sent-away", decided.At));
        f.Tools.Danger.Runs.ShouldBe(0);
    }

    /// <summary>F1 at ask time: the agent was named again after the Send away; the stopped turn is still put no card.</summary>
    [Fact]
    public async Task a_card_asked_after_send_away_and_a_re_naming_is_still_refused()
    {
        var fam = await FamilyAsync();
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "can you tidy up the notes?");
        var turn = TurnIds.ForTrigger(trigger, "jules").Value;
        var now = DateTimeOffset.UtcNow;
        await AppendAsync(fam.GThread,
            new AgentEngaged("jules", fam.Jeff, Guid.NewGuid(), now),
            new TurnStarted(turn, fam.Amanda, "jules", trigger, TurnMode.Optional, now, Audience: [fam.Jeff, fam.Amanda]),
            new TurnStepDecided(turn, 1, trigger, "jules", null, [new RequestedCall("c1", "danger_tool", "{}")], null, [], now),
            new AgentDisengaged("jules", DisengageReason.Dismissed, fam.Amanda, now.AddSeconds(1)),
            new AgentEngaged("jules", fam.Jeff, Guid.NewGuid(), now.AddSeconds(2)));
        f.Model.Script(new FakeStep(Text: "REPLY-MARKER"));

        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(
            new ToolApprovalNeeded(fam.GThread, turn, 1, "c1", "danger_tool can't be undone.", $"person:{fam.Amanda}"));

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<ApprovalRequested>().ShouldBeEmpty();
        var denied = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        (denied.CallId, denied.Content).ShouldBe(("c1", Approvals.SentAway));
        tracked.Sent.MessagesOf<ExecuteTool>().ShouldBeEmpty();
    }

    public enum NotApplying { ListeningLapsedNotSentAway, NamedTurnsCard }

    /// <summary>
    /// A withdrawal decides under the lock, on the thread as it is when it lands: it declines only a listening turn's card whose
    /// agent was sent away while it ran. A listening that lapsed (idle or drift) without a Send away, or a named turn's card: it
    /// writes and sends nothing, and the card waits.
    /// </summary>
    [Theory]
    [InlineData(NotApplying.ListeningLapsedNotSentAway)]
    [InlineData(NotApplying.NamedTurnsCard)]
    public async Task a_send_away_withdrawal_that_does_not_apply_writes_nothing(NotApplying row)
    {
        var fam = await FamilyAsync();
        var turn = await ParkedAsync(fam, row == NotApplying.NamedTurnsCard ? TurnMode.Required : TurnMode.Optional);
        var now = DateTimeOffset.UtcNow;
        switch (row)
        {
            case NotApplying.ListeningLapsedNotSentAway:
                await AppendAsync(fam.GThread, new AgentDisengaged("jules", DisengageReason.Drift, null, now));
                break;
            default:
                await DismissAsync(fam);
                break;
        }
        await using (var q = f.Query())
        {
            var thread = (await q.LoadAsync<ConversationThread>(fam.GThread))!;
            thread.Dismissed.Contains("jules").ShouldBe(row == NotApplying.NamedTurnsCard, "the row's premise");
            thread.Engaged.ContainsKey("jules").ShouldBeFalse("the row's premise");
        }
        var before = (await f.ThreadEventsAsync(fam.GThread)).Count;

        var tracked = await f.Host.InvokeMessageAndWaitAsync(new ExpireApproval(fam.GThread, turn, "c1", "sent-away"));

        (await f.ThreadEventsAsync(fam.GThread)).Count.ShouldBe(before);
        tracked.Sent.AllMessages().ShouldBeEmpty();
        (await PendingAsync(fam.GThread)).ShouldHaveSingleItem().TurnId.ShouldBe(turn);
    }
}
