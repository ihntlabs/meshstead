using System.Text.Json;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Lifecycle;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The admin's read-only lists of a room's records: a room's open chats (<c>/api/admin/rooms/{roomId}/threads</c>), the chat
/// deletions (<c>/api/admin/thread-deletions</c>) and the room audit (<c>/api/admin/room-audit</c>): who may read them, what they
/// hold, and the JSON a client reads.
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

    [Fact]
    public async Task the_deletion_list_keeps_its_json()
    {
        var org = await OrgAsync();
        var orgId = await f.OrgOfAsync(org.Admin);
        var (done, unfinished, room) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        // An offset that is not UTC, with sub-second digits: how the list writes a time is part of what a client reads.
        var requested = new DateTimeOffset(2026, 11, 13, 10, 30, 15, 123, TimeSpan.FromHours(2));
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new ThreadDeletion
            {
                Id = done, OrgId = orgId, RoomId = room, RequestedBy = org.Starter, RequestedAt = requested,
                CompletedAt = requested.AddMinutes(5), ClearedWorkspace = true, ForgotLearned = false, Messages = 7, Turns = 3,
            });
            // Older, and not finished: its completion is written as null, not left out. Its flags are the other way round from the
            // first row's, and its counts differ, so a view that crossed two of them is seen in one row or the other.
            s.Insert(new ThreadDeletion
            {
                Id = unfinished, OrgId = orgId, RoomId = room, RequestedBy = org.Owner, RequestedAt = requested.AddHours(-1),
                ClearedWorkspace = false, ForgotLearned = true, Messages = 2, Turns = 11,
                // Sent again by a delete asked for again: when is the record's own, and not part of the list.
                ResentAt = requested.AddMinutes(30),
            });
            await s.SaveChangesAsync();
        }

        var r = await f.Host.Scenario(s => { s.AsPerson(org.Admin); s.Get.Url("/api/admin/thread-deletions"); s.StatusCodeShouldBe(200); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        var rows = json.RootElement.EnumerateArray().Where(e => e.GetProperty("roomId").GetGuid() == room).ToList();

        // Newest first; each row has exactly these properties, in this order, and no other.
        rows.Count.ShouldBe(2);
        foreach (var row in rows)
            row.EnumerateObject().Select(p => p.Name).ShouldBe(
                ["id", "orgId", "roomId", "requestedBy", "requestedAt", "completedAt", "clearedWorkspace", "forgotLearned", "messages", "turns"]);
        var (first, second) = (rows[0], rows[1]);
        first.GetProperty("id").GetGuid().ShouldBe(done);
        first.GetProperty("orgId").GetGuid().ShouldBe(orgId);
        first.GetProperty("requestedBy").GetGuid().ShouldBe(org.Starter);
        first.GetProperty("clearedWorkspace").GetRawText().ShouldBe("true");
        first.GetProperty("forgotLearned").GetRawText().ShouldBe("false");
        first.GetProperty("messages").GetRawText().ShouldBe("7");
        first.GetProperty("turns").GetRawText().ShouldBe("3");
        // The raw tokens: a time is ISO 8601 with its offset.
        first.GetProperty("requestedAt").GetRawText().ShouldBe("\"2026-11-13T10:30:15.123+02:00\"");
        first.GetProperty("completedAt").GetRawText().ShouldBe("\"2026-11-13T10:35:15.123+02:00\"");
        second.GetProperty("id").GetGuid().ShouldBe(unfinished);
        second.GetProperty("completedAt").GetRawText().ShouldBe("null");
        second.GetProperty("requestedBy").GetGuid().ShouldBe(org.Owner);
        second.GetProperty("clearedWorkspace").GetRawText().ShouldBe("false");
        second.GetProperty("forgotLearned").GetRawText().ShouldBe("true");
        second.GetProperty("messages").GetRawText().ShouldBe("2");
        second.GetProperty("turns").GetRawText().ShouldBe("11");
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
