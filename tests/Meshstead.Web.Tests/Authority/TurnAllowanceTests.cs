using System.Text.Json;
using Marten;
using Microsoft.Extensions.AI;
using Meshstead.Orgs;
using Meshstead.Messages;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Turns;
using Meshstead.Web.Tests.Api;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Authority;

/// <summary>
/// "Approve once, or allow for this turn" (Task 18). Approving a card for the turn lets the same turn's later calls with
/// the same tool, target and turn key run without a card; nothing else. Only the card's own asker may widen it; an
/// allowance never outlives its turn, never runs what a tool refuses outright, and is checked again against the org
/// as it is when it is used. Full turns, with the fake model, the stub web and the fake sandbox.
/// </summary>
[Collection("meshstead")]
public class TurnAllowanceTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string AcctC = "acct-c";
    private const string AcctD = "acct-d";
    private const string AcctE = "acct-e";
    private const string CantWiden = "This approval can't be widened.";

    private static readonly string[] AgentTools = ["account_tool", "terminal", "list_clear", "list_add", "danger_tool", "target_tool", "secret_tool"];

    private FakeSandbox Sandbox => f.Sandbox;

    private Task<Family> FamilyAsync() => f.FamilyAsync(provider: "fake", tools: AgentTools);

    private int RanOn(string account) => f.Tools.Account.RanOn.Count(a => a == account);

    /// <summary>What the model was last told for call <paramref name="callId"/> (the newest such call: an earlier turn may have used the id): its newest prompt holds every result so far.</summary>
    private string ResultOf(string callId) =>
        f.Model.Calls[^1].Where(m => m.Role == ChatRole.Tool).SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .Last(r => r.CallId == callId).Result!.ToString()!;

    private static FakeCall Account(string id, string account = AcctC) => new(id, "account_tool", JsonSerializer.Serialize(new { account }));
    private static FakeCall Terminal(string id, string command) => new(id, "terminal", JsonSerializer.Serialize(new { command }));
    private static FakeCall Clear(string id, string name) => new(id, "list_clear", JsonSerializer.Serialize(new { name }));

    /// <summary><paramref name="person"/> posts <paramref name="text"/>; the model answers with <paramref name="script"/>, then "all done".</summary>
    private async Task<IReadOnlyList<object>> AskAsync(Guid person, Guid thread, string text, params FakeStep[] script)
    {
        f.Model.Script(script);
        f.Model.Reply = _ => "all done";
        await f.PostAndWaitAsync(person, thread, text);
        return await f.ThreadEventsAsync(thread);
    }

    private static string Url(Guid thread, ApprovalRequested a, string verb, string? mode) =>
        $"/api/threads/{thread}/approvals/{a.TurnId}/{a.CallId}/{verb}" + (mode is null ? "" : $"?mode={mode}");

    /// <summary>Posts a decision and waits for everything it set going (the tool, the turn's next steps) to finish.</summary>
    private async Task<(int Status, string Body, ITrackedSession Tracked)> DecideTrackedAsync(Guid person, Guid thread, ApprovalRequested a,
        string verb = "grant", string? mode = null)
    {
        var status = 0;
        var body = "";
        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Url(Url(thread, a, verb, mode)); s.IgnoreStatusCode(); });
            status = r.Context.Response.StatusCode;
            body = await r.ReadAsTextAsync();
        }));
        return (status, body, tracked);
    }

    private async Task<int> DecideAsync(Guid person, Guid thread, ApprovalRequested a, string verb = "grant", string? mode = null) =>
        (await DecideTrackedAsync(person, thread, a, verb, mode)).Status;

    private async Task<List<JsonElement>> CardsAsync(Guid person, Guid thread)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url($"/api/threads/{thread}/approvals"); s.StatusCodeShouldBe(200); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private static string? Text(JsonElement card, string name) =>
        card.GetProperty(name).ValueKind == JsonValueKind.Null ? null : card.GetProperty(name).GetString();

    private static bool Flag(JsonElement card, string name) => card.GetProperty(name).GetBoolean();

    private async Task<TurnRecord> RecordAsync(Guid turn)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
    }

    private async Task<List<PendingApproval>> PendingAsync(Guid thread)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<ConversationThread>(thread))!.PendingApprovals.Values.ToList();
    }

    private static string Title(string problem) => JsonDocument.Parse(problem).RootElement.GetProperty("title").GetString()!;

    /// <summary>The one card of the latest turn: asked for, and still waiting.</summary>
    private static ApprovalRequested Asked(IReadOnlyList<object> events, string callId) =>
        events.OfType<ApprovalRequested>().Single(a => a.CallId == callId);

    [Fact]
    public async Task the_card_for_an_account_tool_can_be_allowed_for_the_turn()
    {
        var fam = await FamilyAsync();

        var events = await AskAsync(fam.Jeff, fam.GThread, "@jules Do it.", new FakeStep(Calls: [Account("c1", AcctC)]));

        var asked = Asked(events, "c1");
        asked.TurnKey.ShouldBe(TestTools.AccountTool.TurnKey);
        asked.StandingKey.ShouldBe(TestTools.AccountTool.StandingKeyFor(AcctC));
        asked.StandingLabel.ShouldBe($"Use account_tool on {AcctC} without asking first");
        // The turn's button says it covers account_tool for the rest of this reply, not only one account.
        asked.TurnLabel.ShouldBe("Use account_tool, for the rest of this reply");
        var card = (await CardsAsync(fam.Jeff, fam.GThread)).ShouldHaveSingleItem();
        Text(card, "turnKey").ShouldBe(TestTools.AccountTool.TurnKey);
        Text(card, "turnLabel").ShouldBe("Use account_tool, for the rest of this reply");
        Text(card, "standingKey").ShouldBe(TestTools.AccountTool.StandingKeyFor(AcctC));
        Text(card, "standingLabel").ShouldBe($"Use account_tool on {AcctC} without asking first");
        Flag(card, "canAllowTurn").ShouldBeTrue();
        Flag(card, "canAlwaysAllow").ShouldBeTrue("his own card, with a standing key (Task 19)");
        (await PendingAsync(fam.GThread)).ShouldHaveSingleItem().TurnKey.ShouldBe(TestTools.AccountTool.TurnKey);
        (await PendingAsync(fam.GThread)).ShouldHaveSingleItem().TurnLabel.ShouldBe("Use account_tool, for the rest of this reply");
    }

    [Fact]
    public async Task allowed_for_the_turn_later_calls_with_the_same_turn_key_run_without_a_card()
    {
        var fam = await FamilyAsync();
        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff);
        await jeff.JoinAsync(fam.GThread);
        f.Model.Script(
            new FakeStep(Calls: [Account("c2", AcctC)]),
            new FakeStep(Calls: [Account("c3", AcctD)]),
            new FakeStep(Calls: [Account("c4", AcctE)]));
        f.Model.Reply = _ => "all done";
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules Do some things.");
        var asked = Asked(await f.ThreadEventsAsync(fam.GThread), "c2");
        var sent = await jeff.WaitForAsync((n, _) => n == "approvalRequested");
        sent.GetProperty("turnKey").GetString().ShouldBe(TestTools.AccountTool.TurnKey);
        sent.GetProperty("turnLabel").GetString().ShouldBe("Use account_tool, for the rest of this reply");
        sent.GetProperty("canAllowTurn").GetBoolean().ShouldBeTrue();
        sent.GetProperty("canAlwaysAllow").GetBoolean().ShouldBeTrue();
        sent.GetProperty("standingKey").GetString().ShouldBe(TestTools.AccountTool.StandingKeyFor(AcctC));
        sent.GetProperty("standingLabel").GetString().ShouldBe($"Use account_tool on {AcctC} without asking first");

        (await DecideAsync(fam.Jeff, fam.GThread, asked, mode: "turn")).ShouldBe(204);

        RanOn(AcctC).ShouldBe(1);
        RanOn(AcctD).ShouldBe(1);
        RanOn(AcctE).ShouldBe(1);
        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<ApprovalRequested>().Select(a => a.CallId).ShouldBe(["c2", "c3", "c4"]);
        var decided = events.OfType<ApprovalDecided>().ToList();
        decided.Select(d => (d.CallId, d.Granted, d.By, d.Mode)).ShouldBe(
        [
            ("c2", true, (Guid?)fam.Jeff, ApprovalModes.Turn),
            ("c3", true, fam.Jeff, ApprovalModes.TurnAllowance),
            ("c4", true, fam.Jeff, ApprovalModes.TurnAllowance),
        ]);
        (decided[0].AllowTool, decided[0].AllowTarget, decided[0].AllowKey).ShouldBe(("account_tool", $"person:{fam.Jeff}", TestTools.AccountTool.TurnKey));
        decided.Skip(1).ShouldAllBe(d => d.AllowTool == null && d.OnBehalfOf == null && d.CallsEndBy != null);
        events.OfType<ToolCallCompleted>().Select(c => (c.CallId, c.Outcome, c.Content)).ShouldBe(
            [("c2", ToolOutcome.Succeeded, $"acted on {AcctC}"), ("c3", ToolOutcome.Succeeded, $"acted on {AcctD}"), ("c4", ToolOutcome.Succeeded, $"acted on {AcctE}")]);
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        (await RecordAsync(asked.TurnId)).Allowances.ShouldBe([new TurnAllowance("account_tool", $"person:{fam.Jeff}", TestTools.AccountTool.TurnKey, fam.Jeff)]);
        (await PendingAsync(fam.GThread)).ShouldBeEmpty();
        // The agent is told how each was approved: the card by its giver for the reply, the later two by that allowance.
        ResultOf("c2").ShouldStartWith("Approved by Jeff for the rest of this reply.\n<tool_output");
        ResultOf("c3").ShouldStartWith("Allowed by Jeff for this reply.\n<tool_output");
        ResultOf("c4").ShouldStartWith("Allowed by Jeff for this reply.\n<tool_output");

        // The hub's messages to a connection keep their order: once the turn's end has come, every card would have.
        await jeff.WaitForAsync((n, _) => n == "turnCompleted");
        jeff.Received.Count(e => e.Name == "approvalRequested").ShouldBe(1);
    }

    [Fact]
    public async Task an_auto_approved_call_does_not_park_the_turn()
    {
        var fam = await FamilyAsync();
        var events = await AskAsync(fam.Jeff, fam.GThread, "@jules Do some things.",
            new FakeStep(Calls: [Account("c1", AcctC)]),
            new FakeStep(Calls: [Account("c2", AcctD)]),
            new FakeStep("Both done."));
        events.OfType<TurnParked>().ShouldHaveSingleItem("the first card parks it");

        (await DecideAsync(fam.Jeff, fam.GThread, Asked(events, "c1"), mode: "turn")).ShouldBe(204);

        var after = (await f.ThreadEventsAsync(fam.GThread)).SkipWhile(e => e is not ApprovalDecided).ToList();
        after.OfType<ApprovalDecided>().Last().Mode.ShouldBe(ApprovalModes.TurnAllowance);
        after.OfType<TurnParked>().ShouldBeEmpty();
        after.OfType<TurnResumed>().ShouldHaveSingleItem("only the first card's grant resumes it");
        after.OfType<ToolCallCompleted>().Select(c => c.Outcome).ShouldBe([ToolOutcome.Succeeded, ToolOutcome.Succeeded]);
        after.OfType<TurnCompleted>().ShouldHaveSingleItem();
        (await f.AgentMessagesAsync(fam.GThread)).Select(m => m.Text).ShouldBe(["Both done."]);
    }

    [Fact]
    public async Task approve_once_covers_only_that_call()
    {
        var fam = await FamilyAsync();
        var events = await AskAsync(fam.Jeff, fam.GThread, "@jules Do it.",
            new FakeStep(Calls: [Account("c1", AcctC)]),
            new FakeStep(Calls: [Account("c2", AcctD)]));

        (await DecideAsync(fam.Jeff, fam.GThread, Asked(events, "c1"), mode: "once")).ShouldBe(204);

        RanOn(AcctC).ShouldBe(1);
        RanOn(AcctD).ShouldBe(0);
        var after = await f.ThreadEventsAsync(fam.GThread);
        var decided = after.OfType<ApprovalDecided>().ShouldHaveSingleItem();
        decided.Mode.ShouldBe(ApprovalModes.Once);
        (decided.AllowTool, decided.AllowTarget, decided.AllowKey).ShouldBe((null, null, null));
        (await PendingAsync(fam.GThread)).ShouldHaveSingleItem().CallId.ShouldBe("c2");
        (await RecordAsync(decided.TurnId)).Allowances.ShouldBeEmpty();
    }

    [Fact]
    public async Task allow_for_this_turn_stops_applying_on_the_next_turn()
    {
        var fam = await FamilyAsync();
        var first = await AskAsync(fam.Jeff, fam.GThread, "@jules Do it.", new FakeStep(Calls: [Account("c1", AcctC)]));
        (await DecideAsync(fam.Jeff, fam.GThread, Asked(first, "c1"), mode: "turn")).ShouldBe(204);
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnCompleted>().ShouldHaveSingleItem();

        var events = await AskAsync(fam.Jeff, fam.GThread, "@jules And another.", new FakeStep(Calls: [Account("c1", AcctD)]));

        var second = events.OfType<ApprovalRequested>().ToList();
        second.Count.ShouldBe(2);
        second[1].TurnId.ShouldNotBe(second[0].TurnId);
        (await PendingAsync(fam.GThread)).ShouldHaveSingleItem().TurnId.ShouldBe(second[1].TurnId);
        events.OfType<ApprovalDecided>().ShouldHaveSingleItem();
        RanOn(AcctD).ShouldBe(0);
        (await RecordAsync(second[1].TurnId)).Allowances.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_destructive_tool_is_approved_once_only()
    {
        var fam = await FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        await f.SeedListAsync(org, $"person:{fam.Jeff}", "One", fam.Jeff, "an item");
        await f.SeedListAsync(org, $"person:{fam.Jeff}", "Later", fam.Jeff, "an item");
        var events = await AskAsync(fam.Jeff, fam.PJThread, "Clear it, fill it, clear it.",
            new FakeStep(Calls: [Clear("c1", "One")]),
            new FakeStep(Calls: [new FakeCall("c2", "list_add", JsonSerializer.Serialize(new { name = "One", items = new[] { "again" } }))]),
            new FakeStep(Calls: [Clear("c3", "one")]));
        var asked = Asked(events, "c1");
        (asked.TurnKey, asked.TurnLabel, asked.StandingKey, asked.StandingLabel).ShouldBe((null, null, null, null));
        var card = (await CardsAsync(fam.Jeff, fam.PJThread)).ShouldHaveSingleItem();
        Text(card, "turnLabel").ShouldBeNull();
        Flag(card, "canAllowTurn").ShouldBeFalse();
        Flag(card, "canAlwaysAllow").ShouldBeFalse();
        Text(card, "standingKey").ShouldBeNull();

        foreach (var mode in new[] { "turn", "always", "sometimes" })
        {
            var widened = await DecideTrackedAsync(fam.Jeff, fam.PJThread, asked, mode: mode);
            widened.Status.ShouldBe(400, mode);
            if (mode != "sometimes") Title(widened.Body).ShouldBe(CantWiden, mode);
        }
        (await f.ThreadEventsAsync(fam.PJThread)).OfType<ApprovalDecided>().ShouldBeEmpty();
        (await f.AllListsAsync()).Count.ShouldBe(2);

        (await DecideAsync(fam.Jeff, fam.PJThread, asked)).ShouldBe(204);

        // Once ran c1. The list made again under that name in the same turn is asked about again: nothing covers it.
        var after = await f.ThreadEventsAsync(fam.PJThread);
        after.OfType<ApprovalRequested>().Select(a => a.CallId).ShouldBe(["c1", "c3"]);
        after.OfType<ApprovalDecided>().Select(d => d.Mode).ShouldBe([ApprovalModes.Once]);
        after.OfType<ToolCallCompleted>().Select(c => (c.CallId, c.Outcome)).ShouldBe([("c1", ToolOutcome.Succeeded), ("c2", ToolOutcome.Succeeded)]);
        var pending = (await PendingAsync(fam.PJThread)).ShouldHaveSingleItem();
        (pending.CallId, pending.TurnKey).ShouldBe(("c3", null));
        (await f.AllListsAsync()).Select(l => l.Name).Order().ShouldBe(["Later", "One"]);
    }

    [Fact]
    public async Task a_grant_under_a_key_the_tool_no_longer_offers_runs_nothing()
    {
        var fam = await FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        await f.SeedListAsync(org, $"person:{fam.Jeff}", "One", fam.Jeff, "an item");
        var events = await AskAsync(fam.Jeff, fam.PJThread, "Clear it, fill it, clear it.",
            new FakeStep(Calls: [Clear("c1", "One")]),
            new FakeStep(Calls: [new FakeCall("c2", "list_add", JsonSerializer.Serialize(new { name = "One", items = new[] { "again" } }))]),
            new FakeStep(Calls: [Clear("c3", "one")]));
        var asked = Asked(events, "c1");
        // The card as it was stored before a deploy that took its key away: it still offers the reply.
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var thread = (await session.LoadAsync<ConversationThread>(fam.PJThread))!;
            var stored = thread.PendingApprovals.Values.Single();
            (stored.TurnKey, stored.TurnLabel).ShouldBe((null, null));
            stored.TurnKey = "destructive:list_clear:one";
            stored.TurnLabel = "Delete a list named “One” again, for the rest of this reply";
            session.Store(thread);
            await session.SaveChangesAsync();
        }

        // The grant is accepted, because the stored card offers it; the tool no longer finds that key, so nothing is deleted.
        (await DecideAsync(fam.Jeff, fam.PJThread, asked, mode: "turn")).ShouldBe(204);

        var after = await f.ThreadEventsAsync(fam.PJThread);
        var refused = after.OfType<ToolCallCompleted>().Single(c => c.CallId == "c1");
        (refused.Outcome, refused.Content).ShouldBe((ToolOutcome.Refused, "What this would change is no longer what was approved. Ask again."));
        (await f.AllListsAsync()).Select(l => l.Name).ShouldBe(["One"]);
        // The allowance recorded under the old key covers nothing later in the turn: c3 is asked about, with no key.
        var pending = (await PendingAsync(fam.PJThread)).ShouldHaveSingleItem();
        (pending.CallId, pending.TurnKey).ShouldBe(("c3", null));
    }

    [Fact]
    public async Task someone_who_may_not_approve_is_refused_403_whatever_the_mode()
    {
        var fam = await FamilyAsync();
        var sam = (await f.AddPersonAsync(fam.Jeff, "Sam")).PersonId;
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff, fam.Amanda, sam }).ToUrl($"/api/rooms/{fam.G}/people"); s.StatusCodeShouldBe(204); });
        // Amanda's two cards on the room's workspace: one that offers "for this turn", one that offers no widening.
        var events = await AskAsync(fam.Amanda, fam.GThread, "@jules tidy up",
            new FakeStep(Calls: [Terminal("c1", "echo x >> .bashrc"), Terminal("c2", "rm -rf . && git push --force")]));
        var keyed = Asked(events, "c1");
        var unkeyed = Asked(events, "c2");
        (keyed.TurnKey, unkeyed.TurnKey).ShouldBe(("danger:settings-file", null));

        // Sam sees both and may approve neither: 403 for every mode, never the 400 that would say what the card offers.
        foreach (var (card, mode) in new[] { (keyed, "always"), (keyed, "turn"), (unkeyed, "turn"), (unkeyed, "always"), (keyed, (string?)null) })
            (await DecideAsync(sam, fam.GThread, card, mode: mode)).ShouldBe(403, $"{card.CallId} {mode}");
        // The asker, who may approve, is told the card can't be widened.
        (await DecideAsync(fam.Amanda, fam.GThread, unkeyed, mode: "turn")).ShouldBe(400);
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldBeEmpty();
        Sandbox.Runs.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_card_from_before_turn_labels_is_not_allowed_for_the_turn_but_is_approved_once()
    {
        var fam = await FamilyAsync();
        var events = await AskAsync(fam.Jeff, fam.GThread, "@jules Do it.", new FakeStep(Calls: [Account("c1", AcctC)]));
        var asked = Asked(events, "c1");
        // The shape an older card has: a turn key, and no words for what it covers.
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var thread = (await session.LoadAsync<ConversationThread>(fam.GThread))!;
            var pending = thread.PendingApprovals.Values.Single();
            (pending.TurnKey, pending.TurnLabel).ShouldBe((TestTools.AccountTool.TurnKey, "Use account_tool, for the rest of this reply"));
            pending.TurnLabel = null;
            session.Store(thread);
            await session.SaveChangesAsync();
        }

        var turn = await DecideTrackedAsync(fam.Jeff, fam.GThread, asked, mode: "turn");
        turn.Status.ShouldBe(400);
        Title(turn.Body).ShouldBe(CantWiden);
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldBeEmpty();

        (await DecideAsync(fam.Jeff, fam.GThread, asked)).ShouldBe(204);
        var decided = (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldHaveSingleItem();
        (decided.Granted, decided.Mode, decided.AllowKey).ShouldBe((true, ApprovalModes.Once, null));
    }

    [Fact]
    public async Task a_destructive_tool_that_names_no_need_is_approved_once_only()
    {
        var fam = await FamilyAsync();

        var events = await AskAsync(fam.Jeff, fam.PJThread, "Do it.", new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));

        var asked = Asked(events, "c1");
        (asked.TurnKey, asked.TurnLabel, asked.StandingKey, asked.StandingLabel).ShouldBe((null, null, null, null));
        var card = (await CardsAsync(fam.Jeff, fam.PJThread)).ShouldHaveSingleItem();
        Flag(card, "canAllowTurn").ShouldBeFalse();
        Flag(card, "canAlwaysAllow").ShouldBeFalse();
        var widened = await DecideTrackedAsync(fam.Jeff, fam.PJThread, asked, mode: "turn");
        widened.Status.ShouldBe(400);
        Title(widened.Body).ShouldBe(CantWiden);
    }

    [Fact]
    public async Task only_the_asker_can_allow_for_the_turn()
    {
        var fam = await FamilyAsync();
        // Amanda asks for a change to the room's workspace: Jeff, an admin in the room, may approve it once.
        var events = await AskAsync(fam.Amanda, fam.GThread, "@jules tidy up",
            new FakeStep(Calls: [Terminal("c1", "echo x >> .bashrc")]),
            new FakeStep(Calls: [Terminal("c2", "echo x >> .bashrc")]));
        var asked = Asked(events, "c1");
        asked.Target.ShouldBe($"room:{fam.G}");
        asked.TurnKey.ShouldBe("danger:settings-file");
        // The allowance covers that one danger in any later command, not only the command shown.
        asked.TurnLabel.ShouldBe("Change a settings file that other tools trust, for any command in the rest of this reply");

        var his = (await CardsAsync(fam.Jeff, fam.GThread)).ShouldHaveSingleItem();
        Flag(his, "canApprove").ShouldBeTrue();
        Flag(his, "canAllowTurn").ShouldBeFalse();
        Flag((await CardsAsync(fam.Amanda, fam.GThread)).ShouldHaveSingleItem(), "canAllowTurn").ShouldBeTrue();

        (await DecideAsync(fam.Jeff, fam.GThread, asked, mode: "turn")).ShouldBe(403);
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldBeEmpty();
        (await PendingAsync(fam.GThread)).ShouldHaveSingleItem().CallId.ShouldBe("c1");
        Sandbox.Runs.ShouldBeEmpty();

        // Once, he may; and it allows nothing more.
        (await DecideAsync(fam.Jeff, fam.GThread, asked)).ShouldBe(204);
        Sandbox.Runs.ShouldHaveSingleItem().Workspace.ShouldBe(WorkspaceKey.ForRoom(fam.G, "jules"));
        var decided = (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldHaveSingleItem();
        (decided.By, decided.OnBehalfOf, decided.Mode).ShouldBe(((Guid?)fam.Jeff, (Guid?)fam.Amanda, ApprovalModes.Once));
        (await PendingAsync(fam.GThread)).ShouldHaveSingleItem().CallId.ShouldBe("c2");
    }

    [Fact]
    public async Task an_allowance_for_one_danger_rule_does_not_cover_another()
    {
        var fam = await FamilyAsync();
        var events = await AskAsync(fam.Jeff, fam.PJThread, "Edit settings.",
            new FakeStep(Calls: [Terminal("c1", "echo x >> .bashrc")]),
            new FakeStep(Calls: [Terminal("c2", "rm -rf .")]));
        Asked(events, "c1").TurnKey.ShouldBe("danger:settings-file");

        (await DecideAsync(fam.Jeff, fam.PJThread, Asked(events, "c1"), mode: "turn")).ShouldBe(204);

        Sandbox.Runs.Select(r => r.Request.Command).ShouldBe(["echo x >> .bashrc"]);
        var pending = (await PendingAsync(fam.PJThread)).ShouldHaveSingleItem();
        (pending.CallId, pending.TurnKey).ShouldBe(("c2", "danger:delete-all"));
    }

    [Fact]
    public async Task allowances_for_delete_all_and_for_settings_file_do_not_cover_a_command_that_does_both()
    {
        var fam = await FamilyAsync();
        const string both = "rm -rf . && echo x >> .bashrc";
        var events = await AskAsync(fam.Jeff, fam.PJThread, "Start over.",
            new FakeStep(Calls: [Terminal("c1", "rm -rf .")]),
            new FakeStep(Calls: [Terminal("c2", "echo x >> .bashrc")]),
            new FakeStep(Calls: [Terminal("c3", both)]));

        (await DecideAsync(fam.Jeff, fam.PJThread, Asked(events, "c1"), mode: "turn")).ShouldBe(204);
        (await DecideAsync(fam.Jeff, fam.PJThread, Asked(await f.ThreadEventsAsync(fam.PJThread), "c2"), mode: "turn")).ShouldBe(204);

        Sandbox.Runs.Select(r => r.Request.Command).ShouldBe(["rm -rf .", "echo x >> .bashrc"]);
        var asked = Asked(await f.ThreadEventsAsync(fam.PJThread), "c3");
        (asked.TurnKey, asked.StandingKey).ShouldBe((null, null));
        var card = (await CardsAsync(fam.Jeff, fam.PJThread)).ShouldHaveSingleItem();
        Flag(card, "canApprove").ShouldBeTrue();
        Flag(card, "canAllowTurn").ShouldBeFalse();
        Flag(card, "canAlwaysAllow").ShouldBeFalse();
        Text(card, "turnKey").ShouldBeNull();

        var widened = await DecideTrackedAsync(fam.Jeff, fam.PJThread, asked, mode: "turn");
        widened.Status.ShouldBe(400);
        Title(widened.Body).ShouldBe(CantWiden);
        Sandbox.Runs.Count.ShouldBe(2);
    }

    [Fact]
    public async Task a_command_with_danger_and_secret_runs_when_each_was_allowed_for_the_turn_or_the_pair_was_and_asks_otherwise()
    {
        var fam = await FamilyAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "token", description = "A", value = "val-a-1234" }).ToUrl("/api/me/secrets/token_a");
            s.StatusCodeShouldBe(200);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "token", description = "B", value = "val-b-1234" }).ToUrl("/api/me/secrets/token_b");
            s.StatusCodeShouldBe(200);
        });
        FakeCall TerminalWithSecret(string id, string command, params string[] secrets) =>
            new(id, "terminal", JsonSerializer.Serialize(new { command, secrets }));

        const string cmd = "echo x >> .bashrc";
        var events = await AskAsync(fam.Jeff, fam.PJThread, "Edit and use secrets.",
            new FakeStep(Calls: [Terminal("c1", cmd)]),
            new FakeStep(Calls: [TerminalWithSecret("c2", "echo ok", "TOKEN_A")]),
            new FakeStep(Calls: [TerminalWithSecret("c3", cmd, "TOKEN_A")]),
            new FakeStep(Calls: [TerminalWithSecret("c4", cmd, "TOKEN_B")]),
            new FakeStep(Calls: [TerminalWithSecret("c5", cmd, "TOKEN_B")]),
            new FakeStep(Calls: [TerminalWithSecret("c6", "echo ok", "TOKEN_B")]));

        (await DecideAsync(fam.Jeff, fam.PJThread, Asked(events, "c1"), mode: "turn")).ShouldBe(204);
        (await DecideAsync(fam.Jeff, fam.PJThread, Asked(await f.ThreadEventsAsync(fam.PJThread), "c2"), mode: "turn")).ShouldBe(204);

        // c3 ran on the two allowances, with no card.
        Sandbox.Runs.Select(r => r.Request.Command).ShouldBe([cmd, "echo ok", cmd]);
        (await f.ThreadEventsAsync(fam.PJThread)).OfType<ApprovalDecided>().Last().Mode.ShouldBe(ApprovalModes.TurnAllowance);
        // c4 has one secret nobody allowed (TOKEN_B) and waits; allowed as a pair it covers c5.
        var asked = (await PendingAsync(fam.PJThread)).ShouldHaveSingleItem();
        (asked.CallId, asked.TurnKey).ShouldBe(("c4", "danger:settings-file+secret:TOKEN_B"));
        (await DecideAsync(fam.Jeff, fam.PJThread, Asked(await f.ThreadEventsAsync(fam.PJThread), "c4"), mode: "turn")).ShouldBe(204);

        Sandbox.Runs.Select(r => r.Request.Command).ShouldBe([cmd, "echo ok", cmd, cmd, cmd]);
        // The pair's allowance covers neither alone: c6 waits.
        (await PendingAsync(fam.PJThread)).ShouldHaveSingleItem().CallId.ShouldBe("c6");
    }

    [Fact]
    public async Task an_allowance_in_one_workspace_does_not_cover_another_target()
    {
        var fam = await FamilyAsync();
        // No built-in tool reaches two targets under one key in one turn, so the test tool does: Jeff's own things, then the room's.
        f.Tools.Target.ResolvesFor["c1"] = Meshstead.Scope.Person(new PersonId(fam.Jeff));
        f.Tools.Target.ResolvesFor["c2"] = Meshstead.Scope.Room(new RoomId(fam.G));
        var events = await AskAsync(fam.Jeff, fam.PJThread, "Change them.",
            new FakeStep(Calls: [new FakeCall("c1", "target_tool", "{}")]),
            new FakeStep(Calls: [new FakeCall("c2", "target_tool", "{}")]));
        (Asked(events, "c1").Target, Asked(events, "c1").TurnKey).ShouldBe(($"person:{fam.Jeff}", TestTools.TargetTool.TurnKey));

        (await DecideAsync(fam.Jeff, fam.PJThread, Asked(events, "c1"), mode: "turn")).ShouldBe(204);

        // The same tool and the same key, for the room's thing: asked again.
        f.Tools.Target.Runs.ShouldBe(1);
        var asked = Asked(await f.ThreadEventsAsync(fam.PJThread), "c2");
        (asked.Target, asked.TurnKey).ShouldBe(($"room:{fam.G}", TestTools.TargetTool.TurnKey));
        (await PendingAsync(fam.PJThread)).ShouldHaveSingleItem().CallId.ShouldBe("c2");
    }

    [Fact]
    public async Task a_call_whose_key_changed_since_it_was_allowed_is_refused()
    {
        var fam = await FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        ExecuteTool Call(string key) => new(fam.PJThread, Guid.NewGuid(), 1, new ToolCall("c1", "terminal", JsonSerializer.Serialize(new { command = "rm -rf ." })),
            new TurnContextWire(org, fam.PJ, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", Guid.NewGuid()), DateTimeOffset.UtcNow.AddMinutes(1),
            Approved: true, ApprovedTarget: $"person:{fam.Jeff}", BudgetSeconds: 60, ApprovedKey: key, ApprovedMode: ApprovalModes.Turn);
        async Task<ToolExecuted> RunAsync(ExecuteTool cmd)
        {
            var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(cmd);
            return tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().Distinct().ShouldHaveSingleItem();
        }

        // Allowed for "settings-file": the command now resolves to deleting everything.
        var refused = await RunAsync(Call("danger:settings-file"));

        refused.Outcome.ShouldBe(ToolOutcome.Refused);
        refused.Content.ShouldBe("What this would change is no longer what was approved. Ask again.");
        Sandbox.Runs.ShouldBeEmpty();

        // The control: approved under the key it does resolve to, the same call runs.
        (await RunAsync(Call("danger:delete-all"))).Outcome.ShouldBe(ToolOutcome.Succeeded);
        Sandbox.Runs.ShouldHaveSingleItem().Request.Command.ShouldBe("rm -rf .");
    }

    [Fact]
    public async Task a_denial_allows_nothing()
    {
        var fam = await FamilyAsync();
        var events = await AskAsync(fam.Jeff, fam.GThread, "@jules Do it.",
            new FakeStep(Calls: [Account("c1", AcctC)]),
            new FakeStep(Calls: [Account("c2", AcctD)]));

        (await DecideAsync(fam.Jeff, fam.GThread, Asked(events, "c1"), "deny")).ShouldBe(204);

        f.Tools.Account.Runs.ShouldBe(0);
        var decided = (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldHaveSingleItem();
        (decided.Granted, decided.Mode, decided.AllowKey).ShouldBe((false, ApprovalModes.Once, null));
        (await PendingAsync(fam.GThread)).ShouldHaveSingleItem().CallId.ShouldBe("c2");
        (await RecordAsync(decided.TurnId)).Allowances.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_listening_turn_uses_its_turn_allowance()
    {
        var fam = await FamilyAsync();
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");
        // Amanda's untagged follow-up, a listening turn: its first account call is put to her, and she allows it for the turn.
        var events = await AskAsync(fam.Amanda, fam.GThread, "anyone know?",
            new FakeStep(Calls: [Account("c1", AcctC)]),
            new FakeStep(Calls: [Account("c2", AcctD)]),
            new FakeStep("Done both."));
        var asked = Asked(events, "c1");
        (asked.Owner, asked.TurnKey).ShouldBe((fam.Amanda, TestTools.AccountTool.TurnKey));
        events.OfType<TurnStarted>().Single(t => t.TurnId == asked.TurnId).Mode.ShouldBe(TurnMode.Optional);

        (await DecideAsync(fam.Amanda, fam.GThread, asked, mode: "turn")).ShouldBe(204);

        // The next call runs with no card: the allowance covers it, as on a named turn.
        RanOn(AcctC).ShouldBe(1);
        RanOn(AcctD).ShouldBe(1);
        var after = await f.ThreadEventsAsync(fam.GThread);
        after.OfType<ApprovalDecided>().Select(d => (d.CallId, d.Granted, d.By, d.Mode)).ShouldBe(
        [
            ("c1", true, (Guid?)fam.Amanda, ApprovalModes.Turn),
            ("c2", true, fam.Amanda, ApprovalModes.TurnAllowance),
        ]);
        (await PendingAsync(fam.GThread)).ShouldBeEmpty("no card waits: the allowance granted c2 in the write that asked it");
        (await RecordAsync(asked.TurnId)).Allowances.ShouldBe([new TurnAllowance("account_tool", $"person:{fam.Amanda}", TestTools.AccountTool.TurnKey, fam.Amanda)]);
        (await f.AgentMessagesAsync(fam.GThread)).Last().Text.ShouldBe("Done both.");
    }

    [Fact]
    public async Task an_allowance_never_runs_a_call_stored_unchecked()
    {
        var fam = await FamilyAsync();
        f.Tools.Target.Resolves = Meshstead.Scope.Person(new PersonId(fam.Jeff));
        var events = await AskAsync(fam.Jeff, fam.PJThread, "Do it twice.",
            new FakeStep(Calls: [new FakeCall("c1", "target_tool", "{}")]),
            new FakeStep(Calls: [new FakeCall("c2", "target_tool", JsonSerializer.Serialize(new { note = SecretForms.Unchecked }))]));

        (await DecideAsync(fam.Jeff, fam.PJThread, Asked(events, "c1"), mode: "turn")).ShouldBe(204);

        f.Tools.Target.Runs.ShouldBe(1);
        (await f.ThreadEventsAsync(fam.PJThread)).OfType<ApprovalDecided>().ShouldHaveSingleItem().CallId.ShouldBe("c1");
        (await PendingAsync(fam.PJThread)).ShouldHaveSingleItem().CallId.ShouldBe("c2");
    }

    [Fact]
    public async Task an_approved_call_must_still_match_the_key_of_its_own_mode()
    {
        var fam = await FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        // account_tool in the family room: its turn key is "test:account", its standing key names the account.
        ExecuteTool Call(string? key, string? mode) => new(fam.GThread, Guid.NewGuid(), 1, new ToolCall("c1", "account_tool", JsonSerializer.Serialize(new { account = AcctC })),
            new TurnContextWire(org, fam.G, fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], "jules", Guid.NewGuid()), DateTimeOffset.UtcNow.AddMinutes(1),
            Approved: true, ApprovedTarget: $"person:{fam.Jeff}", ApprovedKey: key, ApprovedMode: mode);
        async Task<ToolExecuted> RunAsync(ExecuteTool cmd)
        {
            var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(cmd);
            return tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().Distinct().ShouldHaveSingleItem();
        }

        var standing = TestTools.AccountTool.StandingKeyFor(AcctC);
        (string? Key, string? Mode)[] refused =
        [
            (standing, ApprovalModes.Turn),
            (standing, ApprovalModes.TurnAllowance),
            (TestTools.AccountTool.TurnKey, ApprovalModes.Always),
            (TestTools.AccountTool.TurnKey, ApprovalModes.StandingRule),
            (TestTools.AccountTool.TurnKey, null),
            (TestTools.AccountTool.TurnKey, "sometimes"),
            (TestTools.AccountTool.TurnKey, ApprovalModes.Once),
        ];
        foreach (var (key, mode) in refused)
        {
            var reply = await RunAsync(Call(key, mode));
            (reply.Outcome, reply.Content).ShouldBe((ToolOutcome.Refused, "What this would change is no longer what was approved. Ask again."), $"{key} {mode}");
        }
        f.Tools.Account.Runs.ShouldBe(0);

        // The controls: each mode's own key runs it, and so does a call approved once (no key, no mode).
        (await RunAsync(Call(TestTools.AccountTool.TurnKey, ApprovalModes.Turn))).Outcome.ShouldBe(ToolOutcome.Succeeded);
        (await RunAsync(Call(TestTools.AccountTool.TurnKey, ApprovalModes.TurnAllowance))).Outcome.ShouldBe(ToolOutcome.Succeeded);
        (await RunAsync(Call(standing, ApprovalModes.Always))).Outcome.ShouldBe(ToolOutcome.Succeeded);
        (await RunAsync(Call(null, null))).Outcome.ShouldBe(ToolOutcome.Succeeded);
        RanOn(AcctC).ShouldBe(4);
    }

}
