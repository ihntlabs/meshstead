using System.Text.Json;
using Marten;
using Microsoft.Extensions.AI;
using Meshstead.Messages;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Turns;
using Meshstead.Web.Tests.Api;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Authority;

/// <summary>
/// Standing approvals, "always allow" (Task 19). Pressing it makes a rule for the card's tool, target and standing key, owned
/// by the card's asker; their later matching calls then run without a card, while the rule is active and while they may still
/// approve them. Only the asker can make one; they, or an admin, can take it back. Full turns, with the fake model, the stub
/// web and the fake sandbox. In the fixture Jeff is the admin and Amanda a member.
/// </summary>
[Collection("meshstead")]
public class StandingApprovalTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string AcctC = "acct-c";
    private const string AcctD = "acct-d";
    private const string CantWiden = "This approval can't be widened.";

    private static readonly string[] AgentTools = ["account_tool", "terminal", "list_clear", "list_add", "list_done", "secret_tool"];

    private FakeSandbox Sandbox => f.Sandbox;

    private Task<Family> FamilyAsync() => f.FamilyAsync(provider: "fake", tools: AgentTools);

    private int RanOn(string account) => f.Tools.Account.RanOn.Count(a => a == account);

    /// <summary>What the model was last told for call <paramref name="callId"/> (the newest such call: an earlier turn may have used the id): its newest prompt holds every result so far.</summary>
    private string ResultOf(string callId) =>
        f.Model.Calls[^1].Where(m => m.Role == ChatRole.Tool).SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .Last(r => r.CallId == callId).Result!.ToString()!;

    private static string AccountKey(string account) => TestTools.AccountTool.StandingKeyFor(account);
    private static FakeCall Account(string id, string account = AcctC) => new(id, "account_tool", JsonSerializer.Serialize(new { account }));
    private static FakeCall Terminal(string id, string command) => new(id, "terminal", JsonSerializer.Serialize(new { command }));
    private static FakeCall Add(string id, string name, params string[] items) => new(id, "list_add", JsonSerializer.Serialize(new { name, items }));

    /// <summary><paramref name="person"/> posts <paramref name="text"/>; the model answers with <paramref name="script"/>, then "all done".</summary>
    private async Task<IReadOnlyList<object>> AskAsync(Guid person, Guid thread, string text, params FakeStep[] script)
    {
        f.Model.Script(script);
        f.Model.Reply = _ => "all done";
        await f.PostAndWaitAsync(person, thread, text);
        return await f.ThreadEventsAsync(thread);
    }

    /// <summary>The events of the thread's latest turn.</summary>
    private static List<object> LatestTurn(IReadOnlyList<object> events)
    {
        var turn = events.OfType<TurnStarted>().Last().TurnId;
        return events.Where(e => e is ITurnEvent t && t.TurnId == turn).ToList();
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

    private async Task<int> SendAsync(Guid person, HttpMethod method, string url, object? body = null)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            if (method == HttpMethod.Delete) s.Delete.Url(url);
            else if (method == HttpMethod.Put) s.Put.Json(body ?? new { }).ToUrl(url);
            else if (body is not null) s.Post.Json(body).ToUrl(url);
            else s.Post.Url(url);
            s.IgnoreStatusCode();
        });
        return r.Context.Response.StatusCode;
    }

    private async Task<List<JsonElement>> CardsAsync(Guid person, Guid thread)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url($"/api/threads/{thread}/approvals"); s.StatusCodeShouldBe(200); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private async Task<JsonElement> GetJsonAsync(Guid person, string url, int status = 200)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url(url); s.StatusCodeShouldBe(status); });
        if (status != 200) return default;
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.Clone();
    }

    private Task<JsonElement> MineAsync(Guid person) => GetJsonAsync(person, "/api/me/standing-approvals");

    private static bool Flag(JsonElement card, string name) => card.GetProperty(name).GetBoolean();
    private static string? Text(JsonElement card, string name) =>
        card.GetProperty(name).ValueKind == JsonValueKind.Null ? null : card.GetProperty(name).GetString();
    private static string Title(string problem) => JsonDocument.Parse(problem).RootElement.GetProperty("title").GetString()!;

    private async Task<List<PendingApproval>> PendingAsync(Guid thread)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<ConversationThread>(thread))!.PendingApprovals.Values.ToList();
    }

    private async Task<List<object>> RuleEventsAsync(Guid rule)
    {
        await using var q = f.Query();
        return (await q.Events.FetchStreamAsync(rule)).Select(e => e.Data).ToList();
    }

    private async Task<StandingApprovalRule?> RuleAsync(Guid rule)
    {
        await using var q = f.Query();
        return await q.LoadAsync<StandingApprovalRule>(rule);
    }

    /// <summary>
    /// Whether some other connection to the database is waiting on a lock in the revoke's own statement: the version-checked
    /// update of a stream's row, which is where a revoke waits for a use. No other wait matches it.
    /// </summary>
    private async Task<bool> StreamLockWaitedOnAsync(CancellationToken ct)
    {
        await using var q = f.Query();
        var waiting = await q.QueryAsync<int>(
            "select count(*)::int from pg_stat_activity where datname = current_database() and pid <> pg_backend_pid() "
            + "and wait_event_type = 'Lock' and query ilike 'update %mt_streams set version = % where id = % and version = %'", ct);
        return waiting.Single() > 0;
    }

    /// <summary>The name an admin knows <paramref name="rule"/> by.</summary>
    private async Task<Guid> HandleOfAsync(Guid rule) => (await RuleAsync(rule)).ShouldNotBeNull().Handle;

    private async Task<IReadOnlyList<StandingApprovalRule>> AllRulesAsync()
    {
        await using var q = f.Query();
        return await q.Query<StandingApprovalRule>().ToListAsync();
    }

    private static ApprovalRequested Asked(IReadOnlyList<object> events, string callId) =>
        events.OfType<ApprovalRequested>().Last(a => a.CallId == callId);

    /// <summary>
    /// A new chat in the family room, started by <paramref name="person"/>. A new chat starts unmarked (authority design §3.4), so a
    /// rule made after a fetch is used here in a chat that has read nothing from outside: the test still proves the rule when a marked
    /// shared chat stops letting "always" cover an address the agent wrote (authority slice 2).
    /// </summary>
    private Task<Guid> LaterChatAsync(Family fam, Guid? person = null) => f.StartThreadAsync(person ?? fam.Jeff, fam.G, "Later");

    /// <summary><paramref name="person"/> asks for <paramref name="call"/> in <paramref name="thread"/> and always allows its card.</summary>
    private async Task<(Guid Rule, ApprovalRequested Card)> AlwaysAsync(Guid person, Guid thread, string text, FakeCall call)
    {
        var card = Asked(await AskAsync(person, thread, text, new FakeStep(Calls: [call])), call.CallId);
        card.StandingKey.ShouldNotBeNull();
        (await DecideAsync(person, thread, card, mode: "always")).ShouldBe(204);
        return (StandingApprovals.IdFor(person, card.Tool, card.Target, card.StandingKey), card);
    }

    [Fact]
    public async Task always_allow_makes_a_rule_and_runs_the_call()
    {
        var fam = await FamilyAsync();
        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff);
        await jeff.JoinAsync(fam.GThread);

        var asked = Asked(await AskAsync(fam.Jeff, fam.GThread, "@jules Do it.", new FakeStep(Calls: [Account("c1", AcctC)])), "c1");
        Flag((await CardsAsync(fam.Jeff, fam.GThread)).ShouldHaveSingleItem(), "canAlwaysAllow").ShouldBeTrue();
        (await jeff.WaitForAsync((n, _) => n == "approvalRequested")).GetProperty("canAlwaysAllow").GetBoolean().ShouldBeTrue();

        (await DecideAsync(fam.Jeff, fam.GThread, asked, mode: "always")).ShouldBe(204);

        var id = StandingApprovals.IdFor(fam.Jeff, "account_tool", $"person:{fam.Jeff}", AccountKey(AcctC));
        var created = (await RuleEventsAsync(id)).ShouldHaveSingleItem().ShouldBeOfType<StandingApprovalCreated>();
        (created.RuleId, created.Owner, created.Tool, created.Target, created.Key, created.Label).ShouldBe(
            (id, fam.Jeff, "account_tool", $"person:{fam.Jeff}", AccountKey(AcctC), $"Use account_tool on {AcctC} without asking first"));
        (created.FromThread, created.FromTurn, created.FromCallId).ShouldBe((fam.GThread, asked.TurnId, "c1"));
        var decided = (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldHaveSingleItem();
        (decided.Granted, decided.By, decided.OnBehalfOf, decided.Mode, decided.Rule).ShouldBe((true, (Guid?)fam.Jeff, (Guid?)null, ApprovalModes.Always, (Guid?)id));
        (decided.AllowTool, decided.AllowKey).ShouldBe((null, null), "always does not allow for the turn");
        RanOn(AcctC).ShouldBe(1);
        (await RuleAsync(id)).ShouldNotBeNull().Active.ShouldBeTrue();
        ResultOf("c1").ShouldStartWith("Approved by Jeff, who allows this from now on.\n<tool_output");
    }

    [Fact]
    public async Task the_owners_next_identical_call_runs_without_a_card()
    {
        var fam = await FamilyAsync();
        var (rule, _) = await AlwaysAsync(fam.Jeff, fam.GThread, "@jules Do it.", Account("c1", AcctC));
        var later = await LaterChatAsync(fam);
        var made = (await RuleAsync(rule))!.CreatedAt;
        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff);
        await jeff.JoinAsync(later);

        var turn = LatestTurn(await AskAsync(fam.Jeff, later, "@jules And again.", new FakeStep(Calls: [Account("c1", AcctC)]), new FakeStep("Done.")));

        var asked = turn.OfType<ApprovalRequested>().ShouldHaveSingleItem();
        (asked.CallId, asked.StandingKey).ShouldBe(("c1", AccountKey(AcctC)));
        var decided = turn.OfType<ApprovalDecided>().ShouldHaveSingleItem();
        (decided.Granted, decided.By, decided.OnBehalfOf, decided.Mode, decided.Rule).ShouldBe(
            (true, (Guid?)fam.Jeff, (Guid?)null, ApprovalModes.StandingRule, (Guid?)rule));
        turn.OfType<ToolCallCompleted>().ShouldHaveSingleItem().Outcome.ShouldBe(ToolOutcome.Succeeded);
        turn.OfType<TurnParked>().ShouldBeEmpty();
        turn.OfType<TurnCompleted>().ShouldHaveSingleItem();
        RanOn(AcctC).ShouldBe(2);
        ResultOf("c1").ShouldStartWith("Allowed by Jeff's standing rule.\n<tool_output");
        (await PendingAsync(later)).ShouldBeEmpty();
        (await RuleEventsAsync(rule)).ShouldHaveSingleItem("using a rule writes nothing to it");
        (await RuleAsync(rule))!.CreatedAt.ShouldBe(made);
        // The hub's messages to a connection keep their order: once the turn's end has come, a card would have.
        await jeff.WaitForAsync((n, _) => n == "turnCompleted");
        jeff.Received.ShouldNotContain(e => e.Name == "approvalRequested");
    }

    [Fact]
    public async Task jeffs_rule_does_not_approve_amandas_identical_call()
    {
        var fam = await FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        // Another room's list, which both of them may see: changing it from the family room asks, for that room.
        var h = await f.CreateSharedRoomAsync(fam.Jeff, "Chores room", [fam.Jeff, fam.Amanda], ["jules"]);
        var chores = await f.SeedListAsync(org, $"room:{h}", "Chores", fam.Jeff, "sweep");
        var (rule, card) = await AlwaysAsync(fam.Jeff, fam.GThread, "@jules add the mop", Add("c1", "Chores", "mop"));
        (card.Target, card.TurnKey, card.StandingKey, card.StandingLabel).ShouldBe(($"room:{h}", $"list:{chores.Id}", $"list:{chores.Id}", "Change the list “Chores”"));

        // The same tool, target and key; another asker.
        var turn = LatestTurn(await AskAsync(fam.Amanda, fam.GThread, "@jules add the bucket", new FakeStep(Calls: [Add("c1", "Chores", "bucket")])));

        turn.OfType<ApprovalDecided>().ShouldBeEmpty();
        var pending = (await PendingAsync(fam.GThread)).ShouldHaveSingleItem();
        (pending.Owner, pending.Target, pending.StandingKey).ShouldBe((fam.Amanda, $"room:{h}", $"list:{chores.Id}"));
        (await f.AllListsAsync()).Single(l => l.Id == chores.Id).Items.Select(i => i.Text).ShouldBe(["sweep", "mop"]);
        (await AllRulesAsync()).ShouldHaveSingleItem().Id.ShouldBe(rule);
    }

    [Fact]
    public async Task a_rule_for_one_account_does_not_cover_another()
    {
        var fam = await FamilyAsync();
        await AlwaysAsync(fam.Jeff, fam.GThread, "@jules Do it.", Account("c1", AcctC));
        var later = await LaterChatAsync(fam);

        var turn = LatestTurn(await AskAsync(fam.Jeff, later, "@jules And this.", new FakeStep(Calls: [Account("c1", AcctD)])));

        turn.OfType<ApprovalDecided>().ShouldBeEmpty();
        (await PendingAsync(later)).ShouldHaveSingleItem().StandingKey.ShouldBe(AccountKey(AcctD));
        RanOn(AcctD).ShouldBe(0);
    }

    [Fact]
    public async Task a_rule_for_one_workspace_does_not_cover_another()
    {
        // An end-to-end guard: a room workspace offers no standing key, so a rule is never even looked up there. The proof that
        // a rule's target is part of what it matches is the unit row in StandingApprovalRuleTests.a_rule_covers_only_its_own_….
        var fam = await FamilyAsync();
        var (_, card) = await AlwaysAsync(fam.Jeff, fam.PJThread, "Edit settings.", Terminal("c1", "echo x >> .bashrc"));
        (card.Target, card.StandingKey).ShouldBe(($"person:{fam.Jeff}", "danger:settings-file"));
        Sandbox.Runs.Count.ShouldBe(1);

        var turn = LatestTurn(await AskAsync(fam.Jeff, fam.GThread, "@jules edit settings", new FakeStep(Calls: [Terminal("c1", "echo x >> .bashrc")])));

        turn.OfType<ApprovalDecided>().ShouldBeEmpty();
        (await PendingAsync(fam.GThread)).ShouldHaveSingleItem().Target.ShouldBe($"room:{fam.G}");
        Sandbox.Runs.Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_rule_for_one_danger_pattern_does_not_cover_another()
    {
        var fam = await FamilyAsync();
        await AlwaysAsync(fam.Jeff, fam.PJThread, "Edit settings.", Terminal("c1", "echo x >> .bashrc"));

        var turn = LatestTurn(await AskAsync(fam.Jeff, fam.PJThread, "Clear it.", new FakeStep(Calls: [Terminal("c1", "rm -rf .")])));

        turn.OfType<ApprovalDecided>().ShouldBeEmpty();
        (await PendingAsync(fam.PJThread)).ShouldHaveSingleItem().StandingKey.ShouldBe("danger:delete-all");
        Sandbox.Runs.Select(r => r.Request.Command).ShouldBe(["echo x >> .bashrc"]);
    }

    [Fact]
    public async Task a_danger_rule_is_not_offered_in_a_room_workspace()
    {
        var fam = await FamilyAsync();
        var room = Asked(await AskAsync(fam.Jeff, fam.GThread, "@jules edit settings", new FakeStep(Calls: [Terminal("c1", "echo x >> .bashrc")])), "c1");
        (room.Target, room.TurnKey, room.StandingKey, room.StandingLabel).ShouldBe(($"room:{fam.G}", "danger:settings-file", null, null));
        var card = (await CardsAsync(fam.Jeff, fam.GThread)).ShouldHaveSingleItem();
        (Flag(card, "canApprove"), Flag(card, "canAllowTurn"), Flag(card, "canAlwaysAllow")).ShouldBe((true, true, false));

        var always = await DecideTrackedAsync(fam.Jeff, fam.GThread, room, mode: "always");

        always.Status.ShouldBe(400);
        Title(always.Body).ShouldBe(CantWiden);
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldBeEmpty();
        (await AllRulesAsync()).ShouldBeEmpty();

        // The control: in his own workspace, the same command offers it.
        var own = Asked(await AskAsync(fam.Jeff, fam.PJThread, "Edit settings.", new FakeStep(Calls: [Terminal("c1", "echo x >> .bashrc")])), "c1");
        own.StandingKey.ShouldBe("danger:settings-file");
        Flag((await CardsAsync(fam.Jeff, fam.PJThread)).ShouldHaveSingleItem(), "canAlwaysAllow").ShouldBeTrue();
    }

    [Theory]
    [InlineData("rm -rf .", "echo x >> .bashrc", "rm -rf . && echo x >> .bashrc")]
    [InlineData(":(){ :|:& };:", "echo x >> .bashrc", ":(){ :|:& };: ; echo x >> .bashrc")]
    [InlineData("git push --force", "echo x >> .bashrc", "git push --force && echo x >> .bashrc")]
    public async Task rules_for_each_danger_never_cover_a_command_that_mixes_in_delete_all_a_fork_bomb_or_a_force_push(string floor, string other, string both)
    {
        var fam = await FamilyAsync();
        await AlwaysAsync(fam.Jeff, fam.PJThread, "Do one.", Terminal("c1", floor));
        await AlwaysAsync(fam.Jeff, fam.PJThread, "Do the other.", Terminal("c1", other));

        var turn = LatestTurn(await AskAsync(fam.Jeff, fam.PJThread, "Do both.", new FakeStep(Calls: [Terminal("c1", both)])));

        turn.OfType<ApprovalDecided>().ShouldBeEmpty();
        (turn.OfType<ApprovalRequested>().ShouldHaveSingleItem().StandingKey).ShouldBeNull();
        var card = (await CardsAsync(fam.Jeff, fam.PJThread)).ShouldHaveSingleItem();
        (Flag(card, "canApprove"), Flag(card, "canAlwaysAllow")).ShouldBe((true, false));
        Sandbox.Runs.Select(r => r.Request.Command).ShouldBe([floor, other]);
    }

    [Fact]
    public async Task a_command_with_danger_and_secret_runs_without_a_card_when_a_rule_covers_each()
    {
        var fam = await FamilyAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "token", description = "Test token", value = "sec-val-123" }).ToUrl("/api/me/secrets/token_a");
            s.StatusCodeShouldBe(200);
        });
        FakeCall TerminalWithSecret(string id, string command, string secret) =>
            new(id, "terminal", JsonSerializer.Serialize(new { command, secrets = new[] { secret } }));

        await AlwaysAsync(fam.Jeff, fam.PJThread, "Edit settings.", Terminal("c1", "echo x >> .bashrc"));
        await AlwaysAsync(fam.Jeff, fam.PJThread, "Use secret.", TerminalWithSecret("c1", "echo ok", "TOKEN_A"));

        var turn = LatestTurn(await AskAsync(fam.Jeff, fam.PJThread, "Both.",
            new FakeStep(Calls: [TerminalWithSecret("c1", "echo x >> .bashrc", "TOKEN_A")])));

        (await PendingAsync(fam.PJThread)).ShouldBeEmpty();
        turn.OfType<ApprovalDecided>().ShouldHaveSingleItem().Mode.ShouldBe(ApprovalModes.StandingRule);
        Sandbox.Runs.Select(r => r.Request.Command).ShouldBe(["echo x >> .bashrc", "echo ok", "echo x >> .bashrc"]);
    }

    [Fact]
    public async Task a_command_with_danger_and_secret_asks_when_one_has_no_rule_and_always_on_that_card_covers_it_next_time()
    {
        var fam = await FamilyAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "token", description = "Test token", value = "sec-val-123" }).ToUrl("/api/me/secrets/token_a");
            s.StatusCodeShouldBe(200);
        });
        FakeCall TerminalWithSecret(string id, string command, string secret) =>
            new(id, "terminal", JsonSerializer.Serialize(new { command, secrets = new[] { secret } }));

        await AlwaysAsync(fam.Jeff, fam.PJThread, "Edit settings.", Terminal("c1", "echo x >> .bashrc"));
        const string both = "echo x >> .bashrc";

        var card = Asked(await AskAsync(fam.Jeff, fam.PJThread, "Both.",
            new FakeStep(Calls: [TerminalWithSecret("c1", both, "TOKEN_A")])), "c1");

        card.StandingKey.ShouldBe("danger:settings-file+secret:TOKEN_A");
        Flag((await CardsAsync(fam.Jeff, fam.PJThread)).ShouldHaveSingleItem(), "canAlwaysAllow").ShouldBeTrue();
        Sandbox.Runs.Select(r => r.Request.Command).ShouldBe(["echo x >> .bashrc"]);
        (await DecideAsync(fam.Jeff, fam.PJThread, card, mode: "always")).ShouldBe(204);

        var turn = LatestTurn(await AskAsync(fam.Jeff, fam.PJThread, "Again.",
            new FakeStep(Calls: [TerminalWithSecret("c1", both, "TOKEN_A")])));

        var decided = turn.OfType<ApprovalDecided>().ShouldHaveSingleItem();
        (decided.Mode, decided.Rule).ShouldBe((ApprovalModes.StandingRule, (Guid?)StandingApprovals.IdFor(fam.Jeff, "terminal", card.Target, card.StandingKey!)));
        Sandbox.Runs.Select(r => r.Request.Command).ShouldBe(["echo x >> .bashrc", both, both]);
    }

    [Fact]
    public async Task an_admin_approving_for_someone_else_cannot_create_a_rule()
    {
        var fam = await FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var h = await f.CreateSharedRoomAsync(fam.Jeff, "Chores room", [fam.Jeff, fam.Amanda], ["jules"]);
        var chores = await f.SeedListAsync(org, $"room:{h}", "Chores", fam.Jeff, "sweep");
        // Amanda's card for another room's list: Jeff, an admin in that room, may approve it, once.
        var asked = Asked(await AskAsync(fam.Amanda, fam.GThread, "@jules add the mop", new FakeStep(Calls: [Add("c1", "Chores", "mop")])), "c1");
        asked.StandingKey.ShouldBe($"list:{chores.Id}");
        var his = (await CardsAsync(fam.Jeff, fam.GThread)).ShouldHaveSingleItem();
        (Flag(his, "canApprove"), Flag(his, "canAlwaysAllow")).ShouldBe((true, false));
        Flag((await CardsAsync(fam.Amanda, fam.GThread)).ShouldHaveSingleItem(), "canAlwaysAllow").ShouldBeTrue();

        (await DecideAsync(fam.Jeff, fam.GThread, asked, mode: "always")).ShouldBe(403);

        (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldBeEmpty();
        (await AllRulesAsync()).ShouldBeEmpty();
        (await RuleEventsAsync(StandingApprovals.IdFor(fam.Amanda, "list_add", $"room:{h}", $"list:{chores.Id}"))).ShouldBeEmpty();
        (await RuleEventsAsync(StandingApprovals.IdFor(fam.Jeff, "list_add", $"room:{h}", $"list:{chores.Id}"))).ShouldBeEmpty();
        (await PendingAsync(fam.GThread)).ShouldHaveSingleItem();

        // Once, he may: "by Jeff for Amanda", and it makes no rule.
        (await DecideAsync(fam.Jeff, fam.GThread, asked)).ShouldBe(204);
        var decided = (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldHaveSingleItem();
        (decided.By, decided.OnBehalfOf, decided.Mode, decided.Rule).ShouldBe(((Guid?)fam.Jeff, (Guid?)fam.Amanda, ApprovalModes.Once, (Guid?)null));
        (await AllRulesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_destructive_tool_cannot_be_always_allowed()
    {
        var fam = await FamilyAsync();
        await f.SeedListAsync(await f.OrgOfAsync(fam.Jeff), $"person:{fam.Jeff}", "One", fam.Jeff, "an item");
        var asked = Asked(await AskAsync(fam.Jeff, fam.PJThread, "Clear it.",
            new FakeStep(Calls: [new FakeCall("c1", "list_clear", JsonSerializer.Serialize(new { name = "One" }))])), "c1");
        asked.StandingKey.ShouldBeNull();

        var always = await DecideTrackedAsync(fam.Jeff, fam.PJThread, asked, mode: "always");

        always.Status.ShouldBe(400);
        Title(always.Body).ShouldBe(CantWiden);
        (await AllRulesAsync()).ShouldBeEmpty();
        (await f.ThreadEventsAsync(fam.PJThread)).OfType<ApprovalDecided>().ShouldBeEmpty();
        (await f.AllListsAsync()).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_revoked_rule_asks_again()
    {
        var fam = await FamilyAsync();
        var (rule, _) = await AlwaysAsync(fam.Jeff, fam.GThread, "@jules Do it.", Account("c1", AcctC));
        var later = await LaterChatAsync(fam);

        (await SendAsync(fam.Jeff, HttpMethod.Delete, $"/api/me/standing-approvals/{rule}")).ShouldBe(204);
        (await SendAsync(fam.Jeff, HttpMethod.Delete, $"/api/me/standing-approvals/{rule}")).ShouldBe(404, "already taken back");
        (await SendAsync(fam.Jeff, HttpMethod.Delete, $"/api/me/standing-approvals/{Guid.NewGuid()}")).ShouldBe(404);

        var turn = LatestTurn(await AskAsync(fam.Jeff, later, "@jules Again.", new FakeStep(Calls: [Account("c1", AcctC)])));

        turn.OfType<ApprovalDecided>().ShouldBeEmpty();
        (await PendingAsync(later)).ShouldHaveSingleItem().StandingKey.ShouldBe(AccountKey(AcctC));
        RanOn(AcctC).ShouldBe(1);
        var revoked = (await RuleEventsAsync(rule)).Last().ShouldBeOfType<StandingApprovalRevoked>();
        revoked.By.ShouldBe(fam.Jeff);
        (await RuleAsync(rule))!.Active.ShouldBeFalse();
        // Taken back by its owner: not something they need telling about.
        (await MineAsync(fam.Jeff)).GetProperty("takenBack").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task a_revoke_waits_for_a_use_of_the_rule_already_under_way()
    {
        var fam = await FamilyAsync();
        var (rule, _) = await AlwaysAsync(fam.Jeff, fam.GThread, "@jules Do it.", Account("c1", AcctC));
        var later = await LaterChatAsync(fam);
        // As the rule's grant commits, Jeff takes the rule back. The use holds the rule while it commits, so the revoke
        // must wait for it; it then goes through.
        Task<int>? revoke = null;
        bool? doneWhileHeld = null, activeWhileHeld = null;
        f.CommitFailure.Arm(async (e, ct) =>
        {
            if (revoke is not null || e is not ApprovalDecided { Mode: ApprovalModes.StandingRule }) return false;
            revoke = Task.Run(() => SendAsync(fam.Jeff, HttpMethod.Delete, $"/api/me/standing-approvals/{rule}"), ct);
            // Held until the revoke has either finished or is waiting on a lock on a stream: however slow the host is, the
            // revoke gets as far as it can go, and no further than a lock lets it.
            while (!revoke.IsCompleted && !await StreamLockWaitedOnAsync(ct)) await Task.Delay(10, ct);
            doneWhileHeld = revoke.IsCompleted;
            activeWhileHeld = (await RuleAsync(rule))!.Active;
            return false;
        });

        var turn = LatestTurn(await AskAsync(fam.Jeff, later, "@jules Again.", new FakeStep(Calls: [Account("c1", AcctC)])));

        doneWhileHeld.ShouldBe(false, "the revoke went through while the rule was being used");
        activeWhileHeld.ShouldBe(true);
        // Let go, the revoke completes.
        (await revoke!).ShouldBe(204);
        turn.OfType<ApprovalDecided>().ShouldHaveSingleItem().Mode.ShouldBe(ApprovalModes.StandingRule);
        RanOn(AcctC).ShouldBe(2);
        (await RuleAsync(rule))!.Active.ShouldBeFalse();
    }

    [Fact]
    public async Task revoking_leaves_a_waiting_card_alone()
    {
        var fam = await FamilyAsync();
        var other = await f.StartThreadAsync(fam.Jeff, fam.G, "Another");
        // Two cards for the same thing, in two threads: one is always allowed, the other still waits.
        var first = Asked(await AskAsync(fam.Jeff, fam.GThread, "@jules Do it.", new FakeStep(Calls: [Account("c1", AcctC)])), "c1");
        var waiting = Asked(await AskAsync(fam.Jeff, other, "@jules Do it too.", new FakeStep(Calls: [Account("c1", AcctC)])), "c1");
        (await DecideAsync(fam.Jeff, fam.GThread, first, mode: "always")).ShouldBe(204);
        var rule = StandingApprovals.IdFor(fam.Jeff, "account_tool", $"person:{fam.Jeff}", AccountKey(AcctC));

        (await SendAsync(fam.Jeff, HttpMethod.Delete, $"/api/me/standing-approvals/{rule}")).ShouldBe(204);

        (await PendingAsync(other)).ShouldHaveSingleItem().CallId.ShouldBe(waiting.CallId);
        (await DecideAsync(fam.Jeff, other, waiting)).ShouldBe(204);
        var decided = (await f.ThreadEventsAsync(other)).OfType<ApprovalDecided>().ShouldHaveSingleItem();
        (decided.Mode, decided.Rule).ShouldBe((ApprovalModes.Once, (Guid?)null));
        RanOn(AcctC).ShouldBe(2);
    }

    [Fact]
    public async Task an_admin_may_revoke_anyones_rule_and_the_owner_is_told()
    {
        var fam = await FamilyAsync();
        var (rule, _) = await AlwaysAsync(fam.Amanda, fam.GThread, "@jules do it", Account("c1", AcctC));
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);

        (await SendAsync(fam.Jeff, HttpMethod.Delete, $"/api/admin/standing-approvals/{await HandleOfAsync(rule)}")).ShouldBe(204);

        (await amanda.WaitForAsync((n, _) => n == "standingApprovalTakenBack")).GetProperty("ruleId").GetGuid().ShouldBe(rule);
        (await RuleEventsAsync(rule)).Last().ShouldBeOfType<StandingApprovalRevoked>().By.ShouldBe(fam.Jeff);
        var mine = await MineAsync(fam.Amanda);
        mine.GetProperty("active").GetArrayLength().ShouldBe(0);
        var back = mine.GetProperty("takenBack").EnumerateArray().ShouldHaveSingleItem();
        (Text(back, "id"), Text(back, "revokedByName"), Text(back, "label"), Text(back, "where")).ShouldBe(
            (rule.ToString(), "Jeff", $"Use account_tool on {AcctC} without asking first", "Your own things"));
        back.GetProperty("revokedAt").ValueKind.ShouldBe(JsonValueKind.String);
        (await SendAsync(fam.Jeff, HttpMethod.Delete, $"/api/admin/standing-approvals/{await HandleOfAsync(rule)}")).ShouldBe(404, "already taken back");

        // Her next call asks.
        var turn = LatestTurn(await AskAsync(fam.Amanda, fam.GThread, "@jules again", new FakeStep(Calls: [Account("c1", AcctC)])));
        turn.OfType<ApprovalDecided>().ShouldBeEmpty();
        (await PendingAsync(fam.GThread)).ShouldHaveSingleItem().Owner.ShouldBe(fam.Amanda);
        RanOn(AcctC).ShouldBe(1);
    }

    [Fact]
    public async Task a_member_cannot_revoke_someone_elses()
    {
        var fam = await FamilyAsync();
        var (rule, _) = await AlwaysAsync(fam.Jeff, fam.GThread, "@jules Do it.", Account("c1", AcctC));

        (await SendAsync(fam.Amanda, HttpMethod.Delete, $"/api/me/standing-approvals/{rule}")).ShouldBe(404);
        (await SendAsync(fam.Amanda, HttpMethod.Delete, $"/api/admin/standing-approvals/{await HandleOfAsync(rule)}")).ShouldBe(403);

        (await RuleEventsAsync(rule)).ShouldHaveSingleItem().ShouldBeOfType<StandingApprovalCreated>();
        (await MineAsync(fam.Jeff)).GetProperty("active").GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public async Task an_admin_cannot_create_or_reactivate_a_rule_for_someone()
    {
        var fam = await FamilyAsync();
        var (rule, _) = await AlwaysAsync(fam.Amanda, fam.GThread, "@jules do it", Account("c1", AcctC));
        (await SendAsync(fam.Jeff, HttpMethod.Delete, $"/api/admin/standing-approvals/{await HandleOfAsync(rule)}")).ShouldBe(204);

        // No route makes, changes or brings back a rule.
        var body = new { owner = fam.Amanda, tool = "account_tool", target = $"person:{fam.Amanda}", key = AccountKey(AcctC) };
        foreach (var (method, url) in new[]
                 {
                     (HttpMethod.Post, $"/api/admin/standing-approvals/{await HandleOfAsync(rule)}"), (HttpMethod.Put, $"/api/admin/standing-approvals/{await HandleOfAsync(rule)}"),
                     (HttpMethod.Post, "/api/admin/standing-approvals"), (HttpMethod.Put, "/api/admin/standing-approvals"),
                     (HttpMethod.Post, $"/api/me/standing-approvals/{rule}"), (HttpMethod.Post, "/api/me/standing-approvals"),
                 })
            (await SendAsync(fam.Jeff, method, url, body)).ShouldBeOneOf([404, 405], $"{method} {url}");

        // Nor does approving her card: it is hers to widen.
        var card = Asked(LatestTurn(await AskAsync(fam.Amanda, fam.GThread, "@jules again", new FakeStep(Calls: [Account("c1", AcctC)]))), "c1");
        (await DecideAsync(fam.Jeff, fam.GThread, card, mode: "always")).ShouldBe(403);

        (await RuleEventsAsync(rule)).Select(e => e.GetType()).ShouldBe([typeof(StandingApprovalCreated), typeof(StandingApprovalRevoked)]);
        (await RuleAsync(rule))!.Active.ShouldBeFalse();
        (await AllRulesAsync()).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_rule_never_runs_a_call_stored_unchecked()
    {
        var fam = await FamilyAsync();
        await AlwaysAsync(fam.Jeff, fam.GThread, "@jules Do it.", Account("c1", AcctC));
        var later = await LaterChatAsync(fam);

        // The same account, but the call was stored with a placeholder where its arguments couldn't be checked for keys.
        var turn = LatestTurn(await AskAsync(fam.Jeff, later, "@jules Again.",
            new FakeStep(Calls: [new FakeCall("c1", "account_tool", JsonSerializer.Serialize(new { account = AcctC, note = SecretForms.Unchecked }))])));

        turn.OfType<ApprovalDecided>().ShouldBeEmpty();
        turn.OfType<ApprovalRequested>().ShouldHaveSingleItem().StandingKey.ShouldBe(AccountKey(AcctC));
        (await PendingAsync(later)).ShouldHaveSingleItem().CallId.ShouldBe("c1");
        RanOn(AcctC).ShouldBe(1);
    }

    [Fact]
    public async Task a_rule_never_approves_on_a_listening_turn()
    {
        var fam = await FamilyAsync();
        var (_, ruled) = await AlwaysAsync(fam.Amanda, fam.GThread, "@jules do it", Account("c1", AcctC));

        // Nobody names jules: a listening turn. Amanda's rule would cover the call, but rules are for turns named with @ (G6):
        // the call is put to her on a card instead, and the rule is not used.
        var turn = LatestTurn(await AskAsync(fam.Amanda, fam.GThread, "anyone know?", new FakeStep(Calls: [Account("c1", AcctC)])));

        turn.OfType<TurnStarted>().ShouldHaveSingleItem().Mode.ShouldBe(TurnMode.Optional);
        var asked = turn.OfType<ApprovalRequested>().ShouldHaveSingleItem();
        (asked.Owner, asked.Tool, asked.Target, asked.StandingKey).ShouldBe((fam.Amanda, ruled.Tool, ruled.Target, ruled.StandingKey),
            "the premise: the rule's own tool, target and key");
        turn.OfType<ApprovalDecided>().ShouldBeEmpty();
        turn.OfType<ToolCallCompleted>().ShouldBeEmpty();
        (await PendingAsync(fam.GThread)).ShouldHaveSingleItem().CallId.ShouldBe("c1");
        RanOn(AcctC).ShouldBe(1);
    }

    [Fact]
    public async Task a_rule_does_not_outlive_its_owners_place_in_the_room()
    {
        var fam = await FamilyAsync();
        await AlwaysAsync(fam.Jeff, fam.GThread, "@jules Do it.", Account("c1", AcctC));
        var later = await LaterChatAsync(fam);
        // At the moment the rule would be used, Jeff leaves the family room: the rule's grant loses its commit as a lost race
        // does, and the write runs again under the lock with the room as it is now.
        f.CommitFailure.Arm(async (e, ct) =>
        {
            if (e is not ApprovalRequested { CallId: "c1" } asked || asked.Owner != fam.Jeff || asked.Target != $"person:{fam.Jeff}") return false;
            await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
            var room = (await session.LoadAsync<Room>(fam.G, ct))!;
            if (!room.People.Remove(fam.Jeff)) return false;
            session.Store(room);
            await session.SaveChangesAsync(ct);
            return true;
        });

        var turn = LatestTurn(await AskAsync(fam.Jeff, later, "@jules do it", new FakeStep(Calls: [Account("c1", AcctC)])));

        f.CommitFailure.Fired.ShouldBe(1, "the rule was about to approve the call");
        turn.OfType<ApprovalDecided>().ShouldBeEmpty();
        turn.OfType<ApprovalRequested>().ShouldBeEmpty();
        var declined = turn.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        (declined.CallId, declined.Outcome, declined.Content).ShouldBe(("c1", ToolOutcome.Denied, Approvals.OwnerLeft("Jeff")));
        RanOn(AcctC).ShouldBe(1);
    }

    [Fact]
    public async Task always_pressed_twice_at_once_makes_one_rule()
    {
        var fam = await FamilyAsync();
        var asked = Asked(await AskAsync(fam.Jeff, fam.GThread, "@jules Do it.", new FakeStep(Calls: [Account("c1", AcctC)])), "c1");

        var statuses = new int[2];
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            async Task<int> PressAsync() =>
                (await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Post.Url(Url(fam.GThread, asked, "grant", "always")); s.IgnoreStatusCode(); }))
                .Context.Response.StatusCode;
            var both = await Task.WhenAll(PressAsync(), PressAsync());
            both.CopyTo(statuses, 0);
        }));

        statuses.Order().ShouldBe([204, 404]);
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldHaveSingleItem().Mode.ShouldBe(ApprovalModes.Always);
        var rule = StandingApprovals.IdFor(fam.Jeff, "account_tool", $"person:{fam.Jeff}", AccountKey(AcctC));
        (await RuleEventsAsync(rule)).ShouldHaveSingleItem().ShouldBeOfType<StandingApprovalCreated>();
        RanOn(AcctC).ShouldBe(1);
    }

    [Fact]
    public async Task always_pressed_in_two_threads_at_once_for_the_same_thing_makes_one_active_rule_and_no_error()
    {
        var fam = await FamilyAsync();
        var other = await f.StartThreadAsync(fam.Jeff, fam.G, "Another");
        var a = Asked(await AskAsync(fam.Jeff, fam.GThread, "@jules Do it.", new FakeStep(Calls: [Account("c1", AcctC)])), "c1");
        var b = Asked(await AskAsync(fam.Jeff, other, "@jules Do it too.", new FakeStep(Calls: [Account("c1", AcctC)])), "c1");
        var rule = StandingApprovals.IdFor(fam.Jeff, "account_tool", $"person:{fam.Jeff}", AccountKey(AcctC));

        // Made to happen at the worst moment: as the first press commits its new rule, the second press, under the other
        // thread's lock, makes the same rule and commits first. The first press's write then loses the race for the rule's
        // stream, and runs again.
        var raced = false;
        var bStatus = 0;
        f.CommitFailure.Arm(async (e, ct) =>
        {
            if (raced || e is not StandingApprovalCreated { FromThread: var from } || from != fam.GThread) return false;
            raced = true;
            bStatus = (await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Post.Url(Url(other, b, "grant", "always")); s.IgnoreStatusCode(); }))
                .Context.Response.StatusCode;
            return false;
        });

        var (aStatus, _, _) = await DecideTrackedAsync(fam.Jeff, fam.GThread, a, mode: "always");

        raced.ShouldBeTrue();
        (aStatus, bStatus).ShouldBe((204, 204));
        (await RuleEventsAsync(rule)).ShouldHaveSingleItem().ShouldBeOfType<StandingApprovalCreated>().FromThread.ShouldBe(other);
        (await RuleAsync(rule)).ShouldNotBeNull().Active.ShouldBeTrue();
        foreach (var thread in new[] { fam.GThread, other })
        {
            var decided = (await f.ThreadEventsAsync(thread)).OfType<ApprovalDecided>().ShouldHaveSingleItem();
            (decided.Mode, decided.Rule).ShouldBe((ApprovalModes.Always, (Guid?)rule));
        }
        RanOn(AcctC).ShouldBe(2);
    }

    [Fact]
    public async Task the_rule_is_made_from_the_card_not_from_the_request()
    {
        var fam = await FamilyAsync();
        var asked = Asked(await AskAsync(fam.Jeff, fam.GThread, "@jules Do it.", new FakeStep(Calls: [Account("c1", AcctC)])), "c1");

        var status = 0;
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            status = (await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new { key = "danger:delete-all", target = $"room:{fam.G}", tool = "terminal", label = "anything" })
                    .ToUrl(Url(fam.GThread, asked, "grant", null))
                    .QueryString("mode", "always").QueryString("key", "danger:delete-all").QueryString("target", $"room:{fam.G}")
                    .QueryString("tool", "terminal").QueryString("label", "anything");
                s.IgnoreStatusCode();
            })).Context.Response.StatusCode;
        }));

        status.ShouldBe(204);
        var made = (await AllRulesAsync()).ShouldHaveSingleItem();
        (made.Owner, made.Tool, made.Target, made.Key, made.Label).ShouldBe(
            (fam.Jeff, "account_tool", $"person:{fam.Jeff}", AccountKey(AcctC), $"Use account_tool on {AcctC} without asking first"));
        made.Id.ShouldBe(StandingApprovals.IdFor(fam.Jeff, "account_tool", $"person:{fam.Jeff}", AccountKey(AcctC)));
    }

    [Fact]
    public async Task my_rules_are_listed_and_nobody_elses()
    {
        var fam = await FamilyAsync();
        var groceries = await f.SeedListAsync(await f.OrgOfAsync(fam.Jeff), $"room:{fam.G}", "Groceries", fam.Jeff, "milk");
        var (acct, _) = await AlwaysAsync(fam.Jeff, fam.GThread, "@jules Do it.", Account("c1", AcctC));
        var (list, _) = await AlwaysAsync(fam.Jeff, fam.PJThread, "Add eggs.", Add("c1", "Groceries", "eggs"));
        var (hers, _) = await AlwaysAsync(fam.Amanda, await LaterChatAsync(fam, fam.Amanda), "@jules do it", Account("c1", AcctD));

        var mine = await MineAsync(fam.Jeff);
        mine.GetProperty("active").EnumerateArray().Select(r => (Text(r, "id"), Text(r, "tool"), Text(r, "label"), Text(r, "where"))).ShouldBe(
        [
            (list.ToString(), "list_add", "Change the list “Groceries”", "Family"),
            (acct.ToString(), "account_tool", $"Use account_tool on {AcctC} without asking first", "Your own things"),
        ]);
        mine.GetProperty("takenBack").GetArrayLength().ShouldBe(0);
        (await MineAsync(fam.Amanda)).GetProperty("active").EnumerateArray().Select(r => Text(r, "id")).ShouldBe([hers.ToString()]);

        // A room Jeff is not in, with a list of Amanda's there, changed from her own private conversation.
        var den = await f.CreateSharedRoomAsync(fam.Amanda, "Amanda's den", [], ["jules"]);
        await f.SeedListAsync(await f.OrgOfAsync(fam.Jeff), $"room:{den}", "Ideas", fam.Amanda, "paint");
        var amandas = await f.StartThreadAsync(fam.Amanda, await f.PrivateRoomAsync(fam.Amanda));
        var (denRule, denCard) = await AlwaysAsync(fam.Amanda, amandas, "Add one.", Add("c1", "Ideas", "tiles"));
        denCard.Target.ShouldBe($"room:{den}");

        // An admin sees every rule, whose it is and what kind of thing it is for. Its key, label and place only where he may
        // see that place himself: his own things, and rooms he is in. Never anything a call said.
        var all = await GetJsonAsync(fam.Jeff, "/api/admin/standing-approvals");
        all.EnumerateArray().Select(r => (Text(r, "id"), Text(r, "ownerName"), Text(r, "tool"), Text(r, "targetKind"), Text(r, "key"), Text(r, "label"),
            Text(r, "where"))).ShouldBe(
        [
            ((await HandleOfAsync(denRule)).ToString(), "Amanda", "list_add", "room", null, null, "a rule in a room you're not in"),
            ((await HandleOfAsync(hers)).ToString(), "Amanda", "account_tool", "person", null, null, "a rule for someone else's private space"),
            ((await HandleOfAsync(list)).ToString(), "Jeff", "list_add", "room", $"list:{groceries.Id}", "Change the list “Groceries”", "Family"),
            ((await HandleOfAsync(acct)).ToString(), "Jeff", "account_tool", "person", AccountKey(AcctC), $"Use account_tool on {AcctC} without asking first",
                "Jeff's own things"),
        ]);
        var raw = all.GetRawText();
        foreach (var said in new[] { AcctD, "eggs", "tiles", "Ideas", "den" })
            raw.ShouldNotContain(said);
        await GetJsonAsync(fam.Amanda, "/api/admin/standing-approvals", 403);
        // What he may not see, he may still take back.
        (await SendAsync(fam.Jeff, HttpMethod.Delete, $"/api/admin/standing-approvals/{await HandleOfAsync(denRule)}")).ShouldBe(204);
        (await RuleAsync(denRule))!.Active.ShouldBeFalse();

        // Taken back by himself, a rule just goes.
        (await SendAsync(fam.Jeff, HttpMethod.Delete, $"/api/me/standing-approvals/{acct}")).ShouldBe(204);
        mine = await MineAsync(fam.Jeff);
        mine.GetProperty("active").EnumerateArray().Select(r => Text(r, "id")).ShouldBe([list.ToString()]);
        mine.GetProperty("takenBack").GetArrayLength().ShouldBe(0);
        (await GetJsonAsync(fam.Jeff, "/api/admin/standing-approvals")).GetArrayLength().ShouldBe(2);
    }

    [Fact]
    public async Task a_rule_in_a_room_i_have_left_does_not_name_the_room()
    {
        var fam = await FamilyAsync();
        await f.SeedListAsync(await f.OrgOfAsync(fam.Jeff), $"room:{fam.G}", "Groceries", fam.Jeff, "milk");
        var (list, _) = await AlwaysAsync(fam.Jeff, fam.PJThread, "Add eggs.", Add("c1", "Groceries", "eggs"));
        // Control: while he is in it, the room is named.
        Text((await MineAsync(fam.Jeff)).GetProperty("active").EnumerateArray().Single(), "where").ShouldBe("Family");

        // He leaves the room, and it is renamed after: its name now is not his to see.
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var room = (await session.LoadAsync<Room>(fam.G))!;
            room.People = [.. room.People.Where(p => p != fam.Jeff)];
            // Words no id, time or number in the answer can hold (a digit marker could turn up in a random id).
            room.Name = "Surprise party for the neighbours";
            session.Store(room);
            await session.SaveChangesAsync();
        }

        var mine = await MineAsync(fam.Jeff);
        mine.GetRawText().ShouldNotContain("Surprise party");
        var rule = mine.GetProperty("active").EnumerateArray().Single();
        (Text(rule, "id"), Text(rule, "where")).ShouldBe((list.ToString(), "A room"));
    }

    [Fact]
    public async Task an_admin_knows_a_rule_by_a_handle_no_guessed_key_confirms()
    {
        var fam = await FamilyAsync();
        // Two rules of Amanda's, for her own things, which Jeff may not see: a danger rule and an account rule.
        var amandas = await f.StartThreadAsync(fam.Amanda, await f.PrivateRoomAsync(fam.Amanda));
        var (danger, _) = await AlwaysAsync(fam.Amanda, amandas, "Edit settings.", Terminal("c1", "echo x >> .bashrc"));
        var (acct, _) = await AlwaysAsync(fam.Amanda, fam.GThread, "@jules do it", Account("c1", AcctC));
        var target = $"person:{fam.Amanda}";

        var rows = (await GetJsonAsync(fam.Jeff, "/api/admin/standing-approvals")).EnumerateArray().ToList();

        rows.Select(r => Text(r, "key")).ShouldBe([null, null]);
        // Every key Jeff could guess at, hashed as a rule's id is: none of them is what he is shown.
        var guesses = DangerousCommands.RuleIds.Select(k => StandingApprovals.IdFor(fam.Amanda, "terminal", target, "danger:" + k))
            .Append(StandingApprovals.IdFor(fam.Amanda, "account_tool", target, AccountKey(AcctC)))
            .ToHashSet();
        guesses.ShouldContain(danger, "the guesses do include the real ids");
        guesses.ShouldContain(acct);
        rows.Select(r => r.GetProperty("id").GetGuid()).ShouldAllBe(id => !guesses.Contains(id));

        // He revokes by the handle he was shown; the rule's id names nothing on his route.
        (await SendAsync(fam.Jeff, HttpMethod.Delete, $"/api/admin/standing-approvals/{danger}")).ShouldBe(404);
        (await RuleAsync(danger))!.Active.ShouldBeTrue();
        var shown = await HandleOfAsync(danger);
        rows.Select(r => r.GetProperty("id").GetGuid()).ShouldContain(shown);
        (await SendAsync(fam.Jeff, HttpMethod.Delete, $"/api/admin/standing-approvals/{shown}")).ShouldBe(204);
        (await RuleAsync(danger))!.Active.ShouldBeFalse();

        // Made again, the rule has a new handle, and the old one names nothing.
        (await AlwaysAsync(fam.Amanda, amandas, "Edit settings again.", Terminal("c1", "echo x >> .bashrc"))).Rule.ShouldBe(danger);
        var again = await HandleOfAsync(danger);
        again.ShouldNotBe(shown);
        (await GetJsonAsync(fam.Jeff, "/api/admin/standing-approvals")).EnumerateArray().Select(r => r.GetProperty("id").GetGuid())
            .ShouldBe(new[] { again, await HandleOfAsync(acct) }, ignoreOrder: true);
        (await SendAsync(fam.Jeff, HttpMethod.Delete, $"/api/admin/standing-approvals/{shown}")).ShouldBe(404);
        (await RuleAsync(danger))!.Active.ShouldBeTrue();
    }

    [Fact]
    public async Task an_always_allowed_shared_list_change_runs_next_time()
    {
        var fam = await FamilyAsync();
        var groceries = await f.SeedListAsync(await f.OrgOfAsync(fam.Jeff), $"room:{fam.G}", "Groceries", fam.Jeff, "milk");
        var (rule, card) = await AlwaysAsync(fam.Jeff, fam.PJThread, "Add eggs.", Add("c1", "Groceries", "eggs"));
        (card.TurnKey, card.StandingKey, card.StandingLabel).ShouldBe(($"list:{groceries.Id}", $"list:{groceries.Id}", "Change the list “Groceries”"));

        var turn = LatestTurn(await AskAsync(fam.Jeff, fam.PJThread, "Add butter.", new FakeStep(Calls: [Add("c1", "groceries", "butter")])));

        var decided = turn.OfType<ApprovalDecided>().ShouldHaveSingleItem();
        (decided.Mode, decided.Rule).ShouldBe((ApprovalModes.StandingRule, (Guid?)rule));
        (await f.AllListsAsync()).ShouldHaveSingleItem().Items.Select(i => i.Text).ShouldBe(["milk", "eggs", "butter"]);

        // A rule is for its own tool: ticking an item off the same list still asks.
        var done = LatestTurn(await AskAsync(fam.Jeff, fam.PJThread, "Tick off milk.",
            new FakeStep(Calls: [new FakeCall("c1", "list_done", JsonSerializer.Serialize(new { name = "Groceries", items = new[] { "milk" } }))])));
        done.OfType<ApprovalDecided>().ShouldBeEmpty();
        (await PendingAsync(fam.PJThread)).ShouldHaveSingleItem().StandingKey.ShouldBe($"list:{groceries.Id}");
    }
}
