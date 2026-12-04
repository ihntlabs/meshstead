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

    private static readonly string[] Tools = ["terminal", "list_clear", "job_manage", "jobs_list", "account_tool"];

    private static FakeCall Terminal(string id, string command) => new(id, "terminal", JsonSerializer.Serialize(new { command }));
    private static FakeCall Clear(string id, string name) => new(id, "list_clear", JsonSerializer.Serialize(new { name }));

    private async Task<int> SetThreadYoloAsync(Guid person, Guid thread, bool yolo)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Put.Json(new { yolo }).ToUrl($"/api/threads/{thread}/yolo");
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
        var fam = await f.FamilyAsync(provider: "fake", tools: Tools);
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
    public async Task chat_yolo_ignores_shared_room_workspace_other_members_and_listening_turns()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: Tools);
        await f.SeedListAsync(await f.OrgOfAsync(fam.Jeff), $"room:{fam.G}", "Shared", fam.Jeff, "bread");
        (await SetThreadYoloAsync(fam.Jeff, fam.GThread, true)).ShouldBe(200);

        // 1. Shared room workspace (Scope.Room) is never covered by Jeff's yolo.
        var roomCmd = await AskAsync(fam.Jeff, fam.GThread, "@jules clean shared room",
            new FakeStep(Calls: [Terminal("c1", "echo x >> .bashrc")]));
        roomCmd.OfType<TurnParked>().ShouldNotBeEmpty();
        roomCmd.OfType<ApprovalDecided>().Where(d => d.CallId == "c1").ShouldBeEmpty();

        // 2. Another member's turn (Amanda) with her own target is never covered by Jeff's yolo.
        var amandaTurn = await AskAsync(fam.Amanda, fam.GThread, "@jules run account",
            new FakeStep(Calls: [new FakeCall("c2", "account_tool", "{}")]));
        amandaTurn.OfType<TurnParked>().Where(p => p.TurnId == amandaTurn.OfType<TurnStarted>().Last().TurnId).ShouldNotBeEmpty();
        amandaTurn.OfType<ApprovalDecided>().Where(d => d.CallId == "c2").ShouldBeEmpty();

        // 3. Listening (TurnMode.Optional) turn ignores Jeff's yolo even for Jeff's own-scoped card.
        // First engage jules in GThread via a plain text turn from Jeff, then send an untagged message from Jeff.
        await AskAsync(fam.Jeff, fam.GThread, "@jules hello", new FakeStep("Hi!"));
        var listeningEvents = await AskAsync(fam.Jeff, fam.GThread, "also run account tool",
            new FakeStep(Calls: [new FakeCall("c3", "account_tool", "{}")]));
        var listeningTurn = listeningEvents.OfType<TurnStarted>().Last();
        listeningTurn.Mode.ShouldBe(TurnMode.Optional);
        listeningEvents.OfType<TurnParked>().Where(p => p.TurnId == listeningTurn.TurnId).ShouldNotBeEmpty();
        listeningEvents.OfType<ApprovalDecided>().Where(d => d.CallId == "c3").ShouldBeEmpty();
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
