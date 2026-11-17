using System.Text.Json;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Lifecycle;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The admin's read-only answers about a room's records: a room's open chats (<c>/api/admin/rooms/{roomId}/threads</c>, a list), the
/// org's chat deletions (<c>/api/admin/thread-deletions</c>, one total) and the room audit (<c>/api/admin/room-audit</c>, a list): who
/// may read them, what they hold, and the JSON a client reads.
/// </summary>
[Collection("meshstead")]
public class AdminRoomListsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>An org: two admins (one in the room), the room's owner, a member who starts the chat, another member, an outsider.</summary>
    private sealed record Org(Guid Admin, Guid OtherAdmin, Guid Owner, Guid Starter, Guid Member, Guid Outsider, Guid Room, Guid Thread);

    private async Task<Org> OrgAsync()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var otherAdmin = (await f.AddPersonAsync(admin, "Other admin", OrgRole.Admin)).PersonId;
        var owner = (await f.AddPersonAsync(admin, "Owner")).PersonId;
        var starter = (await f.AddPersonAsync(admin, "Starter")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;
        await f.CreateAgentAsync(admin, provider: "fake", tools: CheckpointTestData.Tools);
        var room = await f.CreateSharedRoomAsync(owner, "Room", [owner, admin, starter, member], ["jules"]);
        var thread = await f.StartThreadAsync(starter, room);
        return new Org(admin, otherAdmin, owner, starter, member, outsider, room, thread);
    }

    [Fact]
    public async Task an_admin_lists_a_rooms_chats_by_id_and_start_time_only()
    {
        var org = await OrgAsync();
        var second = await f.StartThreadAsync(org.Owner, org.Room, "Second secret-title");
        await f.SeedMessageAsync(org.Thread, org.Starter, "one");
        await f.SeedMessageAsync(org.Thread, org.Starter, "two");
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var t = (await session.LoadAsync<ConversationThread>(org.Thread))!;
            t.Title = "First secret-title";
            session.Store(t);
            await session.SaveChangesAsync();
        }

        var r = await f.Host.Scenario(s => { s.AsPerson(org.OtherAdmin); s.Get.Url($"/api/admin/rooms/{org.Room}/threads"); s.StatusCodeShouldBe(200); });
        var text = await r.ReadAsTextAsync();

        // Exactly two keys per row: an id to pick a chat by and when it started. Nothing that says who started it or how much it holds.
        using var doc = JsonDocument.Parse(text);
        doc.RootElement.GetArrayLength().ShouldBe(2);
        foreach (var row in doc.RootElement.EnumerateArray())
            row.EnumerateObject().Select(p => p.Name).ShouldBe(["id", "startedAt"]);
        text.ShouldNotContain("secret-title");
        text.ShouldNotContain(org.Starter.ToString(), Case.Insensitive, "the starter's id is not in the answer");
        var rows = JsonSerializer.Deserialize<List<AdminThreadRow>>(text, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        rows.Select(x => x.Id).ShouldBe([org.Thread, second], ignoreOrder: true);
        await using (var q = f.Query())
        {
            var stored = (await q.LoadAsync<ConversationThread>(org.Thread))!;
            rows.Single(x => x.Id == org.Thread).StartedAt.ShouldBe(stored.StartedAt);
        }

        // Not for a member, and never for a private room.
        await f.Host.Scenario(s => { s.AsPerson(org.Member); s.Get.Url($"/api/admin/rooms/{org.Room}/threads"); s.StatusCodeShouldBe(403); });
        var mine = await f.PrivateRoomAsync(org.Owner);
        await f.Host.Scenario(s => { s.AsPerson(org.OtherAdmin); s.Get.Url($"/api/admin/rooms/{mine}/threads"); s.StatusCodeShouldBe(404); });
    }

    [Fact]
    public async Task the_admin_chat_list_holds_only_this_rooms_open_chats_newest_first()
    {
        var org = await OrgAsync();
        var second = await f.StartThreadAsync(org.Owner, org.Room, "Second");
        var third = await f.StartThreadAsync(org.Starter, org.Room, "Third");
        // Chats the list must leave out: another shared room's, a private room's (both of this org), and a chat of this room that is closed.
        var other = await f.CreateSharedRoomAsync(org.Owner, "Other room", [org.Owner, org.Member], ["jules"]);
        await f.StartThreadAsync(org.Owner, other, "Another room's chat");
        var mine = await f.PrivateRoomAsync(org.Owner);
        await f.StartThreadAsync(org.Owner, mine, "Private chat");
        var closed = await f.StartThreadAsync(org.Owner, org.Room, "Closed chat");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var stream = await s.Events.FetchForExclusiveWriting<ConversationThread>(closed);
            ThreadCloser.Close(stream, org.Owner, DateTimeOffset.UtcNow).ShouldBeTrue();
            await s.SaveChangesAsync();
        }

        var r = await f.Host.Scenario(s => { s.AsPerson(org.OtherAdmin); s.Get.Url($"/api/admin/rooms/{org.Room}/threads"); s.StatusCodeShouldBe(200); });
        var rows = JsonSerializer.Deserialize<List<AdminThreadRow>>(await r.ReadAsTextAsync(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        // Exactly this room's three open chats, started in the order first, second, third: newest first, with no ignoreOrder.
        rows.Select(x => x.Id).ShouldBe([third, second, org.Thread]);
    }

    public enum NotAnAdmin { OwnerInPeople, OwnerNotInPeople, Member, Outsider }

    [Theory]
    [InlineData(NotAnAdmin.OwnerInPeople)]
    [InlineData(NotAnAdmin.OwnerNotInPeople)]
    [InlineData(NotAnAdmin.Member)]
    [InlineData(NotAnAdmin.Outsider)]
    public async Task the_admin_chat_list_is_an_empty_403_for_anyone_who_is_not_an_admin(NotAnAdmin who)
    {
        var org = await OrgAsync();
        if (who is NotAnAdmin.OwnerNotInPeople)
        {
            // Straight into the store: the owner of a room who is no longer listed in it.
            await using var s = f.Host.DocumentStore().LightweightSession();
            var room = (await s.LoadAsync<Room>(org.Room))!;
            room.People.Remove(org.Owner);
            s.Store(room);
            await s.SaveChangesAsync();
        }
        // The owner, with or without a place in People, is allowed by the managed gate and the outsider is not: only the policy refuses
        // them all alike, so the policy is what these rows pin (the member is refused by the gate too).
        var caller = who switch { NotAnAdmin.Member => org.Member, NotAnAdmin.Outsider => org.Outsider, _ => org.Owner };

        var r = await f.Host.Scenario(s => { s.AsPerson(caller); s.Get.Url($"/api/admin/rooms/{org.Room}/threads"); s.IgnoreStatusCode(); });

        r.Context.Response.StatusCode.ShouldBe(403);
        (await r.ReadAsTextAsync()).ShouldBe("");
    }

    public enum Unlistable { NoSuchRoom, PrivateRoom, RoomOfAnotherOrg, RoomBeingDeleted }

    [Theory]
    [InlineData(Unlistable.NoSuchRoom)]
    [InlineData(Unlistable.PrivateRoom)]
    [InlineData(Unlistable.RoomOfAnotherOrg)]
    [InlineData(Unlistable.RoomBeingDeleted)]
    public async Task an_admin_is_answered_the_fixed_404_for_a_room_that_has_no_chat_list_for_them(Unlistable which)
    {
        var org = await OrgAsync();
        var room = which switch
        {
            Unlistable.NoSuchRoom => Guid.NewGuid(),
            Unlistable.PrivateRoom => await f.PrivateRoomAsync(org.Owner),
            _ => org.Room,
        };
        if (which is Unlistable.RoomOfAnotherOrg or Unlistable.RoomBeingDeleted)
        {
            // Straight into the store: the shared room, as another org's or as one whose delete has begun.
            await using var s = f.Host.DocumentStore().LightweightSession();
            var doc = (await s.LoadAsync<Room>(room))!;
            if (which is Unlistable.RoomOfAnotherOrg) doc.OrgId = Guid.NewGuid(); else doc.DeletingAt = DateTimeOffset.UtcNow;
            s.Store(doc);
            await s.SaveChangesAsync();
        }

        var r = await f.Host.Scenario(s => { s.AsPerson(org.OtherAdmin); s.Get.Url($"/api/admin/rooms/{room}/threads"); s.IgnoreStatusCode(); });

        r.Context.Response.StatusCode.ShouldBe(404);
        (await r.ReadAsTextAsync()).ShouldBe(ProblemBodies.NotFound);
    }

    /// <summary>
    /// The chat deletions an admin may learn of are one number: how many chats the org deleted in the last 30 days. Two inside
    /// the window (one of them a chat of a private room the admin is not in, an hour inside its edge), one an hour outside the edge, one
    /// of another org: an hour each side, so a window a day short or a day long changes the count however the clock moves. The answer is
    /// exactly this object, and no id of any record, room or person is in it.
    /// </summary>
    [Fact]
    public async Task the_deleted_chats_answer_is_one_total_for_the_last_30_days()
    {
        var org = await OrgAsync();
        var orgId = await f.OrgOfAsync(org.Admin);
        var privateRoom = await f.PrivateRoomAsync(org.Owner);
        var (recent, old, outside, elsewhere) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (sharedBy, privateBy, outsideBy) = (org.Starter, org.Owner, org.Member);
        var now = f.Clock.GetUtcNow();
        const int Days = AdminThreadDeletionsEndpoint.Days;
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new ThreadDeletion { Id = recent, OrgId = orgId, RoomId = org.Room, RequestedBy = sharedBy, RequestedAt = now.AddDays(-1) });
            s.Insert(new ThreadDeletion { Id = old, OrgId = orgId, RoomId = privateRoom, RequestedBy = privateBy, RequestedAt = now.AddDays(-Days).AddHours(1), CompletedAt = now.AddDays(-Days).AddHours(1) });
            s.Insert(new ThreadDeletion { Id = outside, OrgId = orgId, RoomId = Guid.NewGuid(), RequestedBy = outsideBy, RequestedAt = now.AddDays(-Days).AddHours(-1) });
            s.Insert(new ThreadDeletion { Id = elsewhere, OrgId = Guid.NewGuid(), RoomId = Guid.NewGuid(), RequestedBy = Guid.NewGuid(), RequestedAt = now.AddDays(-1) });
            await s.SaveChangesAsync();
        }

        var r = await f.Host.Scenario(s => { s.AsPerson(org.Admin); s.Get.Url("/api/admin/thread-deletions"); s.StatusCodeShouldBe(200); });
        var body = await r.ReadAsTextAsync();

        body.ShouldBe("{\"days\":30,\"chats\":2}", "one object; its property names and their order are what a client reads");
        foreach (var id in new[] { recent, old, outside, elsewhere, org.Room, privateRoom, sharedBy, privateBy, outsideBy })
            body.ShouldNotContain(id.ToString());
    }

    [Fact]
    public async Task a_total_with_no_deleted_chats_is_zero()
    {
        var org = await OrgAsync();

        var r = await f.Host.Scenario(s => { s.AsPerson(org.Admin); s.Get.Url("/api/admin/thread-deletions"); s.StatusCodeShouldBe(200); });

        (await r.ReadAsTextAsync()).ShouldBe("{\"days\":30,\"chats\":0}");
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
}
