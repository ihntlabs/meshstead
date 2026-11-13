using System.Net;
using System.Text.Json;
using Marten;
using Microsoft.AspNetCore.SignalR;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// Who may change a shared room (its owner, or any admin, member or not), who may leave it, handing it on, and the
/// notices and audit records that say so. Managing a room never reads it.
/// </summary>
[Collection("meshstead")]
public class RoomManageTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string OrgName = "Org display name";
    private const string AdminName = "Admin display name";
    private const string OwnerName = "Owner display name";
    private const string MemberName = "Member display name";
    private const string GuestName = "Guest display name";
    private const string OutsiderName = "Outsider display name";
    private const string RoomName = "Room display name";

    private sealed record Org(Guid Admin, Guid Owner, Guid Member, Guid Guest, Guid Outsider);

    /// <summary>An admin, and the owner, a member, a guest and an outsider (a member of the org who is in no room).</summary>
    private async Task<Org> OrgAsync()
    {
        var admin = (await f.SetupOrgAsync(AdminName, OrgName)).PersonId;
        var owner = (await f.AddPersonAsync(admin, OwnerName)).PersonId;
        var member = (await f.AddPersonAsync(admin, MemberName)).PersonId;
        var guest = (await f.AddPersonAsync(admin, GuestName, OrgRole.Guest)).PersonId;
        var outsider = (await f.AddPersonAsync(admin, OutsiderName)).PersonId;
        await f.CreateAgentAsync(admin);
        return new Org(admin, owner, member, guest, outsider);
    }

    private async Task<HttpStatusCode> CreateAsync(Guid caller, string name, params Guid[] people)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(caller);
            s.Post.Json(new { name, people, agents = new[] { "jules" } }).ToUrl("/api/rooms");
            s.IgnoreStatusCode();
        });
        return (HttpStatusCode)r.Context.Response.StatusCode;
    }

    private async Task<(int Status, string? Title)> SendAsync(Guid caller, Action<Alba.Scenario> request)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(caller);
            request(s);
            s.IgnoreStatusCode();
        });
        var status = r.Context.Response.StatusCode;
        var text = await r.ReadAsTextAsync();
        string? title = null;
        if (text.StartsWith('{'))
        {
            using var json = JsonDocument.Parse(text);
            if (json.RootElement.TryGetProperty("title", out var t)) title = t.GetString();
        }
        return (status, title);
    }

    private Task<(int Status, string? Title)> PutPeopleAsync(Guid caller, Guid room, params Guid[] people) =>
        SendAsync(caller, s => s.Put.Json(people).ToUrl($"/api/rooms/{room}/people"));

    private Task<(int Status, string? Title)> TransferAsync(Guid caller, Guid room, Guid to) =>
        SendAsync(caller, s => s.Put.Json(new { personId = to }).ToUrl($"/api/rooms/{room}/owner"));

    private Task<(int Status, string? Title)> LeaveAsync(Guid caller, Guid room) =>
        SendAsync(caller, s => s.Post.Url($"/api/rooms/{room}/leave"));

    private Task<(int Status, string? Title)> PutNameAsync(Guid caller, Guid room, string name) =>
        SendAsync(caller, s => s.Put.Json(new { name }).ToUrl($"/api/rooms/{room}/name"));

    private Task<(int Status, string? Title)> PutAgentsAsync(Guid caller, Guid room, params string[] agents) =>
        SendAsync(caller, s => s.Put.Json(agents).ToUrl($"/api/rooms/{room}/agents"));

    private async Task<int> GetAsync(Guid caller, string url) =>
        (await f.Host.Scenario(s => { s.AsPerson(caller); s.Get.Url(url); s.IgnoreStatusCode(); })).Context.Response.StatusCode;

    private async Task<Room> RoomAsync(Guid id)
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

    /// <summary>The owner creates a room of the owner and the member (the usual starting point).</summary>
    private Task<Guid> OwnedRoomAsync(Org org, params Guid[] others) =>
        f.CreateSharedRoomAsync(org.Owner, RoomName, others.Length == 0 ? [org.Member] : others, ["jules"]);

    [Fact]
    public async Task the_creator_owns_a_new_shared_room()
    {
        var org = await OrgAsync();

        // The member lists only someone else: they are joined anyway, first, and own it.
        var id = await f.CreateSharedRoomAsync(org.Owner, RoomName, [org.Member], ["jules"]);
        var room = await RoomAsync(id);
        room.People.ShouldBe([org.Owner, org.Member], ignoreOrder: true);
        room.Owner.ShouldBe(org.Owner);
        room.JoinedAt.Keys.ShouldBe([org.Owner, org.Member], ignoreOrder: true);
        room.JoinedAt[org.Owner].ShouldBeLessThanOrEqualTo(room.JoinedAt[org.Member]);
        (await AuditAsync(id)).ShouldHaveSingleItem().Kind.ShouldBe(RoomEventKind.Created);

        // Control: a guest may not create one, and none is made.
        (await CreateAsync(org.Guest, "Guest room", org.Guest)).ShouldBe(HttpStatusCode.Forbidden);
        await using var q = f.Query();
        (await q.Query<Room>().CountAsync(r => r.Name == "Guest room")).ShouldBe(0);
    }

    /// <summary>
    /// <c>RoomChange.Created</c> inserts: a room that already exists is not written over, and nothing of the change (not its
    /// audit either) is stored. The wire cannot make two creates of one id (the id is new each time), so this runs the
    /// change itself, in a session that never saw the room and in one that loaded it (where a store would be accepted and
    /// would overwrite).
    /// </summary>
    [Fact]
    public async Task a_second_create_of_a_room_fails_rather_than_overwrites()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org);
        var audits = (await AuditAsync(id)).Count;
        var existing = await RoomAsync(id);
        Room Again() => new() { Id = id, OrgId = existing.OrgId, Kind = RoomKind.Shared, Name = "Written over", Owner = org.Admin };
        RoomChange Created() => RoomChange.Created(Again()).Noted(RoomEventKind.Created, org.Admin, null, f.Clock.GetUtcNow());

        Created().IsNew.ShouldBeTrue();
        await using (var blind = f.Host.DocumentStore().LightweightSession())
        {
            Created().Execute(blind);
            await Should.ThrowAsync<Exception>(() => blind.SaveChangesAsync());
        }
        await using (var loaded = f.Host.DocumentStore().LightweightSession())
        {
            await loaded.LoadAsync<Room>(id);
            Created().Execute(loaded);
            await Should.ThrowAsync<Exception>(() => loaded.SaveChangesAsync());
        }

        (await RoomAsync(id)).Name.ShouldBe(RoomName);
        (await AuditAsync(id)).Count.ShouldBe(audits);

        // Control: in the session that loaded it, the same room as an update is stored over it, so only the insert refused it.
        await using (var loaded = f.Host.DocumentStore().LightweightSession())
        {
            await loaded.LoadAsync<Room>(id);
            RoomChange.Of(Again()).Execute(loaded);
            await loaded.SaveChangesAsync();
        }
        (await RoomAsync(id)).Name.ShouldBe("Written over");
    }

    [Fact]
    public async Task only_the_owner_or_an_admin_can_change_a_room()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org);

        // A member is told no, and nothing changes.
        (await PutPeopleAsync(org.Member, id, org.Owner, org.Member, org.Guest)).Status.ShouldBe(403);
        (await RoomAsync(id)).People.ShouldBe([org.Owner, org.Member], ignoreOrder: true);
        (await TransferAsync(org.Member, id, org.Member)).Status.ShouldBe(403);
        (await RoomAsync(id)).Owner.ShouldBe(org.Owner);

        // Someone not in the room can't tell it exists.
        (await PutPeopleAsync(org.Outsider, id, org.Outsider)).Status.ShouldBe(404);
        (await TransferAsync(org.Outsider, id, org.Member)).Status.ShouldBe(404);
        (await RoomAsync(id)).People.ShouldBe([org.Owner, org.Member], ignoreOrder: true);

        // Control: the owner can.
        (await PutPeopleAsync(org.Owner, id, org.Owner, org.Member, org.Guest)).Status.ShouldBe(204);
        (await RoomAsync(id)).People.ShouldBe([org.Owner, org.Member, org.Guest], ignoreOrder: true);
    }

    [Fact]
    public async Task an_admin_who_is_not_a_member_can_manage_and_reads_nothing()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org);
        var thread = await f.StartThreadAsync(org.Owner, id, "A title only members may read");
        await f.SeedMessageAsync(thread, org.Owner, "words only members may read");

        (await PutPeopleAsync(org.Admin, id, org.Owner, org.Member, org.Guest)).Status.ShouldBe(204);
        (await TransferAsync(org.Admin, id, org.Member)).Status.ShouldBe(204);
        var room = await RoomAsync(id);
        room.People.ShouldBe([org.Owner, org.Member, org.Guest], ignoreOrder: true);
        room.People.ShouldNotContain(org.Admin);
        room.Owner.ShouldBe(org.Member);

        // Managing is not reading.
        (await GetAsync(org.Admin, $"/api/rooms/{id}/threads")).ShouldBe(404);
        (await GetAsync(org.Admin, $"/api/threads/{thread}/messages")).ShouldBe(404);
        (await GetAsync(org.Admin, $"/api/threads/{thread}/files")).ShouldBe(404);

        // Control: a member reads all three.
        (await GetAsync(org.Owner, $"/api/rooms/{id}/threads")).ShouldBe(200);
        (await GetAsync(org.Owner, $"/api/threads/{thread}/messages")).ShouldBe(200);
        (await GetAsync(org.Owner, $"/api/threads/{thread}/files")).ShouldBe(200);
    }

    [Fact]
    public async Task the_owner_cannot_leave_without_handing_on()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org);
        await f.StartThreadAsync(org.Owner, id);

        (await LeaveAsync(org.Owner, id)).ShouldBe((409, "Hand this room to someone before you leave."));
        // Nor by leaving themselves out of the people list.
        (await PutPeopleAsync(org.Owner, id, org.Member)).ShouldBe((409, "Hand this room to someone before you leave."));
        var room = await RoomAsync(id);
        room.People.ShouldContain(org.Owner);
        room.Owner.ShouldBe(org.Owner);
        (await GetAsync(org.Owner, $"/api/rooms/{id}/threads")).ShouldBe(200);

        // Control: once handed on, they leave and lose the room's threads.
        (await TransferAsync(org.Owner, id, org.Member)).Status.ShouldBe(204);
        (await AuditAsync(id)).ShouldNotContain(a => a.Kind == RoomEventKind.PeopleChanged); // control: no people change yet
        (await LeaveAsync(org.Owner, id)).Status.ShouldBe(204);
        (await AuditAsync(id)).Single(a => a.Kind == RoomEventKind.PeopleChanged).ShouldSatisfyAllConditions(
            a => a.Actor.ShouldBe(org.Owner), a => a.Subject.ShouldBe(org.Owner));
        room = await RoomAsync(id);
        room.People.ShouldBe([org.Member]);
        room.JoinedAt.Keys.ShouldBe([org.Member]);
        room.Owner.ShouldBe(org.Member);
        (await GetAsync(org.Owner, $"/api/rooms/{id}/threads")).ShouldBe(404);
    }

    /// <summary>The first roomChanged a client hears: for <paramref name="room"/>, ids only, no chat.</summary>
    private static async Task RoomChangedAsync(HubClient client, Guid room)
    {
        var payload = await client.WaitForAsync((n, _) => n == "roomChanged");
        payload.GetProperty("roomId").GetGuid().ShouldBe(room);
        payload.GetProperty("threadId").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task removing_the_owner_passes_ownership_to_the_longest_standing_member(bool earlierHasTheHigherId)
    {
        var org = await OrgAsync();
        var id = await f.CreateSharedRoomAsync(org.Owner, RoomName, [], ["jules"]);

        // Only the dates may decide. Run once with the earlier joiner holding the higher id and once the lower, so neither
        // ascending nor descending id order passes both.
        var (high, low) = org.Member.CompareTo(org.Outsider) > 0 ? (org.Member, org.Outsider) : (org.Outsider, org.Member);
        var (earlier, later) = earlierHasTheHigherId ? (high, low) : (low, high);
        f.Clock.Advance(TimeSpan.FromHours(1));
        (await PutPeopleAsync(org.Owner, id, org.Owner, earlier)).Status.ShouldBe(204);
        f.Clock.Advance(TimeSpan.FromHours(1));
        (await PutPeopleAsync(org.Owner, id, org.Owner, earlier, later)).Status.ShouldBe(204);

        // The later joiner is listed first, so list order can't pick the earlier one either.
        (await PutPeopleAsync(org.Admin, id, later, earlier)).Status.ShouldBe(204);
        var room = await RoomAsync(id);
        room.People.ShouldBe([later, earlier]);
        room.Owner.ShouldBe(earlier);
        room.JoinedAt.Keys.ShouldBe([earlier, later], ignoreOrder: true);
        (await NoticesAsync(id)).ShouldContain(n => n.Kind == RoomEventKind.OwnerChanged && n.Subject == earlier && n.Actor == org.Admin);

        // Control: with nobody left, the earliest-created admin owns it without joining it.
        (await PutPeopleAsync(org.Admin, id)).Status.ShouldBe(204);
        room = await RoomAsync(id);
        room.Owner.ShouldBe(org.Admin);
        room.People.ShouldBeEmpty();
        room.JoinedAt.ShouldBeEmpty();

        // That owner, outside the room, fills it again without joining: leaving themselves out is not leaving. They hear of
        // the change though they are in neither list.
        await using var owner = await HubClient.ConnectAsync(f, org.Admin);
        (await PutPeopleAsync(org.Admin, id, org.Member)).Status.ShouldBe(204);
        room = await RoomAsync(id);
        room.Owner.ShouldBe(org.Admin);
        room.People.ShouldBe([org.Member]);
        await RoomChangedAsync(owner, id);
    }

    [Fact]
    public async Task the_owner_outside_the_room_hears_when_someone_leaves()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org);

        // The admin empties the room, so it falls to them without their joining, then fills it with two people.
        (await PutPeopleAsync(org.Admin, id)).Status.ShouldBe(204);
        (await PutPeopleAsync(org.Admin, id, org.Member, org.Outsider)).Status.ShouldBe(204);
        var room = await RoomAsync(id);
        room.Owner.ShouldBe(org.Admin);
        room.People.ShouldBe([org.Member, org.Outsider]);

        await using var owner = await HubClient.ConnectAsync(f, org.Admin);
        await using var staying = await HubClient.ConnectAsync(f, org.Outsider);
        (await LeaveAsync(org.Member, id)).Status.ShouldBe(204);
        (await RoomAsync(id)).People.ShouldBe([org.Outsider]);

        await RoomChangedAsync(staying, id); // control: someone in the room hears it
        await RoomChangedAsync(owner, id);
    }

    [Fact]
    public async Task the_last_person_cannot_leave()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org, org.Guest, org.Member);

        // The admin removes the owner: the member takes over (a guest never does).
        (await PutPeopleAsync(org.Admin, id, org.Guest, org.Member)).Status.ShouldBe(204);
        (await RoomAsync(id)).Owner.ShouldBe(org.Member);

        // Control: someone who is neither the owner nor the last person may leave.
        (await LeaveAsync(org.Guest, id)).Status.ShouldBe(204);
        (await RoomAsync(id)).People.ShouldBe([org.Member]);

        (await LeaveAsync(org.Member, id)).ShouldBe((409, "You're the last person here. Delete the room instead."));
        (await RoomAsync(id)).People.ShouldBe([org.Member]);
    }

    [Fact]
    public async Task ownership_cannot_be_handed_to_a_guest_or_a_non_member()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org, org.Member, org.Guest);
        const string why = "Only someone in the room, who isn't a guest, can look after it.";

        (await TransferAsync(org.Owner, id, org.Guest)).ShouldBe((400, why));
        (await TransferAsync(org.Owner, id, org.Outsider)).ShouldBe((400, why));
        (await TransferAsync(org.Admin, id, org.Admin)).ShouldBe((400, why)); // an admin outside the room, too
        (await TransferAsync(org.Owner, id, Guid.NewGuid())).ShouldBe((400, why));
        (await RoomAsync(id)).Owner.ShouldBe(org.Owner);
        (await NoticesAsync(id)).ShouldBeEmpty();

        // Control: a member who isn't a guest can.
        (await TransferAsync(org.Owner, id, org.Member)).Status.ShouldBe(204);
        (await RoomAsync(id)).Owner.ShouldBe(org.Member);
    }

    [Fact]
    public async Task a_hand_over_writes_a_notice_and_an_audit_record_with_ids_only()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org);
        var before = f.Clock.GetUtcNow();

        // An admin who is not the owner hands it on: the actor is the one who did it, not the owner it had.
        (await TransferAsync(org.Admin, id, org.Member)).Status.ShouldBe(204);

        var notice = (await NoticesAsync(id)).ShouldHaveSingleItem();
        notice.Kind.ShouldBe(RoomEventKind.OwnerChanged);
        notice.Actor.ShouldBe(org.Admin);
        notice.Subject.ShouldBe(org.Member);
        notice.At.ShouldBeGreaterThanOrEqualTo(before);
        var audit = (await AuditAsync(id)).Single(a => a.Kind == RoomEventKind.OwnerChanged);
        audit.Actor.ShouldBe(org.Admin);
        audit.Subject.ShouldBe(org.Member);
        audit.OrgId.ShouldBe((await RoomAsync(id)).OrgId);

        // What is stored, as stored: no name of anyone, of the room or of the org.
        await using var q = f.Query();
        var stored = new List<string>();
        foreach (var n in await NoticesAsync(id)) stored.Add((await q.Json.FindByIdAsync<RoomNotice>(n.Id))!);
        foreach (var a in await AuditAsync(id)) stored.Add((await q.Json.FindByIdAsync<RoomAudit>(a.Id))!);
        stored.Count.ShouldBe(3); // the notice; the creation and the hand-over in the audit
        stored.ShouldContain(json => json.Contains(org.Member.ToString())); // control: the ids are there to read
        foreach (var json in stored)
        foreach (var name in new[] { OrgName, AdminName, OwnerName, MemberName, GuestName, OutsiderName, RoomName })
            json.ShouldNotContain(name);
    }

    [Fact]
    public async Task an_admin_joining_is_announced()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org);

        // Control: the owner adding someone is no announcement.
        (await PutPeopleAsync(org.Owner, id, org.Owner, org.Member, org.Guest)).Status.ShouldBe(204);
        (await NoticesAsync(id)).ShouldBeEmpty();
        (await AuditAsync(id)).ShouldContain(a => a.Kind == RoomEventKind.PeopleChanged && a.Actor == org.Owner);

        (await PutPeopleAsync(org.Admin, id, org.Owner, org.Member, org.Guest, org.Admin)).Status.ShouldBe(204);
        var notice = (await NoticesAsync(id)).ShouldHaveSingleItem();
        notice.Kind.ShouldBe(RoomEventKind.AdminJoined);
        notice.Actor.ShouldBe(org.Admin);
        notice.Subject.ShouldBe(org.Admin);
        (await RoomAsync(id)).People.ShouldContain(org.Admin);
        (await GetAsync(org.Admin, $"/api/rooms/{id}/threads")).ShouldBe(200);
    }

    [Fact]
    public async Task the_owner_renames_a_room_and_a_member_cannot()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org);

        (await PutNameAsync(org.Member, id, "The member's name")).Status.ShouldBe(403);
        (await RoomAsync(id)).Name.ShouldBe(RoomName);
        (await PutNameAsync(org.Owner, id, "   ")).ShouldBe((400, "A room name is required (up to 100 characters)."));
        (await RoomAsync(id)).Name.ShouldBe(RoomName);

        // Control: the owner can, and the stored name is the trimmed one the room lists show.
        (await PutNameAsync(org.Owner, id, "  The renamed room  ")).Status.ShouldBe(204);
        (await RoomAsync(id)).Name.ShouldBe("The renamed room");
        var r = await f.Host.Scenario(s => { s.AsPerson(org.Owner); s.Get.Url("/api/rooms"); s.StatusCodeShouldBe(200); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        json.RootElement.EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == id).GetProperty("name").GetString().ShouldBe("The renamed room");
    }

    [Fact]
    public async Task an_admin_changing_a_rooms_agents_is_the_audited_actor()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org);

        (await PutAgentsAsync(org.Admin, id)).Status.ShouldBe(204);

        var audit = (await AuditAsync(id)).Single(a => a.Kind == RoomEventKind.AgentsChanged);
        (audit.Actor, audit.Subject).ShouldBe((org.Admin, null));
        (await NoticesAsync(id)).ShouldBeEmpty("a change of agents is audited but not shown to the room");
    }

    [Fact]
    public async Task the_owner_changes_a_rooms_agents()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org);

        (await PutAgentsAsync(org.Owner, id, "jules", "nobody")).ShouldBe((400, "Every agent must exist in this organization."));
        (await RoomAsync(id)).Agents.ShouldBe(["jules"]);

        // Control: the org's own agent, and the empty list, both stick.
        (await PutAgentsAsync(org.Owner, id, "jules")).Status.ShouldBe(204);
        (await RoomAsync(id)).Agents.ShouldBe(["jules"]);
        (await PutAgentsAsync(org.Owner, id)).Status.ShouldBe(204);
        (await RoomAsync(id)).Agents.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_member_reads_the_rooms_notices_with_names_and_an_outsider_gets_404()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org);
        (await TransferAsync(org.Owner, id, org.Member)).Status.ShouldBe(204);

        async Task<JsonElement> NoticeAsync(Guid caller)
        {
            var r = await f.Host.Scenario(s => { s.AsPerson(caller); s.Get.Url($"/api/rooms/{id}/notices"); s.StatusCodeShouldBe(200); });
            using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
            return json.RootElement.EnumerateArray().ShouldHaveSingleItem().Clone();
        }

        var notice = await NoticeAsync(org.Member);
        notice.GetProperty("at").GetDateTimeOffset().ShouldNotBe(default);
        notice.GetProperty("kind").GetString().ShouldBe("OwnerChanged");
        notice.GetProperty("actorName").GetString().ShouldBe(OwnerName);
        notice.GetProperty("subjectName").GetString().ShouldBe(MemberName);

        // A person no longer in the org reads exactly "Someone"; the one still in it reads their name.
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var owner = (await session.LoadAsync<Person>(org.Owner))!;
            owner.OrgId = Guid.NewGuid();
            session.Store(owner);
            await session.SaveChangesAsync();
        }
        notice = await NoticeAsync(org.Member);
        notice.GetProperty("actorName").GetString().ShouldBe("Someone");
        notice.GetProperty("subjectName").GetString().ShouldBe(MemberName);

        (await GetAsync(org.Outsider, $"/api/rooms/{id}/notices")).ShouldBe(404);
    }

    [Fact]
    public async Task an_admin_lists_the_audit_and_a_member_cannot()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org);
        (await PutPeopleAsync(org.Owner, id, org.Owner, org.Member, org.Guest)).Status.ShouldBe(204);

        (await GetAsync(org.Member, "/api/admin/room-audit")).ShouldBe(403);

        var r = await f.Host.Scenario(s => { s.AsPerson(org.Admin); s.Get.Url("/api/admin/room-audit"); s.StatusCodeShouldBe(200); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        var rows = json.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
        var change = rows.Single(e => e.GetProperty("roomId").GetGuid() == id && e.GetProperty("kind").GetString() == "PeopleChanged");
        change.GetProperty("actor").GetGuid().ShouldBe(org.Owner);
        change.GetProperty("orgId").GetGuid().ShouldBe((await RoomAsync(id)).OrgId);

        // As stored: ids only, no name of anyone, of the room or of the org.
        foreach (var row in rows)
        foreach (var name in new[] { OrgName, AdminName, OwnerName, MemberName, GuestName, OutsiderName, RoomName })
            row.GetRawText().ShouldNotContain(name);
    }

    [Fact]
    public async Task the_audit_list_keeps_its_json()
    {
        var org = await OrgAsync();
        var orgId = await f.OrgOfAsync(org.Admin);
        var room = Guid.NewGuid();
        var (id, subject) = (Guid.NewGuid(), Guid.NewGuid());
        // An offset that is not UTC, with sub-second digits: how the list writes a time is part of what a client reads.
        var at = new DateTimeOffset(2026, 11, 13, 10, 30, 15, 123, TimeSpan.FromHours(2));
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new RoomAudit { Id = id, OrgId = orgId, RoomId = room, Kind = RoomEventKind.OwnerChanged, Actor = org.Owner, Subject = subject, At = at });
            // A change with nobody it was done to, and older: its subject is written as null, not left out.
            s.Insert(new RoomAudit { Id = Guid.NewGuid(), OrgId = orgId, RoomId = room, Kind = RoomEventKind.Renamed, Actor = org.Owner, Subject = null, At = at.AddHours(-1) });
            await s.SaveChangesAsync();
        }

        var r = await f.Host.Scenario(s => { s.AsPerson(org.Admin); s.Get.Url("/api/admin/room-audit"); s.StatusCodeShouldBe(200); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        var rows = json.RootElement.EnumerateArray().Where(e => e.GetProperty("roomId").GetGuid() == room).ToList();

        // Newest first; each row has exactly these properties, in this order, and no other.
        rows.Count.ShouldBe(2);
        foreach (var row in rows)
            row.EnumerateObject().Select(p => p.Name).ShouldBe(["id", "orgId", "roomId", "kind", "actor", "subject", "at"]);
        var (first, second) = (rows[0], rows[1]);
        first.GetProperty("id").GetGuid().ShouldBe(id);
        first.GetProperty("orgId").GetGuid().ShouldBe(orgId);
        first.GetProperty("actor").GetGuid().ShouldBe(org.Owner);
        first.GetProperty("subject").GetGuid().ShouldBe(subject);
        // The raw tokens: an enum is its name, and a time is ISO 8601 with its offset.
        first.GetProperty("kind").GetRawText().ShouldBe("\"OwnerChanged\"");
        first.GetProperty("at").GetRawText().ShouldBe("\"2026-11-13T10:30:15.123+02:00\"");
        second.GetProperty("kind").GetRawText().ShouldBe("\"Renamed\"");
        second.GetProperty("subject").GetRawText().ShouldBe("null");
    }

    [Fact]
    public async Task a_stale_people_change_is_refused_not_merged()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org, org.Member, org.Guest);

        // The gate holds the first save until the second has read the room and come to save too.
        f.RoomGate.Arm();
        var removing = PutPeopleAsync(org.Owner, id, org.Owner, org.Member);
        await f.RoomGate.FirstHeld.WaitAsync(TimeSpan.FromSeconds(10));
        f.RoomGate.Held.ShouldBe(1);
        var stale = PutPeopleAsync(org.Admin, id, org.Owner, org.Member, org.Guest, org.Outsider);

        (await removing).Status.ShouldBe(204);
        (await stale).Status.ShouldBe(409);
        f.RoomGate.Held.ShouldBe(2);

        var room = await RoomAsync(id);
        room.People.ShouldBe([org.Owner, org.Member], ignoreOrder: true); // the guest stays removed; the outsider was never added
        (await AuditAsync(id)).Count(a => a.Kind == RoomEventKind.PeopleChanged).ShouldBe(1);
    }

    /// <summary>What a rename leaves. That it is one commit is <c>a_rename_that_fails_to_commit_changes_nothing_and_tells_no_one</c>'s to show.</summary>
    [Fact]
    public async Task a_rename_stores_the_room_and_its_audit_stores_no_notice_and_tells_the_room()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org);

        (int Status, string? Title) result = default;
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            result = await PutNameAsync(org.Owner, id, "  A new name  ")));

        result.Status.ShouldBe(204);
        (await RoomAsync(id)).Name.ShouldBe("A new name");
        var audits = await AuditAsync(id);
        var renamed = audits.Where(a => a.Kind == RoomEventKind.Renamed).ShouldHaveSingleItem();
        renamed.Actor.ShouldBe(org.Owner);
        renamed.Subject.ShouldBeNull();
        (await NoticesAsync(id)).ShouldBeEmpty("a rename is audited but not shown to the room");
        // And the open pages are told, once, after that commit.
        var told = tracked.Sent.MessagesOf<LifecycleNotice>().ShouldHaveSingleItem();
        (told.Event, told.RoomId, told.ThreadId).ShouldBe(("roomChanged", id, null));
    }

    /// <summary>
    /// Either write of the change fails: the audit's insert (the store is unusable: 500) or the room's save (a lost race: 409).
    /// Both ways nothing of the change is stored and no one is told, so the room and its records are one commit, and the
    /// notice goes out after it. One row cannot see a change split in a given order; the pair sees it in either.
    /// </summary>
    [Theory]
    [InlineData("the audit", 500)]
    [InlineData("the room", 409)]
    public async Task a_rename_that_fails_to_commit_changes_nothing_and_tells_no_one(string failing, int expected)
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org);
        var audits = (await AuditAsync(id)).Count;

        if (failing == "the audit") f.CommitFailure.ArmInsert(d => d is RoomAudit { Kind: RoomEventKind.Renamed });
        else f.CommitFailure.ArmDocuments<Room>();
        (int Status, string? Title) result = default;
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync(
            (Func<IMessageContext, Task>)(async _ => result = await PutNameAsync(org.Owner, id, "A new name")));

        result.Status.ShouldBe(expected);
        (await RoomAsync(id)).Name.ShouldBe(RoomName);
        (await AuditAsync(id)).Count.ShouldBe(audits);
        (await AuditAsync(id)).ShouldNotContain(a => a.Kind == RoomEventKind.Renamed);
        tracked.Sent.MessagesOf<LifecycleNotice>().ShouldBeEmpty("the open pages are told only after a commit that happened");
    }

    /// <summary>
    /// A hand-over whose audit insert (the store is unusable: 500) or room save (a lost race: 409) fails stores nothing (not the
    /// owner, not the audit, not the notice) and tells no one: the room and its records are one commit, in either order.
    /// </summary>
    [Theory]
    [InlineData("the audit", 500)]
    [InlineData("the room", 409)]
    public async Task a_hand_over_that_fails_to_commit_changes_nothing_and_tells_no_one(string failing, int expected)
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org);
        var audits = (await AuditAsync(id)).Count;
        var notices = (await NoticesAsync(id)).Count;

        if (failing == "the audit") f.CommitFailure.ArmInsert(d => d is RoomAudit { Kind: RoomEventKind.OwnerChanged });
        else f.CommitFailure.ArmDocuments<Room>();
        (int Status, string? Title) result = default;
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync(
            (Func<IMessageContext, Task>)(async _ => result = await TransferAsync(org.Owner, id, org.Member)));

        result.Status.ShouldBe(expected);
        (await RoomAsync(id)).Owner.ShouldBe(org.Owner);
        (await AuditAsync(id)).Count.ShouldBe(audits);
        (await NoticesAsync(id)).Count.ShouldBe(notices);
        tracked.Sent.MessagesOf<LifecycleNotice>().ShouldBeEmpty("the open pages are told only after a commit that happened");
    }

    [Fact]
    public async Task a_stale_rename_is_refused_not_merged()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org);

        // The gate holds the first save until the second has read the room and come to save too.
        f.RoomGate.Arm();
        var first = PutNameAsync(org.Owner, id, "First name");
        await f.RoomGate.FirstHeld.WaitAsync(TimeSpan.FromSeconds(10));
        f.RoomGate.Held.ShouldBe(1);
        var stale = PutNameAsync(org.Admin, id, "Second name");

        (await first).Status.ShouldBe(204);
        (await stale).Status.ShouldBe(409);
        f.RoomGate.Held.ShouldBe(2);

        (await RoomAsync(id)).Name.ShouldBe("First name");
        (await AuditAsync(id)).Count(a => a.Kind == RoomEventKind.Renamed).ShouldBe(1);
    }

    [Fact]
    public async Task a_private_room_is_not_manageable()
    {
        var org = await OrgAsync();
        var mine = await f.PrivateRoomAsync(org.Owner);

        (await PutPeopleAsync(org.Owner, mine, org.Owner, org.Member)).Status.ShouldBe(404);
        (await PutPeopleAsync(org.Admin, mine, org.Owner, org.Member)).Status.ShouldBe(404);
        (await TransferAsync(org.Owner, mine, org.Owner)).Status.ShouldBe(404);
        (await LeaveAsync(org.Owner, mine)).Status.ShouldBe(404);
        var room = await RoomAsync(mine);
        room.People.ShouldBe([org.Owner]);
        room.Owner.ShouldBeNull();

        // Control: the same calls on a shared room the owner owns.
        var shared = await OwnedRoomAsync(org);
        (await PutPeopleAsync(org.Owner, shared, org.Owner, org.Member, org.Guest)).Status.ShouldBe(204);
    }

    [Fact]
    public async Task an_archived_room_takes_no_one_new()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org, org.Member, org.Guest);
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var r = (await session.LoadAsync<Room>(id))!;
            r.ArchivedAt = f.Clock.GetUtcNow();
            r.ArchivedBy = org.Owner;
            session.Store(r);
            await session.SaveChangesAsync();
        }

        (await PutPeopleAsync(org.Owner, id, org.Owner, org.Member, org.Guest, org.Outsider)).ShouldBe((409, "This room is archived"));
        (await RoomAsync(id)).People.ShouldBe([org.Owner, org.Member, org.Guest], ignoreOrder: true);

        // Control: removing people and leaving still work.
        (await PutPeopleAsync(org.Owner, id, org.Owner, org.Member)).Status.ShouldBe(204);
        (await LeaveAsync(org.Member, id)).Status.ShouldBe(204);
        (await RoomAsync(id)).People.ShouldBe([org.Owner]);
    }

    [Fact]
    public async Task the_room_lists_say_who_looks_after_a_room_and_who_may_change_it()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org);
        var mine = await f.PrivateRoomAsync(org.Owner);

        async Task<JsonElement> ListedAsync(Guid caller, string url, Guid room)
        {
            var r = await f.Host.Scenario(s => { s.AsPerson(caller); s.Get.Url(url); s.StatusCodeShouldBe(200); });
            using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
            return json.RootElement.EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == room).Clone();
        }

        var forOwner = await ListedAsync(org.Owner, "/api/rooms", id);
        forOwner.GetProperty("owner").GetGuid().ShouldBe(org.Owner);
        forOwner.GetProperty("canManage").GetBoolean().ShouldBeTrue();
        (await ListedAsync(org.Admin, "/api/admin/rooms", id)).GetProperty("canManage").GetBoolean().ShouldBeTrue();

        // Control: a member may not, and nobody manages a private room.
        var forMember = await ListedAsync(org.Member, "/api/rooms", id);
        forMember.GetProperty("owner").GetGuid().ShouldBe(org.Owner);
        forMember.GetProperty("canManage").GetBoolean().ShouldBeFalse();
        (await ListedAsync(org.Owner, "/api/rooms", mine)).GetProperty("canManage").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task a_room_change_is_announced_by_id_to_everyone_before_and_after()
    {
        var org = await OrgAsync();
        var id = await OwnedRoomAsync(org);
        await using var owner = await HubClient.ConnectAsync(f, org.Owner);
        await using var member = await HubClient.ConnectAsync(f, org.Member);
        await using var guest = await HubClient.ConnectAsync(f, org.Guest);
        await using var outsider = await HubClient.ConnectAsync(f, org.Outsider);

        // The member is removed and the guest added: both hear of it, as does the owner who stays.
        (await PutPeopleAsync(org.Owner, id, org.Owner, org.Guest)).Status.ShouldBe(204);
        foreach (var client in new[] { owner, member, guest })
        {
            var payload = await client.WaitForAsync((n, _) => n == "roomChanged");
            payload.GetProperty("roomId").GetGuid().ShouldBe(id);
            payload.EnumerateObject().Select(p => p.Name).ShouldBe(["roomId", "threadId"], ignoreOrder: true);
            payload.GetRawText().ShouldNotContain(RoomName);
        }

        // Control: someone never in the room hears nothing (a sentinel sent to them after proves delivery had its chance).
        await f.Host.Services.GetRequiredService<IHubContext<ChatHub>>()
            .Clients.Clients(f.Host.Services.GetRequiredService<ConnectionRegistry>().ConnectionsOf(new PersonId(org.Outsider)))
            .SendAsync("sentinel", new { });
        await outsider.WaitForAsync((n, _) => n == "sentinel");
        outsider.Received.Select(r => r.Name).ShouldBe(["sentinel"]);
    }
}
