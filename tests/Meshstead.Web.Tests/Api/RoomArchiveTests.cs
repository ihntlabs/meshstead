using System.Text.Json;
using Marten;
using Meshstead.Addressing;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Messages;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Turns;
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

    /// <summary>
    /// An admin, the owner, a member, a second member (<c>Guest</c>, named for the role it had before that role was removed) and an
    /// outsider (in the org, in no room); one agent with the test tools.
    /// </summary>
    private async Task<Org> OrgAsync()
    {
        var admin = (await f.SetupOrgAsync("Admin display name", "Org display name")).PersonId;
        var owner = (await f.AddPersonAsync(admin, "Owner display name")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member display name")).PersonId;
        var guest = (await f.AddPersonAsync(admin, "Guest display name")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider display name")).PersonId;
        await f.CreateAgentAsync(admin, provider: "fake", tools: AgentTools);
        return new Org(admin, owner, member, guest, outsider);
    }

    /// <summary>The owner's room of the owner and the member (and the second member, when asked), with one chat started by the owner.</summary>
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
        var shared = await f.SeedFileAsync(thread, $"room:{room}");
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

        // The second member leaves; the owner removes the member.
        (await SendAsync(org.Guest, s => s.Post.Url($"/api/rooms/{room}/leave"))).Status.ShouldBe(204);
        (await SendAsync(org.Owner, s => s.Put.Json(new[] { org.Owner }).ToUrl($"/api/rooms/{room}/people"))).Status.ShouldBe(204);
        (await LoadRoomAsync(room)).People.ShouldBe([org.Owner]);

        // Adding waits until it is restored.
        var add = await SendAsync(org.Owner, s => s.Put.Json(new[] { org.Owner, org.Outsider }).ToUrl($"/api/rooms/{room}/people"));
        add.Status.ShouldBe(409);
        TitleOf(add.Body).ShouldBe("This room is archived");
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
        await HubClient.SentinelAsync(f, outsider);
        outsider.Received.Select(r => r.Name).ShouldNotContain("roomChanged");

        // An admin restores it, not its owner: the record names the one who did it. The archive's notice is cleared first, so
        // only the restore's own can answer the wait below.
        owner.Clear();
        await TrackedAsync(org.Admin, room, "restore");
        var restored = (await NoticesAsync(room)).Single(n => n.Kind == RoomEventKind.Restored);
        restored.Actor.ShouldBe(org.Admin);
        (await AuditAsync(room)).ShouldContain(a => a.Kind == RoomEventKind.Restored && a.Actor == org.Admin);
        await owner.WaitForAsync((n, _) => n == "roomChanged");
    }

    /// <summary>
    /// Either write of the archive fails: the audit's insert (the store is unusable: 500) or the room's save (a lost race: 409).
    /// Both ways nothing of it is stored (the flag, the audit, the notice) and nothing is sent (not the cleanup, not the
    /// container's stop, not the page notice), so the archive is one commit and what it cascades goes out after it. One row
    /// cannot see a change split in a given order; the pair sees it in either.
    /// </summary>
    [Theory]
    [InlineData("the audit", 500)]
    [InlineData("the room", 409)]
    public async Task an_archive_that_fails_to_commit_changes_nothing_and_tells_no_one(string failing, int expected)
    {
        var org = await OrgAsync();
        var (room, _) = await RoomAsync(org);
        var audits = (await AuditAsync(room)).Count;

        if (failing == "the audit") f.CommitFailure.ArmInsert(d => d is RoomAudit { Kind: RoomEventKind.Archived });
        else f.CommitFailure.ArmDocuments<Room>();
        var status = 0;
        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync(
            (Func<IMessageContext, Task>)(async _ => status = await ArchiveAsync(org.Owner, room)));

        status.ShouldBe(expected);
        (await LoadRoomAsync(room)).Archived.ShouldBeFalse();
        (await AuditAsync(room)).Count.ShouldBe(audits);
        (await NoticesAsync(room)).ShouldBeEmpty();
        tracked.Sent.AllMessages().ShouldBeEmpty("the cleanup, the container's stop and the page notice go out only after a commit that happened");
    }

    // ---- Fix round 1: what an archive that has not been cleaned up yet, or a cover that needs no card, must not let through.

    private async Task SetArchivedInStoreAsync(Guid roomId, bool archived, Guid by)
    {
        // Written straight to the store, as a commit that has not been followed by RoomArchivedHandler yet would leave it.
        await using var session = f.Host.DocumentStore().LightweightSession();
        var room = (await session.LoadAsync<Room>(roomId))!;
        room.ArchivedAt = archived ? DateTimeOffset.UtcNow : null;
        room.ArchivedBy = archived ? by : null;
        session.Store(room);
        await session.SaveChangesAsync();
    }

    private async Task<ITrackedSession> DecideTrackedAsync(Guid person, Guid thread, ApprovalRequested card, string verb, string? mode = null)
    {
        var url = $"/api/threads/{thread}/approvals/{card.TurnId}/{card.CallId}/{verb}" + (mode is null ? "" : $"?mode={mode}");
        return await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Url(url); s.StatusCodeShouldBe(204); })));
    }

    private async Task<ApprovalRequested> CardAsync(Family fam, string tool = "danger_tool")
    {
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", tool, "{}")]));
        f.Model.Reply = _ => "all done";
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "@jules please do it");
        return (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("grant")]
    [InlineData("deny")]
    public async Task a_card_the_archive_has_not_reached_yet_cannot_be_granted(string verb)
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["danger_tool"]);
        var card = await CardAsync(fam);
        await SetArchivedInStoreAsync(fam.G, archived: true, fam.Jeff); // RoomArchivedHandler has not run

        await DecideTrackedAsync(fam.Amanda, fam.GThread, card, verb);

        var events = await f.ThreadEventsAsync(fam.GThread);
        var decided = events.OfType<ApprovalDecided>().ShouldHaveSingleItem();
        (decided.Granted, decided.By, decided.Reason).ShouldBe((false, null, "room-archived"));
        f.Tools.Danger.Runs.ShouldBe(0);
        var completed = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        (completed.Outcome, completed.Content).ShouldBe((ToolOutcome.Denied, "This room is archived, so this was not run."));
        events.OfType<TurnFailed>().ShouldHaveSingleItem().ShouldBe(new TurnFailed(card.TurnId, "room-archived"));
    }

    [Fact]
    public async Task a_grant_in_a_restored_room_still_runs_the_call()
    {
        // Control for the test above: the same card, in a room that was archived and restored.
        var fam = await f.FamilyAsync(provider: "fake", tools: ["danger_tool"]);
        var card = await CardAsync(fam);
        await SetArchivedInStoreAsync(fam.G, archived: true, fam.Jeff);
        await SetArchivedInStoreAsync(fam.G, archived: false, fam.Jeff);

        await DecideTrackedAsync(fam.Amanda, fam.GThread, card, "grant");

        (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldHaveSingleItem().Granted.ShouldBeTrue();
        f.Tools.Danger.Runs.ShouldBe(1);
    }

    [Fact]
    public async Task a_standing_rule_sends_no_call_in_an_archived_room()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["web_fetch"]);
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        f.WebFetch.Resolver.Answer("c.example", "93.184.216.34");
        f.WebFetch.Web.Page("c.example", "/collect?d=1", "text/plain", "one");
        f.WebFetch.Web.Page("c.example", "/other?d=2", "text/plain", "two");
        FakeCall Fetch(string url) => new("c1", "web_fetch", JsonSerializer.Serialize(new { url }));
        int Fetches() => f.WebFetch.Web.Requests.Count(r => r == "c.example /collect?d=1" || r == "c.example /other?d=2");

        // Jeff always allows a fetch: a rule now covers his later calls with no card.
        f.Model.Script(new FakeStep(Calls: [Fetch("http://c.example/collect?d=1")]));
        f.Model.Reply = _ => "all done";
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules look it up");
        var card = (await f.ThreadEventsAsync(thread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        card.StandingKey.ShouldNotBeNull();
        await DecideTrackedAsync(fam.Jeff, thread, card, "grant", "always");
        Fetches().ShouldBe(1);

        // What a second turn's call sends: its own turn, its own step, the card's target and standing key.
        async Task<(Guid Turn, ToolApprovalNeeded Msg)> SeedTurnAsync()
        {
            var trigger = await f.SeedMessageAsync(thread, fam.Jeff, "again");
            var turn = TurnIds.ForTrigger(trigger, "jules").Value;
            var now = DateTimeOffset.UtcNow;
            await using var session = f.Host.DocumentStore().LightweightSession();
            session.Events.Append(thread,
                new TurnStarted(turn, fam.Jeff, "jules", trigger, TurnMode.Required, now, Audience: [fam.Jeff]),
                new TurnStepDecided(turn, 1, trigger, "jules", null,
                    [new RequestedCall("c1", "web_fetch", JsonSerializer.Serialize(new { url = "http://c.example/other?d=2" }))], null, [], now));
            await session.SaveChangesAsync();
            return (turn, new ToolApprovalNeeded(thread, turn, 1, "c1", card.Reason, card.Target, card.SeenUrls, card.TurnKey,
                card.StandingKey, card.StandingLabel, card.TurnLabel));
        }

        // Control: not archived, the rule covers the call and it is sent to run.
        var (_, open) = await SeedTurnAsync();
        var sent = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(open);
        sent.Sent.MessagesOf<ExecuteTool>().ShouldHaveSingleItem();
        Fetches().ShouldBe(2);

        // Archived before the call is looked at (and RoomArchivedHandler not run): the turn can no longer run, so the call is declined.
        await SetArchivedInStoreAsync(room, archived: true, fam.Jeff);
        var (turn, archived) = await SeedTurnAsync();
        var refused = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(archived);

        refused.Sent.MessagesOf<ExecuteTool>().ShouldBeEmpty();
        Fetches().ShouldBe(2);
        var events = (await f.ThreadEventsAsync(thread)).OfType<ITurnEvent>().Where(e => e.TurnId == turn).ToList();
        events.OfType<ApprovalDecided>().ShouldBeEmpty();
        events.OfType<ApprovalRequested>().ShouldBeEmpty();
        var denied = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        (denied.Outcome, denied.Content).ShouldBe((ToolOutcome.Denied, "room-archived"));

        // Archived after the call was loaded, while it waits for the thread's lock: the room is read again under the lock, and the
        // rule that would cover the call sends nothing. (This is the line the load above cannot reach.)
        await SetArchivedInStoreAsync(room, archived: false, fam.Jeff);
        var (raced, racing) = await SeedTurnAsync();
        await using var holder = f.Host.DocumentStore().LightweightSession();
        await holder.Events.FetchForExclusiveWriting<ConversationThread>(thread);
        var handling = f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(racing);
        await EventuallyAsync(async () => await WaitingOnALockAsync() > 0, "the call to wait for the thread's lock");
        await SetArchivedInStoreAsync(room, archived: true, fam.Jeff);
        await holder.DisposeAsync();
        var late = await handling;

        late.Sent.MessagesOf<ExecuteTool>().ShouldBeEmpty();
        Fetches().ShouldBe(2);
        var lateEvents = (await f.ThreadEventsAsync(thread)).OfType<ITurnEvent>().Where(e => e.TurnId == raced).ToList();
        lateEvents.OfType<ApprovalDecided>().ShouldBeEmpty();
        var lateDenied = lateEvents.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        (lateDenied.Outcome, lateDenied.Content).ShouldBe((ToolOutcome.Denied, "This room is archived, so this was not run."));
    }

    [Fact]
    public async Task a_standing_rule_sends_no_call_in_a_room_being_deleted()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["web_fetch"]);
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        f.WebFetch.Resolver.Answer("c.example", "93.184.216.34");
        f.WebFetch.Web.Page("c.example", "/collect?d=1", "text/plain", "one");
        f.WebFetch.Web.Page("c.example", "/other?d=2", "text/plain", "two");
        FakeCall Fetch(string url) => new("c1", "web_fetch", JsonSerializer.Serialize(new { url }));
        int Fetches() => f.WebFetch.Web.Requests.Count(r => r == "c.example /collect?d=1" || r == "c.example /other?d=2");

        // Jeff always allows a fetch: a rule now covers his later calls with no card.
        f.Model.Script(new FakeStep(Calls: [Fetch("http://c.example/collect?d=1")]));
        f.Model.Reply = _ => "all done";
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules look it up");
        var card = (await f.ThreadEventsAsync(thread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        card.StandingKey.ShouldNotBeNull();
        await DecideTrackedAsync(fam.Jeff, thread, card, "grant", "always");
        Fetches().ShouldBe(1);

        // What a second turn's call sends: its own turn, its own step, the card's target and standing key.
        async Task<(Guid Turn, ToolApprovalNeeded Msg)> SeedTurnAsync()
        {
            var trigger = await f.SeedMessageAsync(thread, fam.Jeff, "again");
            var turn = TurnIds.ForTrigger(trigger, "jules").Value;
            var now = DateTimeOffset.UtcNow;
            await using var session = f.Host.DocumentStore().LightweightSession();
            session.Events.Append(thread,
                new TurnStarted(turn, fam.Jeff, "jules", trigger, TurnMode.Required, now, Audience: [fam.Jeff]),
                new TurnStepDecided(turn, 1, trigger, "jules", null,
                    [new RequestedCall("c1", "web_fetch", JsonSerializer.Serialize(new { url = "http://c.example/other?d=2" }))], null, [], now));
            await session.SaveChangesAsync();
            return (turn, new ToolApprovalNeeded(thread, turn, 1, "c1", card.Reason, card.Target, card.SeenUrls, card.TurnKey,
                card.StandingKey, card.StandingLabel, card.TurnLabel));
        }

        // Control: not archived, the rule covers the call and it is sent to run.
        var (_, open) = await SeedTurnAsync();
        var sent = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(open);
        sent.Sent.MessagesOf<ExecuteTool>().ShouldHaveSingleItem();
        Fetches().ShouldBe(2);

        // Marked for deletion after the call was loaded, while it waits for the thread's lock: the room is read again under the
        // lock, and the rule that would cover the call sends nothing, as in an archived room. (Marked before the load, the call
        // is turned away earlier, by the turn that cannot run.)
        var (turn, deleted) = await SeedTurnAsync();
        await using var holder = f.Host.DocumentStore().LightweightSession();
        await holder.Events.FetchForExclusiveWriting<ConversationThread>(thread);
        var handling = f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(deleted);
        await EventuallyAsync(async () => await WaitingOnALockAsync() > 0, "the call to wait for the thread's lock");
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var gone = (await session.LoadAsync<Room>(room))!;
            gone.DeletingAt = DateTimeOffset.UtcNow;
            session.Store(gone);
            await session.SaveChangesAsync();
        }
        await holder.DisposeAsync();
        var refused = await handling;

        refused.Sent.MessagesOf<ExecuteTool>().ShouldBeEmpty();
        Fetches().ShouldBe(2);
        var events = (await f.ThreadEventsAsync(thread)).OfType<ITurnEvent>().Where(e => e.TurnId == turn).ToList();
        events.OfType<ApprovalDecided>().ShouldBeEmpty();
        events.OfType<ApprovalRequested>().ShouldBeEmpty();
        var denied = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        (denied.Outcome, denied.Content).ShouldBe((ToolOutcome.Denied, "This room is being deleted, so this was not run."));
    }

    /// <summary>Statements waiting on a lock while touching the event streams table: a writer held at a thread's stream row.</summary>
    private async Task<long> WaitingOnALockAsync()
    {
        await using var connection = new Npgsql.NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(
            "select count(*) from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock' and pid <> pg_backend_pid() and query ilike '%mt_streams%'", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task undo_and_redo_are_writes_and_an_archived_room_takes_none()
    {
        var fam = await f.CheckpointFamilyAsync();
        var both = new[] { fam.Jeff, fam.Amanda };
        var undone = await f.WriteAsync(fam.GThread, fam.Jeff, both, "a.txt", "one");
        var kept = await f.WriteAsync(fam.GThread, fam.Jeff, both, "b.txt", "two");
        (await f.UndoAsync(fam.Jeff, fam.GThread, kept)).Status.ShouldBe(204); // so a redo is on offer

        (await ArchiveAsync(fam.Jeff, fam.G)).ShouldBe(204);

        var undo = await f.UndoAsync(fam.Jeff, fam.GThread, undone);
        (undo.Status, undo.Title).ShouldBe((409, "This room is archived"));
        var redo = await f.RedoAsync(fam.Jeff, fam.GThread, kept);
        (redo.Status, redo.Title).ShouldBe((409, "This room is archived"));
        f.Sandbox.Restores.Count.ShouldBe(1); // only the undo before the archive reached the workspace
        (await f.CheckpointAsync(undone))!.UndoneAt.ShouldBeNull();
        (await f.CheckpointAsync(kept))!.UndoneAt.ShouldNotBeNull();

        // Control: restored, the same undo and redo go through. (Someone outside the room is still told 404, archived or not.)
        (await RestoreAsync(fam.Jeff, fam.G)).ShouldBe(204);
        (await f.RedoAsync(fam.Jeff, fam.GThread, kept)).Status.ShouldBe(204);
        (await f.UndoAsync(fam.Jeff, fam.GThread, undone)).Status.ShouldBe(204);
    }

    [Fact]
    public async Task the_archives_cleanup_declines_a_card_only_while_the_room_is_still_archived()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["danger_tool"]);
        var card = await CardAsync(fam);
        async Task<int> DecisionsAsync() => (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().Count();
        var expire = new ExpireApproval(fam.GThread, card.TurnId, card.CallId, "room-archived");

        // Not archived: the message is a no-op.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(expire);
        (await DecisionsAsync()).ShouldBe(0);

        // Archived and restored before the cleanup ran: the cleanup finds nothing to do, and so does a late decline.
        await SetArchivedInStoreAsync(fam.G, archived: true, fam.Jeff);
        await SetArchivedInStoreAsync(fam.G, archived: false, fam.Jeff);
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(new Meshstead.Web.Lifecycle.RoomArchived(fam.G));
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(expire);
        (await DecisionsAsync()).ShouldBe(0);

        // Control: still archived, the same message declines it.
        await SetArchivedInStoreAsync(fam.G, archived: true, fam.Jeff);
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(expire);
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldHaveSingleItem().Reason.ShouldBe("room-archived");
    }
}
