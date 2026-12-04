using System.Text.Json;
using Marten;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// Phase 4d end-to-end integration tests:
/// - Shared-room scheduled jobs (target room execution, job list fields, personal-secret refusal)
/// - Deny-and-carry-on overnight job mode (endpoint gate + non-parking tool decline during job turns)
/// - Open-to-org ("Everyone in org") shared rooms (create, auto-join new people, refuse leave/manual people, toggle)
/// - Private-to-shared preview-before-share excerpts (preview, authorization boundaries, share into new/existing threads)
/// </summary>
[Collection("meshstead")]
public class Phase4dSharedRoomJobsAndShareTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task shared_room_job_runs_in_target_room_and_refuses_personal_secrets()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: ["job_manage", "jobs_list"]);
        var job = JobTestData.Weekly(w, "Team digest", "Summarize open work.");
        job.TargetRoomId = w.Shared;
        await f.InsertJobsAsync(job);

        f.Model.Script(new FakeStep("Morning shared digest complete."));
        f.Model.Reply = _ => "Morning shared digest complete.";
        await f.TickJobsAsync(JobTestData.MondayAt8NewYork.AddSeconds(5));

        Room sharedRoom;
        await using (var q = f.Query())
            sharedRoom = (await q.LoadAsync<Room>(w.Shared)).ShouldNotBeNull();

        sharedRoom.BriefsThreadId.ShouldNotBeNull();
        var events = await f.ThreadEventsAsync(sharedRoom.BriefsThreadId.Value);
        events.OfType<MessagePosted>().ShouldContain(m => m.AuthorKind == AuthorKind.Job && m.Text.Contains("Summarize open work."));
        events.OfType<MessagePosted>().ShouldContain(m => m.AuthorKind == AuthorKind.Agent && m.Text == "Morning shared digest complete.");

        // GET /api/jobs exposes targetRoomId and targetRoomName.
        var listResp = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Get.Url("/api/jobs");
            s.StatusCodeShouldBe(200);
        });
        var rows = JsonDocument.Parse(await listResp.ReadAsTextAsync()).RootElement.GetProperty("jobs");
        var row = rows.EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == job.Id);
        row.GetProperty("targetRoomId").GetGuid().ShouldBe(w.Shared);
        row.GetProperty("targetRoomName").GetString().ShouldBe("Shared");

        // Personal secrets cannot be bound to a job that posts into a shared room.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Put.Json(new { kind = "token", description = "Private key", value = "sec-123" }).ToUrl("/api/me/secrets/MY_KEY");
            s.StatusCodeShouldBe(200);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Put.Json(new { secrets = new[] { "MY_KEY" } }).ToUrl($"/api/jobs/{job.Id}/secrets");
            s.StatusCodeShouldBe(400);
        });

        // Personal mail/calendar arrival triggers cannot be set on a shared-room job (tool or endpoint).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Put.Json(new { source = JobArrivalSource.Mail, mode = JobArrivalMode.OnArrival }).ToUrl($"/api/jobs/{job.Id}/arrival");
            s.StatusCodeShouldBe(400);
        });

        var arrivalCreate = await f.ExecuteListAsync(f.JobCall(w, JobTools.Manage, new
        {
            action = "create",
            name = "Leak check",
            target_room = "Shared",
            arrival = new { source = "mail", mode = "on_arrival" },
            instruction = "Check inbox.",
        }, w.PrivateA, w.MemberA));
        arrivalCreate.ShouldBeOfType<ToolExecuted>().Outcome.ShouldBe(ToolOutcome.Failed);
    }

    [Fact]
    public async Task deny_and_carry_on_mode_declines_unpermitted_tools_without_parking_and_respects_gates()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: ["account_tool"]);
        var job = JobTestData.Weekly(w, "Overnight check", "Check items.");
        await f.InsertJobsAsync(job);

        // Non-owner cannot toggle; Done job cannot turn it on.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberB);
            s.Put.Json(new { denyAndCarryOn = true }).ToUrl($"/api/jobs/{job.Id}/deny-and-carry-on");
            s.StatusCodeShouldBe(404);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Put.Json(new { denyAndCarryOn = true }).ToUrl($"/api/jobs/{job.Id}/deny-and-carry-on");
            s.StatusCodeShouldBe(204);
        });
        (await f.JobAsync(job.Id)).DenyAndCarryOn.ShouldBeTrue();

        // When the job invokes an unpermitted tool, DenyAndCarryOn denies it immediately without parking on a card.
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c1", "account_tool", "{}")]),
            new FakeStep("Carried on without approval."));
        f.Model.Reply = _ => "Carried on without approval.";
        await f.TickJobsAsync(JobTestData.MondayAt8NewYork.AddSeconds(5));

        Room privRoom;
        await using (var q = f.Query())
            privRoom = (await q.LoadAsync<Room>(w.PrivateA)).ShouldNotBeNull();
        var events = await f.ThreadEventsAsync(privRoom.BriefsThreadId.ShouldNotBeNull());

        events.OfType<ApprovalRequested>().ShouldBeEmpty();
        events.OfType<TurnParked>().ShouldBeEmpty();
        var completed = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        completed.CallId.ShouldBe("c1");
        completed.Outcome.ShouldBe(ToolOutcome.Denied);
        completed.Content.ShouldBe(Approvals.DenyAndCarryOnContent);
        events.OfType<MessagePosted>().ShouldContain(m => m.AuthorKind == AuthorKind.Agent && m.Text == "Carried on without approval.");
    }

    [Fact]
    public async Task open_to_org_shared_rooms_include_all_members_auto_join_new_people_and_enforce_rules()
    {
        var w = await f.SkillWorldAsync();

        var createResp = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Post.Json(new { name = "Town Square", people = Array.Empty<Guid>(), agents = new[] { SkillWorld.Agent }, openToOrg = true }).ToUrl("/api/rooms");
            s.StatusCodeShouldBe(201);
        });
        var roomId = JsonDocument.Parse(await createResp.ReadAsTextAsync()).RootElement.GetProperty("roomId").GetGuid();

        await using (var q = f.Query())
        {
            var room = (await q.LoadAsync<Room>(roomId)).ShouldNotBeNull();
            room.OpenToOrg.ShouldBeTrue();
            room.People.ShouldContain(w.Admin);
            room.People.ShouldContain(w.MemberA);
            room.People.ShouldContain(w.MemberB);
            room.People.ShouldContain(w.Guest);
        }

        // Adding a new person to the org auto-joins all OpenToOrg rooms.
        var addResp = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Post.Json(new { displayName = "New Hire", role = OrgRole.Member }).ToUrl("/api/people");
            s.StatusCodeShouldBe(201);
        });
        var newPersonId = JsonDocument.Parse(await addResp.ReadAsTextAsync()).RootElement.GetProperty("personId").GetGuid();

        await using (var q = f.Query())
        {
            var room = (await q.LoadAsync<Room>(roomId)).ShouldNotBeNull();
            room.People.ShouldContain(newPersonId);
        }

        // While OpenToOrg is true, individual Leave and SetRoomPeople are refused (409).
        await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Post.Url($"/api/rooms/{roomId}/leave"); s.StatusCodeShouldBe(409); });
        await f.Host.Scenario(s => { s.AsPerson(w.Admin); s.Put.Json(new[] { w.Admin }).ToUrl($"/api/rooms/{roomId}/people"); s.StatusCodeShouldBe(409); });

        // Non-owner member cannot toggle OpenToOrg (403); owner can switch it back to invite-only, enabling Leave.
        await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Put.Json(new { openToOrg = false }).ToUrl($"/api/rooms/{roomId}/open-to-org"); s.StatusCodeShouldBe(403); });
        await f.Host.Scenario(s => { s.AsPerson(w.Admin); s.Put.Json(new { openToOrg = false }).ToUrl($"/api/rooms/{roomId}/open-to-org"); s.StatusCodeShouldBe(204); });
        await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Post.Url($"/api/rooms/{roomId}/leave"); s.StatusCodeShouldBe(204); });
    }

    [Fact]
    public async Task private_to_shared_preview_before_share_creates_excerpt_without_leaking_source_thread()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var privThread = await f.StartThreadAsync(w.MemberA, w.PrivateA, "Private brainstorming");
        f.Model.Script(new FakeStep("Agent distilled answer."));
        f.Model.Reply = _ => "Agent distilled answer.";
        await f.PostAndWaitAsync(w.MemberA, privThread, "Secret draft question");

        var events = await f.ThreadEventsAsync(privThread);
        var agentMsg = events.OfType<MessagePosted>().Single(m => m.AuthorKind == AuthorKind.Agent);

        // Outsider cannot preview MemberA's private thread.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberB);
            s.Post.Json(new { }).ToUrl($"/api/threads/{privThread}/share/preview");
            s.StatusCodeShouldBe(404);
        });

        // Preview as MemberA builds editable excerpt + target rooms list.
        var previewResp = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Post.Json(new { messageIds = new[] { agentMsg.MessageId } }).ToUrl($"/api/threads/{privThread}/share/preview");
            s.StatusCodeShouldBe(200);
        });
        var preview = JsonDocument.Parse(await previewResp.ReadAsTextAsync()).RootElement;
        preview.GetProperty("suggestedTitle").GetString().ShouldBe("Excerpt: Private brainstorming");
        var previewExcerpt = preview.GetProperty("excerpt").GetString().ShouldNotBeNull();
        previewExcerpt.ShouldContain("Agent distilled answer.");
        previewExcerpt.ShouldNotContain("Secret draft question");
        var targets = preview.GetProperty("targetRooms").EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToList();
        targets.ShouldContain(w.Shared);

        // Sharing into an unowned/unjoined room (Admin creates private-ish shared room without MemberA) is refused (404).
        var adminOnlyRoomResp = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Post.Json(new { name = "Exec", people = Array.Empty<Guid>(), agents = new[] { SkillWorld.Agent } }).ToUrl("/api/rooms");
            s.StatusCodeShouldBe(201);
        });
        var adminOnlyRoom = JsonDocument.Parse(await adminOnlyRoomResp.ReadAsTextAsync()).RootElement.GetProperty("roomId").GetGuid();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Post.Json(new { targetRoomId = adminOnlyRoom, title = "X", excerpt = "Edited excerpt" }).ToUrl($"/api/threads/{privThread}/share");
            s.StatusCodeShouldBe(404);
        });

        // Share edited excerpt to shared room -> creates thread readable by MemberB without exposing private prompt.
        var shareResp = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Post.Json(new { targetRoomId = w.Shared, title = "Launch Plan Excerpt", excerpt = "**Decision**: Ship Friday." }).ToUrl($"/api/threads/{privThread}/share");
            s.StatusCodeShouldBe(201);
        });
        var shared = JsonDocument.Parse(await shareResp.ReadAsTextAsync()).RootElement;
        var sharedThreadId = shared.GetProperty("threadId").GetGuid();

        // Empty/missing targetRoomId on share returns 400 (not 500/NullReferenceException).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Post.Json(new { }).ToUrl($"/api/threads/{privThread}/share");
            s.StatusCodeShouldBe(400);
        });

        // Shared-room threads cannot be previewed for sharing via private-to-shared endpoint (400).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Post.Json(new { }).ToUrl($"/api/threads/{sharedThreadId}/share/preview");
            s.StatusCodeShouldBe(400);
        });

        var readResp = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberB);
            s.Get.Url($"/api/threads/{sharedThreadId}/messages");
            s.StatusCodeShouldBe(200);
        });
        var sharedMessages = JsonDocument.Parse(await readResp.ReadAsTextAsync()).RootElement;
        sharedMessages.GetArrayLength().ShouldBe(1);
        sharedMessages[0].GetProperty("text").GetString().ShouldBe("**Decision**: Ship Friday.");
    }
}
