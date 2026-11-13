using System.Text.Json;
using Marten;
using Meshstead.Addressing;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Turns;
using Meshstead.Web.Admin;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// Archiving makes a shared room quiet and changes nothing about who reads it: no post, no new chat, no turn that starts or
/// carries on, no card left waiting, and the workspace container stopped at once. Restoring brings it back as it was.
/// </summary>
[Collection("meshstead")]
public class RoomArchiveTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();

    public ValueTask DisposeAsync()
    {
        // Nothing a test held is left running into the next one.
        f.Tools.ReleaseHeld();
        return ValueTask.CompletedTask;
    }

    private const string RoomName = "Room display name";

    private sealed record Org(Guid Admin, Guid Owner, Guid Member, Guid Guest, Guid Outsider);

    private static readonly string[] AgentTools = ["held_tool", "danger_tool", "terminal"];

    /// <summary>An admin, the owner, a member, a guest and an outsider (in the org, in no room); one agent with the test tools.</summary>
    private async Task<Org> OrgAsync()
    {
        var admin = (await f.SetupOrgAsync("Admin display name", "Org display name")).PersonId;
        var owner = (await f.AddPersonAsync(admin, "Owner display name")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member display name")).PersonId;
        var guest = (await f.AddPersonAsync(admin, "Guest display name", OrgRole.Guest)).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider display name")).PersonId;
        await f.CreateAgentAsync(admin, provider: "fake", tools: AgentTools);
        return new Org(admin, owner, member, guest, outsider);
    }

    /// <summary>The owner's room of the owner and the member (and the guest, when asked), with one chat started by the owner.</summary>
    private async Task<(Guid Room, Guid Thread)> RoomAsync(Org org, bool withGuest = false)
    {
        var room = await f.CreateSharedRoomAsync(org.Owner, RoomName, withGuest ? [org.Member, org.Guest] : [org.Member], ["jules"]);
        return (room, await f.StartThreadAsync(org.Owner, room));
    }

    private async Task<(int Status, string Body)> SendAsync(Guid caller, Action<Alba.Scenario> request)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(caller);
            request(s);
            s.IgnoreStatusCode();
        });
        return (r.Context.Response.StatusCode, await r.ReadAsTextAsync());
    }

    private static string? TitleOf(string body)
    {
        if (!body.StartsWith('{')) return null;
        using var json = JsonDocument.Parse(body);
        return json.RootElement.TryGetProperty("title", out var t) ? t.GetString() : null;
    }

    private async Task<int> ArchiveAsync(Guid caller, Guid room) => (await SendAsync(caller, s => s.Post.Url($"/api/rooms/{room}/archive"))).Status;
    private async Task<int> RestoreAsync(Guid caller, Guid room) => (await SendAsync(caller, s => s.Post.Url($"/api/rooms/{room}/restore"))).Status;

    private Task<(int Status, string Body)> PostAsync(Guid caller, Guid thread, string text) =>
        SendAsync(caller, s => s.Post.Json(new { text }).ToUrl($"/api/threads/{thread}/messages"));

    private Task<(int Status, string Body)> GetAsync(Guid caller, string url) => SendAsync(caller, s => s.Get.Url(url));

    /// <summary>Archives or restores as <paramref name="caller"/> and waits until everything it sent has been handled.</summary>
    private async Task<ITrackedSession> TrackedAsync(Guid caller, Guid room, string verb) =>
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s => { s.AsPerson(caller); s.Post.Url($"/api/rooms/{room}/{verb}"); s.StatusCodeShouldBe(204); })));

    private async Task<Room> LoadRoomAsync(Guid id)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<Room>(id))!;
    }

    private async Task<List<RoomNotice>> NoticesAsync(Guid room)
    {
        await using var q = f.Query();
        return [.. await q.Query<RoomNotice>().Where(n => n.RoomId == room).ToListAsync()];
    }

    private async Task<List<RoomAudit>> AuditAsync(Guid room)
    {
        await using var q = f.Query();
        return [.. await q.Query<RoomAudit>().Where(a => a.RoomId == room).ToListAsync()];
    }

    private async Task<TurnRecord> RecordAsync(Guid turn)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
    }

    private static async Task EventuallyAsync(Func<Task<bool>> done, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!await done())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"Timed out waiting for {what}.");
            await Task.Delay(25);
        }
    }

    private async Task<IReadOnlyList<object>> EventsWhenAsync(Guid thread, Func<IReadOnlyList<object>, bool> done, string what)
    {
        IReadOnlyList<object> events = [];
        await EventuallyAsync(async () => done(events = await f.ThreadEventsAsync(thread)), what);
        return events;
    }

    private void ScriptOneCall(string tool) => f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", tool, "{}")]));

    [Fact]
    public async Task only_the_owner_or_an_admin_archives_and_restores()
    {
        var org = await OrgAsync();
        var (room, _) = await RoomAsync(org);

        // A member is told no, and nothing changes; someone outside the room is told there is no such room.
        (await ArchiveAsync(org.Member, room)).ShouldBe(403);
        (await ArchiveAsync(org.Outsider, room)).ShouldBe(404);
        (await LoadRoomAsync(room)).Archived.ShouldBeFalse();
        (await NoticesAsync(room)).ShouldBeEmpty();

        // The owner archives; a member may not restore; an admin who is not in the room does.
        (await ArchiveAsync(org.Owner, room)).ShouldBe(204);
        var archived = await LoadRoomAsync(room);
        archived.Archived.ShouldBeTrue();
        archived.ArchivedBy.ShouldBe(org.Owner);
        archived.ArchivedAt.ShouldNotBeNull();
        (await RestoreAsync(org.Member, room)).ShouldBe(403);
        (await RestoreAsync(org.Outsider, room)).ShouldBe(404);
        (await LoadRoomAsync(room)).Archived.ShouldBeTrue();
        (await RestoreAsync(org.Admin, room)).ShouldBe(204);
        var restored = await LoadRoomAsync(room);
        (restored.ArchivedAt, restored.ArchivedBy).ShouldBe((null, null));

        // An admin archives too, and an archive of an archived room (or a restore of one that is not) is a 204 that changes nothing.
        (await ArchiveAsync(org.Admin, room)).ShouldBe(204);
        f.Clock.Advance(TimeSpan.FromMinutes(5));
        var firstAt = (await LoadRoomAsync(room)).ArchivedAt;
        (await ArchiveAsync(org.Owner, room)).ShouldBe(204);
        var again = await LoadRoomAsync(room);
        (again.ArchivedAt, again.ArchivedBy).ShouldBe((firstAt, org.Admin));
        (await RestoreAsync(org.Owner, room)).ShouldBe(204);
        (await RestoreAsync(org.Owner, room)).ShouldBe(204);
        (await AuditAsync(room)).Select(a => a.Kind).Where(k => k is RoomEventKind.Archived or RoomEventKind.Restored)
            .ShouldBe([RoomEventKind.Archived, RoomEventKind.Restored, RoomEventKind.Archived, RoomEventKind.Restored], ignoreOrder: true);

        // A private room is nobody's to archive.
        var mine = await f.PrivateRoomAsync(org.Owner);
        (await ArchiveAsync(org.Owner, mine)).ShouldBe(404);
        (await ArchiveAsync(org.Admin, mine)).ShouldBe(404);
        (await LoadRoomAsync(mine)).Archived.ShouldBeFalse();
    }

    [Fact]
    public async Task an_archived_room_accepts_no_post_and_runs_no_turn()
    {
        var org = await OrgAsync();
        var (room, thread) = await RoomAsync(org);
        await f.PostAndWaitAsync(org.Owner, thread, "@jules hi"); // jules is listening now
        var engagement = f.Host.Services.GetRequiredService<EngagementSettings>();
        engagement.Debounce = TimeSpan.FromHours(1);
        var asked = await f.PostTrackedAsync(org.Member, thread, "how about 4?");
        var delayed = asked.Scheduled.Envelopes().Select(e => e.Message).OfType<RunTurn>().ShouldHaveSingleItem();
        delayed.Mode.ShouldBe(TurnMode.Optional);
        var calls = f.Model.Calls.Count;
        var started = (await f.ThreadEventsAsync(thread)).OfType<TurnStarted>().Count();

        (await ArchiveAsync(org.Owner, room)).ShouldBe(204);

        var refused = await PostAsync(org.Member, thread, "anyone there?");
        refused.Status.ShouldBe(409);
        TitleOf(refused.Body).ShouldBe("This room is archived");
        var chat = await SendAsync(org.Owner, s => s.Post.Json(new { title = "Another" }).ToUrl($"/api/rooms/{room}/threads"));
        chat.Status.ShouldBe(409);
        TitleOf(chat.Body).ShouldBe("This room is archived");
        var events = await f.ThreadEventsAsync(thread);
        events.OfType<MessagePosted>().Select(m => m.Text).ShouldNotContain("anyone there?");

        // The turn that was waiting out its debounce arrives now, and does not start.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(delayed);
        (await f.ThreadEventsAsync(thread)).OfType<TurnStarted>().Count().ShouldBe(started);
        f.Model.Calls.Count.ShouldBe(calls);

        // Control: restored, the post is accepted, and the turn runs and answers.
        (await RestoreAsync(org.Owner, room)).ShouldBe(204);
        engagement.Debounce = TimeSpan.Zero;
        f.Model.Script(new FakeStep("welcome back"));
        (await f.PostTrackedAsync(org.Member, thread, "@jules are you there?")).ShouldNotBeNull();
        (await f.ThreadEventsAsync(thread)).OfType<TurnStarted>().Count().ShouldBe(started + 1);
        (await f.AgentMessagesAsync(thread)).Last().Text.ShouldBe("welcome back");
        (await SendAsync(org.Owner, s => s.Post.Json(new { title = "Another" }).ToUrl($"/api/rooms/{room}/threads"))).Status.ShouldBe(201);
    }

    [Fact]
    public async Task archiving_cancels_waiting_cards_and_lets_a_running_step_finish()
    {
        var org = await OrgAsync();
        var (room, thread) = await RoomAsync(org);

        // The owner's turn parks on a card; the member's turn then holds the thread, mid-tool.
        ScriptOneCall("danger_tool");
        f.Model.Reply = _ => "all done";
        await f.PostAndWaitAsync(org.Owner, thread, "@jules please do it");
        var asked = (await f.ThreadEventsAsync(thread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        ScriptOneCall("held_tool");
        (await PostAsync(org.Member, thread, "@jules and wait")).Status.ShouldBe(202);
        await f.Tools.Held.Gate.WaitForStartsAsync(1);
        var running = (await f.ThreadEventsAsync(thread)).OfType<TurnStepDecided>().Single(d => d.Calls.Any(c => c.Tool == "held_tool")).TurnId;

        (await ArchiveAsync(org.Owner, room)).ShouldBe(204);

        // The card is declined for the room, nobody's click, and the call never ran. The turn it parked waits in line behind the
        // running one, as any turn does that has its answer and finds the thread held.
        var events = await EventsWhenAsync(thread, e => e.OfType<ApprovalDecided>().Any(), "the card to be declined");
        var decided = events.OfType<ApprovalDecided>().ShouldHaveSingleItem();
        (decided.TurnId, decided.CallId, decided.Granted, decided.By, decided.Reason).ShouldBe((asked.TurnId, "c1", false, null, "room-archived"));
        f.Tools.Danger.Runs.ShouldBe(0);
        (await f.ThreadEventsAsync(thread)).OfType<TurnFailed>().ShouldBeEmpty();

        // The running turn is untouched until its tool answers: then its result is kept and the turn ends instead of going on,
        // and the thread is handed to the first, which ends the same way.
        (await RecordAsync(running)).Status.ShouldBe(TurnStatus.Started);
        events.OfType<ToolCallCompleted>().Where(c => c.TurnId == running).ShouldBeEmpty();
        f.Tools.Held.Gate.Release();
        events = await EventsWhenAsync(thread, e => e.OfType<TurnFailed>().Count() == 2, "both turns to end");
        events.OfType<ToolCallCompleted>().Single(c => c.TurnId == running).Content.ShouldContain("held done");
        events.OfType<TurnFailed>().ShouldBe([new TurnFailed(running, "room-archived"), new TurnFailed(asked.TurnId, "room-archived")]);
        (await RecordAsync(asked.TurnId)).Status.ShouldBe(TurnStatus.Failed);
        events.OfType<TurnStepDecided>().Count().ShouldBe(2); // one step each, and no step after the archive
        (await f.AgentMessagesAsync(thread)).ShouldBeEmpty();
    }

    [Fact]
    public async Task archiving_skips_the_turns_waiting_for_the_thread()
    {
        var org = await OrgAsync();
        var (room, thread) = await RoomAsync(org);
        ScriptOneCall("held_tool");
        (await PostAsync(org.Owner, thread, "@jules hold on")).Status.ShouldBe(202);
        await f.Tools.Held.Gate.WaitForStartsAsync(1);
        var running = (await f.ThreadEventsAsync(thread)).OfType<TurnStepDecided>().Single().TurnId;
        (await PostAsync(org.Member, thread, "@jules me too")).Status.ShouldBe(202);
        var waiting = (await EventsWhenAsync(thread, e => e.OfType<TurnWaiting>().Any(), "the second turn to wait")).OfType<TurnWaiting>().Single();
        waiting.Resume.ShouldBeFalse();

        (await ArchiveAsync(org.Owner, room)).ShouldBe(204);

        // Skipped for the room while the first still holds the thread, so it is never handed it.
        var events = await EventsWhenAsync(thread, e => e.OfType<TurnSkipped>().Any(), "the waiting turn to be skipped");
        events.OfType<TurnSkipped>().ShouldHaveSingleItem().TurnId.ShouldBe(waiting.TurnId);
        events.OfType<TurnSkipped>().Single().Reason.ShouldBe("room-archived");
        (await RecordAsync(running)).Status.ShouldBe(TurnStatus.Started);
        f.Tools.Held.Gate.Release();
        events = await EventsWhenAsync(thread, e => e.OfType<TurnFailed>().Any(), "the running turn to end");
        events.OfType<TurnFailed>().ShouldHaveSingleItem().ShouldBe(new TurnFailed(running, "room-archived"));
        events.OfType<TurnStarted>().ShouldHaveSingleItem().TurnId.ShouldBe(running);
    }

    [Fact]
    public async Task archiving_changes_no_ones_visibility()
    {
        var org = await OrgAsync();
        var (room, thread) = await RoomAsync(org, withGuest: true);
        await f.SeedMessageAsync(thread, org.Owner, "first message");
        await f.SeedMessageAsync(thread, org.Member, "second message");
        var shared = await f.SeedFileAsync(thread, $"room:{room}", guestVisible: true);
        await f.SeedFileAsync(thread, $"room:{room}", SeedFile.Text("members only\n", "members.txt"));
        await f.StartThreadAsync(org.Member, room, "A second chat");

        string[] urls =
        [
            $"/api/rooms/{room}/threads",
            $"/api/threads/{thread}/messages",
            $"/api/threads/{thread}/files",
            $"/api/threads/{thread}/artifacts/{shared}",
        ];
        var readers = new[] { org.Owner, org.Member, org.Guest, org.Outsider };
        var before = new List<(int, string)>();
        foreach (var person in readers)
        foreach (var url in urls)
            before.Add(await GetAsync(person, url));
        // The reads are not empty: the members read all four, the outsider none.
        before.Take(12).ShouldAllBe(r => r.Item1 == 200 && r.Item2.Length > 2);
        before.Skip(12).ShouldAllBe(r => r.Item1 == 404);

        (await ArchiveAsync(org.Owner, room)).ShouldBe(204);

        var after = new List<(int, string)>();
        foreach (var person in readers)
        foreach (var url in urls)
            after.Add(await GetAsync(person, url));
        after.ShouldBe(before);

        // Restoring changes none of it either.
        (await RestoreAsync(org.Owner, room)).ShouldBe(204);
        var restored = new List<(int, string)>();
        foreach (var person in readers)
        foreach (var url in urls)
            restored.Add(await GetAsync(person, url));
        restored.ShouldBe(before);
    }

    private async Task<Guid> OrgIdAsync(Guid person)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<Person>(person))!.OrgId;
    }

    [Fact]
    public async Task people_can_leave_an_archived_room_and_cannot_be_added_to_it()
    {
        var org = await OrgAsync();
        var (room, _) = await RoomAsync(org, withGuest: true);
        (await ArchiveAsync(org.Owner, room)).ShouldBe(204);

        // The guest leaves; the owner removes the member.
        (await SendAsync(org.Guest, s => s.Post.Url($"/api/rooms/{room}/leave"))).Status.ShouldBe(204);
        (await SendAsync(org.Owner, s => s.Put.Json(new[] { org.Owner }).ToUrl($"/api/rooms/{room}/people"))).Status.ShouldBe(204);
        (await LoadRoomAsync(room)).People.ShouldBe([org.Owner]);

        // Adding waits until it is restored.
        var add = await SendAsync(org.Owner, s => s.Put.Json(new[] { org.Owner, org.Outsider }).ToUrl($"/api/rooms/{room}/people"));
        add.Status.ShouldBe(409);
        TitleOf(add.Body).ShouldBe(SetRoomPeopleEndpoint.ArchivedTitle);
        (await LoadRoomAsync(room)).People.ShouldBe([org.Owner]);

        // Control: restored, the same request adds them.
        (await RestoreAsync(org.Owner, room)).ShouldBe(204);
        (await SendAsync(org.Owner, s => s.Put.Json(new[] { org.Owner, org.Outsider }).ToUrl($"/api/rooms/{room}/people"))).Status.ShouldBe(204);
        (await LoadRoomAsync(room)).People.ShouldBe([org.Owner, org.Outsider]);
    }

    [Fact]
    public async Task archiving_stops_the_rooms_container()
    {
        var org = await OrgAsync();
        var (room, thread) = await RoomAsync(org);
        var key = WorkspaceKey.ForRoom(room);

        await TrackedAsync(org.Owner, room, "archive");
        f.Sandbox.Stopped.ShouldBe([key]);
        key.ShouldBe($"r-{room:N}");

        // Quiet: a post is refused and nothing runs in the workspace.
        (await PostAsync(org.Owner, thread, "@jules ls")).Status.ShouldBe(409);
        f.Sandbox.Runs.ShouldBeEmpty();

        // Restoring stops nothing more, and the container starts on demand again, under the same key.
        await TrackedAsync(org.Owner, room, "restore");
        f.Sandbox.Stopped.ShouldBe([key]);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "terminal", """{"command":"ls"}""")]), new FakeStep("done"));
        await f.PostAndWaitAsync(org.Owner, thread, "@jules ls");

        f.Sandbox.Runs.ShouldHaveSingleItem().Workspace.ShouldBe(key);
        (await f.ThreadEventsAsync(thread)).OfType<TurnCompleted>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task archiving_succeeds_when_the_container_cannot_be_stopped()
    {
        var org = await OrgAsync();
        var (room, _) = await RoomAsync(org);
        f.Sandbox.Down = true;

        await TrackedAsync(org.Owner, room, "archive");

        (await LoadRoomAsync(room)).Archived.ShouldBeTrue();
        f.Sandbox.Stopped.ShouldBeEmpty();
        f.Logs.Entries.ShouldContain(e => e.StartsWith("Warning") && e.Contains(WorkspaceKey.ForRoom(room)) && e.Contains("will not be retried"));
        // Control: the sandbox back, restoring and archiving again stops it.
        f.Sandbox.Down = false;
        await TrackedAsync(org.Owner, room, "restore");
        await TrackedAsync(org.Owner, room, "archive");
        f.Sandbox.Stopped.ShouldBe([WorkspaceKey.ForRoom(room)]);
    }

    [Fact]
    public async Task archiving_is_announced_and_audited()
    {
        var org = await OrgAsync();
        var (room, _) = await RoomAsync(org);
        await using var owner = await HubClient.ConnectAsync(f, org.Owner);
        await using var member = await HubClient.ConnectAsync(f, org.Member);
        await using var outsider = await HubClient.ConnectAsync(f, org.Outsider);

        await TrackedAsync(org.Admin, room, "archive");

        var notice = (await NoticesAsync(room)).ShouldHaveSingleItem();
        (notice.Kind, notice.Actor, notice.Subject).ShouldBe((RoomEventKind.Archived, org.Admin, null));
        var audit = (await AuditAsync(room)).Single(a => a.Kind == RoomEventKind.Archived);
        (audit.Actor, audit.OrgId, audit.Subject).ShouldBe((org.Admin, await OrgIdAsync(org.Admin), null));
        foreach (var client in new[] { owner, member })
        {
            var payload = await client.WaitForAsync((n, _) => n == "roomChanged");
            payload.GetProperty("roomId").GetGuid().ShouldBe(room);
            payload.GetRawText().ShouldNotContain(RoomName);
        }
        outsider.Received.Select(r => r.Name).ShouldNotContain("roomChanged");

        await TrackedAsync(org.Owner, room, "restore");
        var restored = (await NoticesAsync(room)).Single(n => n.Kind == RoomEventKind.Restored);
        restored.Actor.ShouldBe(org.Owner);
        (await AuditAsync(room)).ShouldContain(a => a.Kind == RoomEventKind.Restored && a.Actor == org.Owner);
        await owner.WaitForAsync((n, _) => n == "roomChanged");
    }
}
