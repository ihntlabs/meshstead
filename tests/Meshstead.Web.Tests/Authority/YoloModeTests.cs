using System.Text.Json;
using Marten;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Authority;

/// <summary>
/// Chat yolo mode (8h per person per thread) and Job yolo mode (per job): both slot into the approval cover chain via
/// <see cref="ApprovalAuthority.MayYolo"/> and <see cref="ApprovalModes.Yolo"/>. Verifies coverage, hardline and scope floors,
/// isolation between chat and job turns, expiry/reset rules, and endpoint gates.
/// </summary>
[Collection("meshstead")]
public class YoloModeTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly string[] Tools =
        ["terminal", "list_add", "list_done", "list_clear", "job_manage", "jobs_list", "account_tool", "ssh_key_generate", "knowledge_write", "delegate_task"];

    private static FakeCall Terminal(string id, string command) => new(id, "terminal", JsonSerializer.Serialize(new { command }));
    private static FakeCall Clear(string id, string name) => new(id, "list_clear", JsonSerializer.Serialize(new { name }));

    private async Task<int> SetThreadYoloAsync(Guid person, Guid thread, bool yolo, int? durationMinutes = null)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            object body = durationMinutes is { } mins ? new { yolo, durationMinutes = mins } : new { yolo };
            s.Put.Json(body).ToUrl($"/api/threads/{thread}/yolo");
            s.IgnoreStatusCode();
        });
        return r.Context.Response.StatusCode;
    }

    private async Task<int> SetRoomAllowMemberYoloAsync(Guid person, Guid roomId, bool allowMemberYolo)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Put.Json(new { allowMemberYolo }).ToUrl($"/api/rooms/{roomId}/allow-member-yolo");
            s.IgnoreStatusCode();
        });
        return r.Context.Response.StatusCode;
    }

    private async Task<int> SetJobYoloAsync(Guid person, Guid jobId, bool yolo)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Put.Json(new { yolo }).ToUrl($"/api/jobs/{jobId}/yolo");
            s.IgnoreStatusCode();
        });
        return r.Context.Response.StatusCode;
    }

    private async Task<IReadOnlyList<object>> AskAsync(Guid person, Guid thread, string text, params FakeStep[] script)
    {
        f.Model.Script(script);
        f.Model.Reply = _ => "all done";
        await f.PostAndWaitAsync(person, thread, text);
        return await f.ThreadEventsAsync(thread);
    }

    private async Task<Guid> StartPrivateThreadAsync(Guid person, string agent = "jules")
    {
        var room = await f.PrivateRoomAsync(person, agent);
        return await f.StartThreadAsync(person, room, "Yolo chat");
    }

    [Fact]
    public async Task chat_yolo_covers_own_workspace_turn_key_and_expires_after_eight_hours_and_extends()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: Tools);
        var thread = await StartPrivateThreadAsync(fam.Jeff);

        // Before yolo: settings-file danger parks for approval.
        var before = await AskAsync(fam.Jeff, thread, "clean once", new FakeStep(Calls: [Terminal("c0", "echo x >> .bashrc")]));
        before.OfType<TurnParked>().ShouldNotBeEmpty();

        // Turn yolo on: expires in 8 hours; covered calls run without parking.
        (await SetThreadYoloAsync(fam.Jeff, thread, true)).ShouldBe(200);
        var covered = await AskAsync(fam.Jeff, thread, "clean now",
            new FakeStep(Calls: [Terminal("c1", "echo x >> .bashrc")]));
        covered.OfType<TurnParked>().Where(p => p.TurnId == covered.OfType<TurnStarted>().Last().TurnId).ShouldBeEmpty();
        var decided = covered.OfType<ApprovalDecided>().Single(d => d.CallId == "c1");
        (decided.Granted, decided.By, decided.Mode).ShouldBe((true, (Guid?)fam.Jeff, ApprovalModes.Yolo));

        // Extending yolo moves the 8-hour window forward from the current clock.
        f.Clock.Advance(TimeSpan.FromHours(5));
        (await SetThreadYoloAsync(fam.Jeff, thread, true)).ShouldBe(200);

        // 5 hours later (10h from initial turn-on, 5h from extension) it is still active.
        f.Clock.Advance(TimeSpan.FromHours(5));
        var extended = await AskAsync(fam.Jeff, thread, "still active",
            new FakeStep(Calls: [Terminal("c2", "echo x >> .bashrc")]));
        extended.OfType<ApprovalDecided>().Single(d => d.CallId == "c2").Mode.ShouldBe(ApprovalModes.Yolo);

        // At exactly 8 hours after extension, yolo expires and parks again.
        f.Clock.Advance(TimeSpan.FromHours(3));
        var expired = await AskAsync(fam.Jeff, thread, "expired now",
            new FakeStep(Calls: [Terminal("c3", "echo x >> .bashrc")]));
        expired.OfType<TurnParked>().Where(p => p.TurnId == expired.OfType<TurnStarted>().Last().TurnId).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task chat_yolo_off_stops_covering_subsequent_calls_immediately()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: Tools);
        var thread = await StartPrivateThreadAsync(fam.Jeff);

        (await SetThreadYoloAsync(fam.Jeff, thread, true)).ShouldBe(200);
        var onEvents = await AskAsync(fam.Jeff, thread, "run clean", new FakeStep(Calls: [Terminal("c1", "echo x >> .bashrc")]));
        onEvents.OfType<ApprovalDecided>().Single(d => d.CallId == "c1").Mode.ShouldBe(ApprovalModes.Yolo);

        (await SetThreadYoloAsync(fam.Jeff, thread, false)).ShouldBe(200);
        var offEvents = await AskAsync(fam.Jeff, thread, "run clean again", new FakeStep(Calls: [Terminal("c2", "echo x >> .bashrc")]));
        var turn2 = offEvents.OfType<TurnStarted>().Last().TurnId;
        offEvents.OfType<TurnParked>().Where(p => p.TurnId == turn2).ShouldNotBeEmpty();
        offEvents.OfType<ApprovalDecided>().Where(d => d.CallId == "c2").ShouldBeEmpty();
    }

    [Fact]
    public async Task yolo_never_covers_hardline_dangers_or_never_together_combinations()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: Tools);
        var thread = await StartPrivateThreadAsync(fam.Jeff);
        (await SetThreadYoloAsync(fam.Jeff, thread, true)).ShouldBe(200);

        // Hardline: delete-all and fork-bomb still park.
        var deleteAll = await AskAsync(fam.Jeff, thread, "wipe", new FakeStep(Calls: [Terminal("c1", "rm -rf .")]));
        deleteAll.OfType<TurnParked>().ShouldNotBeEmpty();
        deleteAll.OfType<ApprovalDecided>().Where(d => d.CallId == "c1").ShouldBeEmpty();

        var forkBomb = await AskAsync(fam.Jeff, thread, "bomb", new FakeStep(Calls: [Terminal("c2", ":(){ :|:& };:")]));
        forkBomb.OfType<TurnParked>().Where(p => p.TurnId == forkBomb.OfType<TurnStarted>().Last().TurnId).ShouldNotBeEmpty();
        forkBomb.OfType<ApprovalDecided>().Where(d => d.CallId == "c2").ShouldBeEmpty();

        // Multi-danger containing NeverTogether (force-push) still parks.
        var neverTogether = await AskAsync(fam.Jeff, thread, "force push",
            new FakeStep(Calls: [Terminal("c3", "echo x >> .bashrc && git push --force")]));
        neverTogether.OfType<TurnParked>().Where(p => p.TurnId == neverTogether.OfType<TurnStarted>().Last().TurnId).ShouldNotBeEmpty();
        neverTogether.OfType<ApprovalDecided>().Where(d => d.CallId == "c3").ShouldBeEmpty();
    }

    [Fact]
    public async Task yolo_never_covers_unkeyed_cards_like_job_manage_or_list_clear()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["list_clear", "job_manage"]);
        var org = await f.OrgOfAsync(fam.Jeff);
        await f.SeedListAsync(org, $"person:{fam.Jeff}", "Shopping", fam.Jeff, "milk");
        var thread = await StartPrivateThreadAsync(fam.Jeff);
        (await SetThreadYoloAsync(fam.Jeff, thread, true)).ShouldBe(200);

        // list_clear has no TurnKey: still parks.
        var clearEvents = await AskAsync(fam.Jeff, thread, "clear list", new FakeStep(Calls: [Clear("c1", "Shopping")]));
        clearEvents.OfType<TurnParked>().ShouldNotBeEmpty();
        clearEvents.OfType<ApprovalDecided>().Where(d => d.CallId == "c1").ShouldBeEmpty();

        // job_manage create with a check has no TurnKey: still parks.
        var jobCall = new FakeCall("c2", "job_manage", JsonSerializer.Serialize(new
        {
            action = "create",
            name = "Watcher",
            cron = "0 8 * * 1",
            instruction = "Check it",
            check = new { fetch = new[] { "https://example.com/status" } },
        }));
        var jobEvents = await AskAsync(fam.Jeff, thread, "make job", new FakeStep(Calls: [jobCall]));
        jobEvents.OfType<TurnParked>().Where(p => p.TurnId == jobEvents.OfType<TurnStarted>().Last().TurnId).ShouldNotBeEmpty();
        jobEvents.OfType<ApprovalDecided>().Where(d => d.CallId == "c2").ShouldBeEmpty();
    }

    [Fact]
    public async Task chat_yolo_covers_shared_room_member_mentions_respects_room_toggle_and_blocks_other_members_and_listening()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: Tools);
        await f.SeedListAsync(await f.OrgOfAsync(fam.Jeff), $"room:{fam.G}", "Shared", fam.Jeff, "bread");
        (await SetThreadYoloAsync(fam.Jeff, fam.GThread, true)).ShouldBe(200);

        // 1. Shared room workspace (Scope.Room) IS covered for Jeff's own @mention turn (including multi-finding TogetherNeed).
        var roomCmd = await AskAsync(fam.Jeff, fam.GThread, "@jules clean shared room",
            new FakeStep(Calls: [Terminal("c1", "echo x >> .bashrc && git reset --hard")]));
        var turn1 = roomCmd.OfType<TurnStarted>().Last().TurnId;
        roomCmd.OfType<TurnParked>().Where(p => p.TurnId == turn1).ShouldBeEmpty();
        var decided1 = roomCmd.OfType<ApprovalDecided>().Single(d => d.CallId == "c1");
        (decided1.Granted, decided1.By, decided1.Mode).ShouldBe((true, (Guid?)fam.Jeff, ApprovalModes.Yolo));

        // 2. Another member's turn (Amanda) with her own target is never covered by Jeff's yolo.
        var amandaTurn = await AskAsync(fam.Amanda, fam.GThread, "@jules run account",
            new FakeStep(Calls: [new FakeCall("c2", "account_tool", "{}")]));
        amandaTurn.OfType<TurnParked>().Where(p => p.TurnId == amandaTurn.OfType<TurnStarted>().Last().TurnId).ShouldNotBeEmpty();
        amandaTurn.OfType<ApprovalDecided>().Where(d => d.CallId == "c2").ShouldBeEmpty();

        // 3. Listening (TurnMode.Optional) turn ignores Jeff's yolo even for Jeff's own-scoped card.
        await AskAsync(fam.Jeff, fam.GThread, "@jules hello", new FakeStep("Hi!"));
        var listeningEvents = await AskAsync(fam.Jeff, fam.GThread, "also run account tool",
            new FakeStep(Calls: [new FakeCall("c3", "account_tool", "{}")]));
        var listeningTurn = listeningEvents.OfType<TurnStarted>().Last();
        listeningTurn.Mode.ShouldBe(TurnMode.Optional);
        listeningEvents.OfType<TurnParked>().Where(p => p.TurnId == listeningTurn.TurnId).ShouldNotBeEmpty();
        listeningEvents.OfType<ApprovalDecided>().Where(d => d.CallId == "c3").ShouldBeEmpty();

        // 4. Disabling AllowMemberYolo on the shared room immediately blocks Jeff's already-active yolo AND refuses enabling yolo (409).
        (await SetRoomAllowMemberYoloAsync(fam.Jeff, fam.G, false)).ShouldBe(204);
        (await SetThreadYoloAsync(fam.Amanda, fam.GThread, true)).ShouldBe(409);
        var lockedEvents = await AskAsync(fam.Jeff, fam.GThread, "@jules touch bashrc",
            new FakeStep(Calls: [Terminal("c4", "echo x >> .bashrc")]));
        var turn4 = lockedEvents.OfType<TurnStarted>().Last().TurnId;
        lockedEvents.OfType<TurnParked>().Where(p => p.TurnId == turn4).ShouldNotBeEmpty();
        lockedEvents.OfType<ApprovalDecided>().Where(d => d.CallId == "c4").ShouldBeEmpty();
        // Turning yolo OFF is still allowed even when room disabled member yolo.
        (await SetThreadYoloAsync(fam.Jeff, fam.GThread, false)).ShouldBe(200);
    }

    [Fact]
    public async Task yolo_duration_presets_and_approval_view_yolo_eligible_flag_work()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: Tools);
        var thread = await StartPrivateThreadAsync(fam.Jeff);

        // 1. Routine card exposes yoloEligible = true; hardline card exposes yoloEligible = false.
        await AskAsync(fam.Jeff, thread, "run two commands",
            new FakeStep(Calls: [Terminal("c_routine", "echo x >> .bashrc"), Terminal("c_hard", "rm -rf .")]));
        var cardsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/threads/{thread}/approvals");
            s.StatusCodeShouldBe(200);
        });
        using (var doc = JsonDocument.Parse(cardsRes.ReadAsText()))
        {
            var byCall = doc.RootElement.EnumerateArray().ToDictionary(e => e.GetProperty("callId").GetString()!);
            byCall["c_routine"].GetProperty("yoloEligible").GetBoolean().ShouldBeTrue();
            byCall["c_hard"].GetProperty("yoloEligible").GetBoolean().ShouldBeFalse();
        }

        // 2. 1-hour preset (60 minutes) expires after 1 hour.
        (await SetThreadYoloAsync(fam.Jeff, thread, true, durationMinutes: 60)).ShouldBe(200);
        f.Clock.Advance(TimeSpan.FromMinutes(45));
        var active = await AskAsync(fam.Jeff, thread, "still active",
            new FakeStep(Calls: [Terminal("c_1h_ok", "echo x >> .bashrc")]));
        active.OfType<ApprovalDecided>().Single(d => d.CallId == "c_1h_ok").Mode.ShouldBe(ApprovalModes.Yolo);

        f.Clock.Advance(TimeSpan.FromMinutes(20));
        var expired = await AskAsync(fam.Jeff, thread, "expired after 1h",
            new FakeStep(Calls: [Terminal("c_1h_exp", "echo x >> .bashrc")]));
        var expTurn = expired.OfType<TurnStarted>().Last().TurnId;
        expired.OfType<TurnParked>().Where(p => p.TurnId == expTurn).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task yolo_covers_shared_list_knowledge_write_plain_jobs_and_new_ssh_key_while_blocking_deletes_and_rotates()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["list_add", "knowledge_write", "job_manage"]);
        var org = await f.OrgOfAsync(fam.Jeff);
        await f.SeedListAsync(org, $"room:{fam.G}", "Groceries", fam.Jeff, "apples");
        var thread = await StartPrivateThreadAsync(fam.Jeff);
        (await SetThreadYoloAsync(fam.Jeff, thread, true)).ShouldBe(200);

        // 1. Shared list_add from private chat is covered by yolo; list_clear still parks.
        var listAddEvents = await AskAsync(fam.Jeff, thread, "add milk to groceries",
            new FakeStep(Calls: [new FakeCall("l1", "list_add", JsonSerializer.Serialize(new { name = "Groceries", items = new[] { "milk" } }))]));
        listAddEvents.OfType<ApprovalDecided>().Single(d => d.CallId == "l1").Mode.ShouldBe(ApprovalModes.Yolo);

        // 2. Knowledge create_collection + upsert_doc on Org scope are covered; delete_doc is unkeyed and parks!
        var kbCreate = await AskAsync(fam.Jeff, thread, "create handbook",
            new FakeStep(Calls: [new FakeCall("k1", "knowledge_write", JsonSerializer.Serialize(new { action = "create_collection", slug = "handbook", name = "Handbook", scope = "org" }))]));
        kbCreate.OfType<ApprovalDecided>().Single(d => d.CallId == "k1").Mode.ShouldBe(ApprovalModes.Yolo);

        var kbUpsert = await AskAsync(fam.Jeff, thread, "write doc",
            new FakeStep(Calls: [new FakeCall("k2", "knowledge_write", JsonSerializer.Serialize(new { action = "upsert_doc", collection = "handbook", path = "intro.md", content = "# Intro" }))]));
        kbUpsert.OfType<ApprovalDecided>().Single(d => d.CallId == "k2").Mode.ShouldBe(ApprovalModes.Yolo);

        var kbDelete = await AskAsync(fam.Jeff, thread, "delete doc",
            new FakeStep(Calls: [new FakeCall("k3", "knowledge_write", JsonSerializer.Serialize(new { action = "delete_doc", collection = "handbook", path = "intro.md" }))]));
        var kbDelTurn = kbDelete.OfType<TurnStarted>().Last().TurnId;
        kbDelete.OfType<TurnParked>().Where(p => p.TurnId == kbDelTurn).ShouldNotBeEmpty();
        kbDelete.OfType<ApprovalDecided>().Where(d => d.CallId == "k3").ShouldBeEmpty();

        // 3. 2nd plain private job in same reply is covered by yolo (job:plain).
        var job1 = new FakeCall("j1", "job_manage", JsonSerializer.Serialize(new { action = "create", name = "First", cron = "0 8 * * 1", instruction = "Say hi" }));
        var job2 = new FakeCall("j2", "job_manage", JsonSerializer.Serialize(new { action = "create", name = "Second", cron = "0 9 * * 1", instruction = "Say hello" }));
        var jobsEvents = await AskAsync(fam.Jeff, thread, "create two plain jobs",
            new FakeStep(Calls: [job1]),
            new FakeStep(Calls: [job2]));
        var jobsTurn = jobsEvents.OfType<TurnStarted>().Last().TurnId;
        jobsEvents.OfType<TurnParked>().Where(p => p.TurnId == jobsTurn).ShouldBeEmpty();
        jobsEvents.OfType<ApprovalDecided>().Single(d => d.CallId == "j2").Mode.ShouldBe(ApprovalModes.Yolo);

        // 4. SshKeyGenerateTool: new key (!exists) emits TurnKey = ssh-keygen:create; rotate: true emits TurnKey = null.
        var registry = f.Host.Services.GetRequiredService<ToolRegistry>();
        registry.TryGet(SshKeyGenerateTool.Name, out var sshTool).ShouldBeTrue();
        await using var scope = f.Host.Services.CreateAsyncScope();
        var privateRoom = await f.PrivateRoomAsync(fam.Jeff, "jules");
        var ctx = new TurnContext(new OrgId(org), new RoomId(privateRoom), new ThreadId(thread), new PersonId(fam.Jeff),
            new HashSet<PersonId> { new(fam.Jeff) }, new AgentId("jules"), null, [Initiators.Person(new PersonId(fam.Jeff))], new TurnId(Guid.NewGuid()));
        var createKeyNeed = await sshTool.ApprovalNeededAsync(
            new ToolCall("s1", SshKeyGenerateTool.Name, JsonSerializer.Serialize(new { name = "HOMELAB_SSH" })),
            ctx, scope.ServiceProvider, CancellationToken.None);
        createKeyNeed.ShouldNotBeNull().TurnKey.ShouldBe("ssh-keygen:create");

        var rotateKeyNeed = await sshTool.ApprovalNeededAsync(
            new ToolCall("s2", SshKeyGenerateTool.Name, JsonSerializer.Serialize(new { name = "HOMELAB_SSH", rotate = true })),
            ctx, scope.ServiceProvider, CancellationToken.None);
        rotateKeyNeed.ShouldNotBeNull().TurnKey.ShouldBeNull();
    }

    [Fact]
    public async Task subagent_tool_runner_honors_parent_thread_yolo_and_standing_rules_while_blocking_hardlines()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: Tools);
        var org = await f.OrgOfAsync(fam.Jeff);
        var privateRoom = await f.PrivateRoomAsync(fam.Jeff, "jules");
        var thread = await f.StartThreadAsync(fam.Jeff, privateRoom, "Subagent yolo");
        var runner = f.Host.Services.GetRequiredService<Meshstead.Subagents.ISubagentToolRunner>();

        var ctx = new TurnContext(
            new OrgId(org),
            new RoomId(privateRoom),
            new ThreadId(thread),
            new PersonId(fam.Jeff),
            new HashSet<PersonId> { new(fam.Jeff) },
            new AgentId("jules"),
            null,
            [Initiators.Person(new PersonId(fam.Jeff))],
            new TurnId(Guid.NewGuid()));

        var optionalTurnId = Guid.NewGuid();
        var requiredTurnId = Guid.NewGuid();
        var depth1OptId = Guid.NewGuid();
        var depth2OptId = Guid.NewGuid();
        var depth1ReqId = Guid.NewGuid();
        var depth2ReqId = Guid.NewGuid();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new TurnRecord { Id = optionalTurnId, ThreadId = thread, Speaker = fam.Jeff, Agent = "jules", Mode = TurnMode.Optional });
            session.Store(new TurnRecord { Id = requiredTurnId, ThreadId = thread, Speaker = fam.Jeff, Agent = "jules", Mode = TurnMode.Required });
            session.Store(new Meshstead.Subagents.SubagentRun { Id = depth1OptId, OrgId = org, RoomId = privateRoom, ParentThreadId = thread, ParentTurnId = optionalTurnId, ParentAgentId = "jules", SpeakerId = fam.Jeff, TargetAgentId = "jules", Depth = 1 });
            // Simulate legacy/nested depth-2 whose ParentTurnId points to depth-1 SubagentRun instead of TurnRecord: ResolveRootRunAsync walks to root!
            session.Store(new Meshstead.Subagents.SubagentRun { Id = depth2OptId, OrgId = org, RoomId = privateRoom, ParentThreadId = thread, ParentTurnId = depth1OptId, ParentSubagentRunId = depth1OptId, ParentAgentId = "jules", SpeakerId = fam.Jeff, TargetAgentId = "jules", Depth = 2 });
            session.Store(new Meshstead.Subagents.SubagentRun { Id = depth1ReqId, OrgId = org, RoomId = privateRoom, ParentThreadId = thread, ParentTurnId = requiredTurnId, ParentAgentId = "jules", SpeakerId = fam.Jeff, TargetAgentId = "jules", Depth = 1 });
            session.Store(new Meshstead.Subagents.SubagentRun { Id = depth2ReqId, OrgId = org, RoomId = privateRoom, ParentThreadId = thread, ParentTurnId = requiredTurnId, ParentSubagentRunId = depth1ReqId, ParentAgentId = "jules", SpeakerId = fam.Jeff, TargetAgentId = "jules", Depth = 2 });
            await session.SaveChangesAsync();
        }

        // Without YOLO or standing rule, account_tool is denied inside subagent.
        var denied = await runner.ExecuteAsync(new Meshstead.Subagents.SubagentToolRequest(
            depth1ReqId, 1, 1, ["account_tool", "terminal"],
            new ToolCall("sub_0", "account_tool", "{}"), ctx, null), CancellationToken.None);
        denied.Outcome.ShouldBe(ToolOutcome.Denied);

        // Turn parent thread YOLO ON: routine turn-keyed call (account_tool) succeeds in subagent, while hardline (rm -rf .) stays denied!
        (await SetThreadYoloAsync(fam.Jeff, thread, true)).ShouldBe(200);
        var allowed = await runner.ExecuteAsync(new Meshstead.Subagents.SubagentToolRequest(
            depth1ReqId, 1, 1, ["account_tool", "terminal"],
            new ToolCall("sub_1", "account_tool", "{}"), ctx, null), CancellationToken.None);
        allowed.Outcome.ShouldBe(ToolOutcome.Succeeded);

        var hardline = await runner.ExecuteAsync(new Meshstead.Subagents.SubagentToolRequest(
            depth1ReqId, 1, 1, ["account_tool", "terminal"],
            new ToolCall("sub_2", "terminal", JsonSerializer.Serialize(new { command = "rm -rf ." })), ctx, null), CancellationToken.None);
        hardline.Outcome.ShouldBe(ToolOutcome.Denied);

        // Turn parent thread YOLO OFF and create a standing rule for account_tool: subagent honors the standing rule!
        (await SetThreadYoloAsync(fam.Jeff, thread, false)).ShouldBe(200);
        var standingKey = TestTools.AccountTool.StandingKeyFor(f.Tools.Account.Using);
        var target = Scope.Person(new PersonId(fam.Jeff)).ToString();
        var ruleId = StandingApprovals.IdFor(fam.Jeff, "account_tool", target, standingKey);
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Events.StartStream<StandingApprovalRule>(ruleId,
                new StandingApprovalCreated(ruleId, org, fam.Jeff, "account_tool", target, standingKey,
                    "Use account", thread, Guid.NewGuid(), "seed", f.Clock.GetUtcNow(), Guid.NewGuid()));
            await session.SaveChangesAsync();
        }
        var byRule = await runner.ExecuteAsync(new Meshstead.Subagents.SubagentToolRequest(
            depth1ReqId, 1, 1, ["account_tool"],
            new ToolCall("sub_3", "account_tool", "{}"), ctx, null), CancellationToken.None);
        byRule.Outcome.ShouldBe(ToolOutcome.Succeeded);

        // Regression tests for depth-2 nested subagent under Optional (listening) turn + multi-initiator fail-closed:
        (await SetThreadYoloAsync(fam.Jeff, thread, true)).ShouldBe(200);

        // Depth-2 subagent under an Optional (listening) turn fails closed even when YOLO + standing rule exist!
        var depth2OptDenied = await runner.ExecuteAsync(new Meshstead.Subagents.SubagentToolRequest(
            depth2OptId, 1, 2, ["account_tool"],
            new ToolCall("sub_opt2", "account_tool", "{}"), ctx with { Turn = new TurnId(depth2OptId) }, null), CancellationToken.None);
        depth2OptDenied.Outcome.ShouldBe(ToolOutcome.Denied);

        // Depth-2 subagent under a Required turn succeeds under active YOLO!
        var depth2ReqOk = await runner.ExecuteAsync(new Meshstead.Subagents.SubagentToolRequest(
            depth2ReqId, 1, 2, ["account_tool"],
            new ToolCall("sub_req2", "account_tool", "{}"), ctx with { Turn = new TurnId(depth2ReqId) }, null), CancellationToken.None);
        depth2ReqOk.Outcome.ShouldBe(ToolOutcome.Succeeded);

        // Multi-initiator context fails closed under chat YOLO (BySpeaker requires single speaker initiator).
        var multiInitCtx = ctx with { InitiatedBy = [Initiators.Person(new PersonId(fam.Jeff)), Initiators.Person(new PersonId(fam.Amanda))] };
        var multiInitDenied = await runner.ExecuteAsync(new Meshstead.Subagents.SubagentToolRequest(
            depth1ReqId, 1, 1, ["terminal"],
            new ToolCall("sub_multi", "terminal", JsonSerializer.Serialize(new { command = "echo x >> .bashrc" })), multiInitCtx, null), CancellationToken.None);
        multiInitDenied.Outcome.ShouldBe(ToolOutcome.Denied);

        // Missing SubagentRun fails closed!
        var missingRunDenied = await runner.ExecuteAsync(new Meshstead.Subagents.SubagentToolRequest(
            Guid.NewGuid(), 1, 1, ["account_tool"],
            new ToolCall("sub_missing", "account_tool", "{}"), ctx, null), CancellationToken.None);
        missingRunDenied.Outcome.ShouldBe(ToolOutcome.Denied);
    }

    [Fact]
    public async Task posting_slash_yolo_as_a_message_changes_no_mode_and_no_tool_exposes_yolo()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: Tools);
        var thread = await StartPrivateThreadAsync(fam.Jeff);

        // Posting "/yolo" straight to POST /api/threads/{id}/messages does not activate yolo.
        await AskAsync(fam.Jeff, thread, "/yolo", new FakeStep("ok"));
        await using (var q = f.Query())
        {
            var loaded = (await q.LoadAsync<ConversationThread>(thread)).ShouldNotBeNull();
            loaded.YoloUntil.ShouldBeEmpty();
        }

        // No tool offers a yolo setting.
        var catalog = f.Host.Services.GetRequiredService<IToolCatalog>();
        catalog.All.ShouldNotContain(t => t.Name.Contains("yolo", StringComparison.OrdinalIgnoreCase));
        var jobManage = catalog.All.Single(t => t.Name == JobTools.Manage);
        jobManage.ParametersSchema.ShouldNotContain("yolo", Case.Insensitive);
    }

    [Fact]
    public async Task job_yolo_covers_job_turn_ignores_chat_yolo_resets_on_behavior_edit_and_respects_pause()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: Tools);
        var job = JobTestData.Weekly(w, "Yolo watcher", "Check workspace.");
        await f.InsertJobsAsync(job);

        // Create the Briefs & alerts thread first by running once without yolo, and verify it parks on a card.
        f.Model.Reply = _ => "done";
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c0", "account_tool", "{}")]));
        await f.TickJobsAsync(JobTestData.MondayAt8NewYork.AddSeconds(5));
        Guid briefs;
        await using (var q = f.Query())
            briefs = (await q.LoadAsync<Room>(w.PrivateA))!.BriefsThreadId.ShouldNotBeNull();

        // Deny the first card so the first run finishes and clears job.Run.
        var card0 = (await f.ThreadEventsAsync(briefs)).OfType<ApprovalRequested>().Single(a => a.CallId == "c0");
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Post.Url($"/api/threads/{briefs}/approvals/{card0.TurnId}/{card0.CallId}/deny"); s.StatusCodeShouldBe(204); })));

        // Turning chat yolo ON on Briefs & alerts does NOT cover a job whose Job.Yolo is false!
        (await SetThreadYoloAsync(w.MemberA, briefs, true)).ShouldBe(200);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "account_tool", "{}")]));
        await f.TickJobsAsync(JobTestData.NextMondayAt8NewYork.AddSeconds(5));
        var card1 = (await f.ThreadEventsAsync(briefs)).OfType<ApprovalRequested>().Single(a => a.CallId == "c1");
        (await f.ThreadEventsAsync(briefs)).OfType<ApprovalDecided>().Where(d => d.CallId == "c1").ShouldBeEmpty();
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Post.Url($"/api/threads/{briefs}/approvals/{card1.TurnId}/{card1.CallId}/deny"); s.StatusCodeShouldBe(204); })));

        // Turn chat yolo OFF and turn Job.Yolo ON: now the job turn auto-approves with ApprovalModes.Yolo.
        (await SetThreadYoloAsync(w.MemberA, briefs, false)).ShouldBe(200);
        (await SetJobYoloAsync(w.MemberA, job.Id, true)).ShouldBe(204);
        (await f.JobAsync(job.Id)).Yolo.ShouldBeTrue();

        f.Model.Script(new FakeStep(Calls: [new FakeCall("c2", "account_tool", "{}")]));
        await f.TickJobsAsync(JobTestData.NextMondayAt8NewYork.AddDays(7).AddSeconds(5));
        var decided2 = (await f.ThreadEventsAsync(briefs)).OfType<ApprovalDecided>().Single(d => d.CallId == "c2");
        (decided2.Granted, decided2.By, decided2.Mode).ShouldBe((true, (Guid?)w.MemberA, ApprovalModes.Yolo));

        // Updating only name/schedule via job_manage keeps Job.Yolo true.
        var current = await f.JobAsync(job.Id);
        var renameExec = f.JobCall(w, JobTools.Manage, new
        {
            action = "update",
            id = current.Id.ToString(),
            version = current.Version.ToString(),
            name = "Renamed watcher",
            cron = "0 8 * * 1",
            instruction = current.Instruction,
        }, w.PrivateA, w.MemberA);
        var renameReply = await f.ExecutedListAsync(renameExec);
        renameReply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        (await f.JobAsync(job.Id)).Yolo.ShouldBeTrue();

        // Updating instruction via job_manage resets Job.Yolo to false.
        current = await f.JobAsync(job.Id);
        var editExec = f.JobCall(w, JobTools.Manage, new
        {
            action = "update",
            id = current.Id.ToString(),
            version = current.Version.ToString(),
            name = current.Name,
            cron = "0 8 * * 1",
            instruction = "Changed instruction.",
        }, w.PrivateA, w.MemberA);
        var editReply = await f.ExecutedListAsync(editExec);
        editReply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        editReply.Content.ShouldContain("Yolo mode was turned off");
        (await f.JobAsync(job.Id)).Yolo.ShouldBeFalse();
    }

    [Fact]
    public async Task execute_tool_refuses_yolo_grant_when_turn_key_no_longer_matches()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: Tools);
        var turn = Guid.NewGuid();
        var wire = new TurnContextWire(w.Org, w.PrivateA, Guid.NewGuid(), w.MemberA, [w.MemberA], SkillWorld.Agent, turn);
        var mismatch = new ExecuteTool(wire.Thread, turn, 1,
            new ToolCall("c1", "terminal", JsonSerializer.Serialize(new { command = "rm -rf ." })),
            wire, f.Clock.GetUtcNow().AddMinutes(1),
            Approved: true,
            ApprovedTarget: $"person:{w.MemberA}",
            ApprovedKey: "danger:settings-file",
            ApprovedMode: ApprovalModes.Yolo);

        var reply = await f.ExecutedListAsync(mismatch);
        reply.Outcome.ShouldBe(ToolOutcome.Refused);
        reply.Content.ShouldBe("What this would change is no longer what was approved. Ask again.");
    }

    [Fact]
    public async Task yolo_endpoints_enforce_ownership_membership_validation_and_state_gates()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: Tools);
        var outsider = (await f.AddPersonAsync(fam.Jeff, "Outsider")).PersonId;
        var org = await f.OrgOfAsync(fam.Jeff);
        var activeJob = new Job
        {
            Id = Guid.NewGuid(),
            OrgId = org,
            Owner = fam.Jeff,
            Agent = "jules",
            Name = "Weekly",
            Schedule = new JobSchedule("0 8 * * 1", null),
            TimeZone = "America/New_York",
            Instruction = "Check",
            State = JobState.On,
            NextRunAt = JobTestData.MondayAt8NewYork,
        };
        var doneJob = new Job
        {
            Id = Guid.NewGuid(),
            OrgId = org,
            Owner = fam.Jeff,
            Agent = "jules",
            Name = "Done",
            Schedule = new JobSchedule(null, new DateTimeOffset(2030, 11, 1, 12, 0, 0, TimeSpan.Zero)),
            TimeZone = "America/New_York",
            Instruction = "Once",
            State = JobState.Done,
        };
        await f.InsertJobsAsync(activeJob, doneJob);

        // PUT /api/jobs/{id}/yolo: non-owner (even another admin or member) gets 404, missing body 400, done job + true gets 409.
        (await SetJobYoloAsync(fam.Amanda, activeJob.Id, true)).ShouldBe(404);
        (await SetJobYoloAsync(outsider, activeJob.Id, true)).ShouldBe(404);
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new { }).ToUrl($"/api/jobs/{activeJob.Id}/yolo"); s.StatusCodeShouldBe(400); });
        (await SetJobYoloAsync(fam.Jeff, doneJob.Id, true)).ShouldBe(409);
        (await SetJobYoloAsync(fam.Jeff, doneJob.Id, false)).ShouldBe(204);

        // PUT /api/threads/{id}/yolo: outsider gets 404, missing body 400, archived room gets 409.
        (await SetThreadYoloAsync(outsider, fam.GThread, true)).ShouldBe(404);
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new { }).ToUrl($"/api/threads/{fam.GThread}/yolo"); s.StatusCodeShouldBe(400); });
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Post.Url($"/api/rooms/{fam.G}/archive"); s.StatusCodeShouldBe(204); });
        (await SetThreadYoloAsync(fam.Jeff, fam.GThread, true)).ShouldBe(409);
    }
}
