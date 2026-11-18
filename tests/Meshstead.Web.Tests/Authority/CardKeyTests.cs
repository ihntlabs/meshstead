using System.Text;
using System.Text.Json.Nodes;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using Wolverine;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Authority;

/// <summary>
/// An approval binds the standing key its card showed (connections release-1, Ruling 12), in every mode. The card's standing key is
/// carried on the approved call (<see cref="ExecuteTool.CardStandingKey"/>), and the call is refused when the tool's need now names
/// another standing key, or none: between a card and its grant, a card for one account never authorises a call on another. A grant
/// "for the rest of this reply" goes further by its turn key: each later call it covers is bound to its own fresh card's standing key
/// from that call's ask to its run, not to the first card's. So a tool whose authority depends on an account offers no turn key, or
/// puts the account in it (no connection tool offers one). Full turns with the fake model and <see cref="TestTools.AccountTool"/>,
/// whose account a test changes as reconnecting another account would.
/// </summary>
[Collection("meshstead")]
public class CardKeyTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string NoLongerApproved = "What this would change is no longer what was approved. Ask again.";
    private const string AccountA = "account-a";
    private const string AccountB = "account-b";

    private TestTools.AccountTool Tool => f.Tools.Account;

    private static FakeCall Act(string id) => new(id, "account_tool", "{}");

    private Task<SkillWorld> WorldAsync() => f.SkillWorldAsync(provider: "fake", tools: ["account_tool"]);

    /// <summary>Member A asks in their private chat; the model answers with <paramref name="script"/>, then "all done".</summary>
    private async Task<Guid> AskAsync(SkillWorld w, params FakeStep[] script)
    {
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA);
        f.Model.Script(script);
        f.Model.Reply = _ => "all done";
        await f.PostAndWaitAsync(w.MemberA, thread, "Do it on my account.");
        return thread;
    }

    /// <summary>Posts a grant and waits for everything it set going; returns its status and what it sent.</summary>
    private async Task<(int Status, ITrackedSession Tracked)> GrantAsync(Guid person, Guid thread, ApprovalRequested card, string mode)
    {
        var status = 0;
        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var r = await f.Host.Scenario(s =>
            {
                s.AsPerson(person);
                s.Post.Url($"/api/threads/{thread}/approvals/{card.TurnId}/{card.CallId}/grant?mode={mode}");
                s.IgnoreStatusCode();
            });
            status = r.Context.Response.StatusCode;
        }));
        return (status, tracked);
    }

    private async Task<ToolCallCompleted> ResultAsync(Guid thread, string callId) =>
        (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().Last(c => c.CallId == callId);

    private static ExecuteTool SentApproved(ITrackedSession tracked, string callId) =>
        tracked.Sent.AllMessages().OfType<ExecuteTool>().Where(e => e.Call.CallId == callId && e.Approved).Distinct().ShouldHaveSingleItem();

    /// <summary>Runs <paramref name="cmd"/> as the tools module receives it, and returns its one answer.</summary>
    private async Task<ToolExecuted> RunAsync(ExecuteTool cmd)
    {
        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(cmd);
        return tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().Distinct().ShouldHaveSingleItem();
    }

    /// <summary><paramref name="cmd"/> written as the outbox stores it, and read back as a redelivery reads it.</summary>
    private ExecuteTool AsStored(ExecuteTool cmd, Func<string, string>? edit = null)
    {
        var serializer = f.Host.Services.GetRequiredService<IWolverineRuntime>().Options.DefaultSerializer;
        var json = Encoding.UTF8.GetString(serializer.Write(new Envelope(cmd)));
        if (edit is not null) json = edit(json);
        return serializer.ReadFromData(typeof(ExecuteTool), new Envelope { Data = Encoding.UTF8.GetBytes(json) }).ShouldBeOfType<ExecuteTool>();
    }

    [Theory]
    [InlineData(ApprovalModes.Once)]
    [InlineData(ApprovalModes.Turn)]
    [InlineData(ApprovalModes.Always)]
    public async Task an_approved_call_whose_key_changed_since_the_card_is_refused(string mode)
    {
        // Given a card raised for account A
        var w = await WorldAsync();
        var thread = await AskAsync(w, new FakeStep(Calls: [Act("c1")]));
        var card = (await f.ThreadEventsAsync(thread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        card.StandingKey.ShouldBe(TestTools.AccountTool.StandingKeyFor(AccountA));
        card.TurnKey.ShouldBe(TestTools.AccountTool.TurnKey);

        // When account B is connected in its place, and the card is then granted
        Tool.Using = AccountB;
        var (status, tracked) = await GrantAsync(w.MemberA, thread, card, mode);

        // Then the call is refused and nothing acted on either account
        status.ShouldBe(204);
        var result = await ResultAsync(thread, "c1");
        (result.Outcome, result.Content).ShouldBe((ToolOutcome.Refused, NoLongerApproved));
        Tool.RanOn.ShouldBeEmpty();
        SentApproved(tracked, "c1").CardStandingKey.ShouldBe(TestTools.AccountTool.StandingKeyFor(AccountA));
    }

    [Theory]
    [InlineData(ApprovalModes.Once)]
    [InlineData(ApprovalModes.Turn)]
    [InlineData(ApprovalModes.Always)]
    public async Task an_approved_call_whose_key_is_unchanged_runs(string mode)
    {
        // Given a card raised for account A
        var w = await WorldAsync();
        var thread = await AskAsync(w, new FakeStep(Calls: [Act("c1")]));
        var card = (await f.ThreadEventsAsync(thread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();

        // When it is granted with account A still connected
        var (status, tracked) = await GrantAsync(w.MemberA, thread, card, mode);

        // Then it runs, on account A
        status.ShouldBe(204);
        SentApproved(tracked, "c1").CardStandingKey.ShouldBe(TestTools.AccountTool.StandingKeyFor(AccountA));
        (await ResultAsync(thread, "c1")).Outcome.ShouldBe(ToolOutcome.Succeeded);
        Tool.RanOn.ShouldBe([AccountA]);
    }

    /// <summary>
    /// The comparison is ordinal and whole: a key that differs only in case, extends the card's, differs only by a trailing space, or
    /// is now absent, is another key. (A recipient set that grows is the prefix case: <c>mail-to:me|a</c> against <c>mail-to:me|a,b</c>.)
    /// </summary>
    [Theory]
    [InlineData("ACCOUNT-A")]
    [InlineData("account-a-2")]
    [InlineData("account-a ")]
    [InlineData("")]
    public async Task an_approved_call_whose_key_differs_from_the_card_in_any_way_is_refused(string now)
    {
        // Given a card raised for account A
        var w = await WorldAsync();
        var thread = await AskAsync(w, new FakeStep(Calls: [Act("c1")]));
        var card = (await f.ThreadEventsAsync(thread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        card.StandingKey.ShouldBe(TestTools.AccountTool.StandingKeyFor(AccountA));

        // When what is connected now names a key that is almost A's, or no key at all, and the card is approved once
        Tool.Using = now;
        (await GrantAsync(w.MemberA, thread, card, ApprovalModes.Once)).Status.ShouldBe(204);

        // Then the call is refused and acted on nothing
        var result = await ResultAsync(thread, "c1");
        (result.Outcome, result.Content).ShouldBe((ToolOutcome.Refused, NoLongerApproved));
        Tool.RanOn.ShouldBeEmpty();
    }

    [Fact]
    public async Task an_empty_card_key_binds_as_any_other_key_does()
    {
        // Given a call approved once under a card whose standing key was empty
        var w = await WorldAsync();
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA);
        var cmd = new ExecuteTool(thread, Guid.NewGuid(), 1, new ToolCall("c1", "account_tool", "{}"),
            new TurnContextWire(w.Org, w.PrivateA, thread, w.MemberA, [w.MemberA], SkillWorld.Agent, Guid.NewGuid()),
            DateTimeOffset.UtcNow.AddMinutes(1), Approved: true, ApprovedTarget: $"person:{w.MemberA}", CardStandingKey: "");

        // When it runs while the tool's need names account A's key
        var ran = await RunAsync(cmd);

        // Then it is refused: an empty key is a key, not "none"
        (ran.Outcome, ran.Content).ShouldBe((ToolOutcome.Refused, NoLongerApproved));
        Tool.RanOn.ShouldBeEmpty();
    }

    /// <summary>Member A asks the agent in the shared room for the room's account; the admin is in the room too. Returns the thread and the card.</summary>
    private async Task<(Guid Thread, ApprovalRequested Card)> SharedRoomCardAsync(SkillWorld w)
    {
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Put.Json(new[] { w.Admin, w.MemberA, w.MemberB }).ToUrl($"/api/rooms/{w.Shared}/people");
            s.StatusCodeShouldBe(204);
        });
        Tool.RoomTarget = true;
        var thread = await f.StartThreadAsync(w.MemberA, w.Shared);
        f.Model.Script(new FakeStep(Calls: [Act("c1")]));
        f.Model.Reply = _ => "all done";
        await f.PostAndWaitAsync(w.MemberA, thread, $"@{SkillWorld.Agent} do it on the room's account.");
        var card = (await f.ThreadEventsAsync(thread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        (card.Owner, card.Target).ShouldBe((w.MemberA, $"room:{w.Shared}"));
        card.Audience.ShouldContain(w.Admin);
        return (thread, card);
    }

    [Fact]
    public async Task an_admins_approval_on_the_askers_behalf_in_a_shared_room_is_refused_when_the_key_changed()
    {
        // Given a card for the room's account A, asked by a member in a shared room
        var w = await WorldAsync();
        var (thread, card) = await SharedRoomCardAsync(w);

        // When account B is connected in its place, and an admin approves it once, on the asker's behalf
        Tool.Using = AccountB;
        (await GrantAsync(w.Admin, thread, card, ApprovalModes.Once)).Status.ShouldBe(204);

        // Then the call is refused and acted on nothing
        var decided = (await f.ThreadEventsAsync(thread)).OfType<ApprovalDecided>().ShouldHaveSingleItem();
        (decided.Granted, decided.By, decided.OnBehalfOf).ShouldBe((true, (Guid?)w.Admin, (Guid?)w.MemberA));
        var result = await ResultAsync(thread, "c1");
        (result.Outcome, result.Content).ShouldBe((ToolOutcome.Refused, NoLongerApproved));
        Tool.RanOn.ShouldBeEmpty();
    }

    [Fact]
    public async Task an_admins_approval_on_the_askers_behalf_in_a_shared_room_runs_when_the_key_is_unchanged()
    {
        // Given a card for the room's account A, asked by a member in a shared room
        var w = await WorldAsync();
        var (thread, card) = await SharedRoomCardAsync(w);

        // When an admin approves it once, on the asker's behalf, with A still connected
        var (status, tracked) = await GrantAsync(w.Admin, thread, card, ApprovalModes.Once);

        // Then it runs, on A, and the call carried A's key
        status.ShouldBe(204);
        (await ResultAsync(thread, "c1")).Outcome.ShouldBe(ToolOutcome.Succeeded);
        Tool.RanOn.ShouldBe([AccountA]);
        SentApproved(tracked, "c1").CardStandingKey.ShouldBe(TestTools.AccountTool.StandingKeyFor(AccountA));
    }

    [Fact]
    public async Task a_call_its_turn_allowance_covers_is_refused_when_its_key_changed_before_it_ran()
    {
        // Given a turn that acts twice, its first card allowed for the turn under account A
        var w = await WorldAsync();
        var thread = await AskAsync(w, new FakeStep(Calls: [Act("c1")]), new FakeStep(Calls: [Act("c2")]));
        var card = (await f.ThreadEventsAsync(thread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        // When account B is connected between the second call's cover (under A) and its run
        Tool.AfterAsk = call =>
        {
            if (call.CallId == "c2") Tool.Using = AccountB;
        };
        var (status, tracked) = await GrantAsync(w.MemberA, thread, card, ApprovalModes.Turn);

        // Then the first ran on A; the second, covered under A's key, is refused and acts on nothing
        status.ShouldBe(204);
        var events = await f.ThreadEventsAsync(thread);
        events.OfType<ApprovalDecided>().Select(d => (d.CallId, d.Mode)).ShouldBe([("c1", ApprovalModes.Turn), ("c2", ApprovalModes.TurnAllowance)]);
        var second = events.OfType<ToolCallCompleted>().Single(c => c.CallId == "c2");
        (second.Outcome, second.Content).ShouldBe((ToolOutcome.Refused, NoLongerApproved));
        Tool.RanOn.ShouldBe([AccountA]);
        SentApproved(tracked, "c2").CardStandingKey.ShouldBe(TestTools.AccountTool.StandingKeyFor(AccountA));
    }

    [Fact]
    public async Task a_call_its_standing_rule_covers_is_refused_when_its_key_changed_before_it_ran()
    {
        // Given "always allow" for account A, given on an earlier turn
        var w = await WorldAsync();
        var first = await AskAsync(w, new FakeStep(Calls: [Act("c1")]));
        var card = (await f.ThreadEventsAsync(first)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        (await GrantAsync(w.MemberA, first, card, ApprovalModes.Always)).Status.ShouldBe(204);
        Tool.RanOn.ShouldBe([AccountA]);

        // When a later call is covered by that rule, and account B is connected before it runs
        Tool.AfterAsk = _ => Tool.Using = AccountB;
        var thread = await AskAsync(w, new FakeStep(Calls: [Act("c1")]));

        // Then the rule's grant is refused, and nothing acted on B
        var events = await f.ThreadEventsAsync(thread);
        events.OfType<ApprovalDecided>().ShouldHaveSingleItem().Mode.ShouldBe(ApprovalModes.StandingRule);
        var result = events.OfType<ToolCallCompleted>().Single(c => c.CallId == "c1");
        (result.Outcome, result.Content).ShouldBe((ToolOutcome.Refused, NoLongerApproved));
        Tool.RanOn.ShouldBe([AccountA]);
    }

    [Fact]
    public async Task a_job_turns_call_whose_key_changed_since_the_card_is_refused()
    {
        // Given a card raised by the owner's own job run, for account A
        var w = await WorldAsync();
        var job = JobTestData.Weekly(w, "Account check", "Act on my account.");
        await f.InsertJobsAsync(job);
        f.Model.Reply = _ => "all done";
        f.Model.Script(new FakeStep(Calls: [Act("c1")]));
        await f.TickJobsAsync(JobTestData.MondayAt8NewYork.AddSeconds(5));
        var briefs = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        var card = (await f.ThreadEventsAsync(briefs)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        (card.Owner, card.StandingKey).ShouldBe((w.MemberA, TestTools.AccountTool.StandingKeyFor(AccountA)));

        // When account B is connected in its place, and the owner approves once
        Tool.Using = AccountB;
        (await GrantAsync(w.MemberA, briefs, card, ApprovalModes.Once)).Status.ShouldBe(204);

        // Then the call is refused and acted on nothing
        var refused = await ResultAsync(briefs, "c1");
        (refused.Outcome, refused.Content).ShouldBe((ToolOutcome.Refused, NoLongerApproved));
        Tool.RanOn.ShouldBeEmpty();

        // The control, on the same path: next week's run asks under account B, and approved once, it runs on B
        f.Model.Script(new FakeStep(Calls: [Act("c1")]));
        await f.TickJobsAsync(JobTestData.NextMondayAt8NewYork.AddSeconds(5));
        var next = (await f.ThreadEventsAsync(briefs)).OfType<ApprovalRequested>().Last();
        next.StandingKey.ShouldBe(TestTools.AccountTool.StandingKeyFor(AccountB));
        (await GrantAsync(w.MemberA, briefs, next, ApprovalModes.Once)).Status.ShouldBe(204);
        Tool.RanOn.ShouldBe([AccountB]);
    }

    [Fact]
    public async Task a_redelivered_call_whose_key_changed_is_refused_again()
    {
        // Given a call approved once for account A, refused because account B was connected before it ran
        var w = await WorldAsync();
        var thread = await AskAsync(w, new FakeStep(Calls: [Act("c1")]));
        var card = (await f.ThreadEventsAsync(thread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        Tool.Using = AccountB;
        var (_, tracked) = await GrantAsync(w.MemberA, thread, card, ApprovalModes.Once);
        (await ResultAsync(thread, "c1")).Outcome.ShouldBe(ToolOutcome.Refused);

        // When the same call is delivered again, read back as the outbox stored it, twice
        var stored = AsStored(SentApproved(tracked, "c1"));
        var again = await RunAsync(stored);
        var thirdTime = await RunAsync(stored);

        // Then each delivery is refused, and nothing acted on B: the stored call kept its card's key
        (again.Outcome, again.Content).ShouldBe((ToolOutcome.Refused, NoLongerApproved));
        (thirdTime.Outcome, thirdTime.Content).ShouldBe((ToolOutcome.Refused, NoLongerApproved));
        Tool.RanOn.ShouldBeEmpty();
        stored.CardStandingKey.ShouldBe(TestTools.AccountTool.StandingKeyFor(AccountA));

        // The control: with account A connected again, that same stored call runs, on A
        Tool.Using = AccountA;
        (await RunAsync(stored)).Outcome.ShouldBe(ToolOutcome.Succeeded);
        Tool.RanOn.ShouldBe([AccountA]);
    }

    [Fact]
    public async Task a_message_from_before_the_card_key_runs_as_before()
    {
        // Given a call approved once by a build from before the card key: it carries none
        var w = await WorldAsync();
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA);
        var current = new ExecuteTool(thread, Guid.NewGuid(), 1, new ToolCall("c1", "account_tool", "{}"),
            new TurnContextWire(w.Org, w.PrivateA, thread, w.MemberA, [w.MemberA], SkillWorld.Agent, Guid.NewGuid()),
            DateTimeOffset.UtcNow.AddMinutes(1), Approved: true, ApprovedTarget: $"person:{w.MemberA}",
            CardStandingKey: TestTools.AccountTool.StandingKeyFor(AccountA));
        var old = AsStored(current, json =>
        {
            var node = JsonNode.Parse(json)!.AsObject();
            var name = node.Select(p => p.Key).Single(k => k.Equals("CardStandingKey", StringComparison.OrdinalIgnoreCase));
            node[name]!.GetValue<string>().ShouldBe(TestTools.AccountTool.StandingKeyFor(AccountA), "the field really was written");
            node.Remove(name);
            return node.ToJsonString();
        });
        old.CardStandingKey.ShouldBeNull();

        // When it runs with account B connected
        Tool.Using = AccountB;
        var ran = await RunAsync(old);

        // Then it runs as it did before: approved once, with no key to compare
        ran.Outcome.ShouldBe(ToolOutcome.Succeeded);
        Tool.RanOn.ShouldBe([AccountB]);

        // The control: the same call carrying its card's key for account A is refused
        var refused = await RunAsync(current with { Call = current.Call with { CallId = "c2" } });
        (refused.Outcome, refused.Content).ShouldBe((ToolOutcome.Refused, NoLongerApproved));
        Tool.RanOn.ShouldBe([AccountB]);
    }

    private async Task<Room> RoomAsync(Guid id)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<Room>(id)).ShouldNotBeNull();
    }
}
