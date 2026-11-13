using System.Text.Json;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Web.Chat;
using Npgsql;
using Wolverine.Tracking;
using static Meshstead.Web.Tests.ListTestData;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// The managing gate hands a room only to someone allowed to manage it, and a room being deleted is gone to both gates. A
/// deleted chat's content is in no table.
/// </summary>
[Collection("meshstead")]
public class LifecycleLeakTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Person> PersonAsync(Guid id)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<Person>(id))!;
    }

    private async Task<(RoomGate Gate, Room? Room)> ManagedAsync(Guid room, Guid caller)
    {
        await using var q = f.Query();
        return await q.ManagedRoomAsync(room, await PersonAsync(caller), CancellationToken.None);
    }

    private async Task<Room?> MemberAsync(Guid room, Guid caller)
    {
        await using var q = f.Query();
        return await q.MemberRoomAsync(room, await PersonAsync(caller), CancellationToken.None);
    }

    [Fact]
    public async Task the_managed_gate_returns_no_room_to_a_member_or_an_outsider()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var owner = (await f.AddPersonAsync(admin, "Owner")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;
        await f.CreateAgentAsync(admin);
        var room = await f.CreateSharedRoomAsync(owner, "Room", [member], ["jules"]);

        var forMember = await ManagedAsync(room, member);
        forMember.Gate.ShouldBe(RoomGate.Forbidden);
        forMember.Room.ShouldBeNull();
        var forOutsider = await ManagedAsync(room, outsider);
        forOutsider.Gate.ShouldBe(RoomGate.NotFound);
        forOutsider.Room.ShouldBeNull();
        var forNobody = await ManagedAsync(Guid.NewGuid(), admin);
        forNobody.Gate.ShouldBe(RoomGate.NotFound);
        forNobody.Room.ShouldBeNull();

        // Control: the owner, and an admin who is not in the room, are handed it.
        var forOwner = await ManagedAsync(room, owner);
        forOwner.Gate.ShouldBe(RoomGate.Allowed);
        forOwner.Room.ShouldNotBeNull().Id.ShouldBe(room);
        var forAdmin = await ManagedAsync(room, admin);
        forAdmin.Gate.ShouldBe(RoomGate.Allowed);
        forAdmin.Room.ShouldNotBeNull().People.ShouldNotContain(admin);
    }

    [Fact]
    public async Task a_room_being_deleted_is_gone_to_both_gates_and_both_lists()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var owner = (await f.AddPersonAsync(admin, "Owner")).PersonId;
        await f.CreateAgentAsync(admin);
        var room = await f.CreateSharedRoomAsync(owner, "Room", [admin], ["jules"]);

        // Control: before, both gates and both lists have it.
        (await MemberAsync(room, owner)).ShouldNotBeNull();
        (await ManagedAsync(room, owner)).Gate.ShouldBe(RoomGate.Allowed);
        (await ListedAsync(owner, "/api/rooms")).ShouldContain(room);
        (await ListedAsync(admin, "/api/admin/rooms")).ShouldContain(room);

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var r = (await session.LoadAsync<Room>(room))!;
            r.DeletingAt = f.Clock.GetUtcNow();
            session.Store(r);
            await session.SaveChangesAsync();
        }

        (await MemberAsync(room, owner)).ShouldBeNull();
        (await MemberAsync(room, admin)).ShouldBeNull();
        (await ManagedAsync(room, owner)).ShouldBe((RoomGate.NotFound, null));
        (await ManagedAsync(room, admin)).ShouldBe((RoomGate.NotFound, null));
        (await ListedAsync(owner, "/api/rooms")).ShouldNotContain(room);
        (await ListedAsync(admin, "/api/admin/rooms")).ShouldNotContain(room);
    }

    /// <summary>Rows of every Marten document table, and of the event table, whose JSON holds <paramref name="marker"/>.</summary>
    private async Task<long> RowsHoldingAsync(string marker)
    {
        var schema = f.Host.DocumentStore().Options.DatabaseSchemaName;
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand(
            "select table_name from information_schema.tables where table_schema = @schema and (table_name like 'mt_doc_%' or table_name = 'mt_events')", connection))
        {
            list.Parameters.AddWithValue("schema", schema);
            await using var reader = await list.ExecuteReaderAsync();
            while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        }
        tables.ShouldContain("mt_events");
        tables.Count.ShouldBeGreaterThan(10, "the scan must see the document tables, or it passes by matching nothing");

        long total = 0;
        foreach (var table in tables)
        {
            await using var count = new NpgsqlCommand($"select count(*) from \"{schema}\".\"{table}\" where data::text like @marker", connection);
            count.Parameters.AddWithValue("marker", $"%{marker}%");
            total += (long)(await count.ExecuteScalarAsync())!;
        }
        return total;
    }

    [Fact]
    public async Task a_deleted_chats_content_is_in_no_table()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        await f.CreateAgentAsync(admin);
        var room = await f.CreateSharedRoomAsync(admin, "Room", [admin, member], ["jules"]);
        var thread = await f.StartThreadAsync(member, room);
        var marker = "marker-" + Guid.NewGuid().ToString("N");
        await f.SeedMessageAsync(thread, member, $"the text {marker} here");

        // Control: before the delete, the event and its message record hold it.
        (await RowsHoldingAsync(marker)).ShouldBeGreaterThanOrEqualTo(2);

        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s => { s.AsPerson(member); s.Delete.Url($"/api/threads/{thread}"); s.StatusCodeShouldBe(202); })));

        (await RowsHoldingAsync(marker)).ShouldBe(0);
    }

    [Fact]
    public async Task a_deleted_rooms_content_is_in_no_table()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        await f.CreateAgentAsync(admin);
        var marker = "marker-" + Guid.NewGuid().ToString("N");
        var room = await f.CreateSharedRoomAsync(admin, $"name {marker}", [admin, member], ["jules"]);
        var first = await f.StartThreadAsync(member, room, $"title {marker}");
        var second = await f.StartThreadAsync(admin, room);
        await f.SeedMessageAsync(first, member, $"the text {marker} here");
        await f.SeedMessageAsync(second, admin, "another chat");
        await f.SeedListAsync(await f.OrgOfAsync(admin), $"room:{room}", $"list {marker}", admin, $"item {marker}");

        // Control: before the delete, the room, a chat's title, its event and its message record, and the list hold it.
        (await RowsHoldingAsync(marker)).ShouldBeGreaterThanOrEqualTo(6);

        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s => { s.AsPerson(admin); s.Delete.Url($"/api/rooms/{room}"); s.StatusCodeShouldBe(202); })));

        (await RowsHoldingAsync(marker)).ShouldBe(0);
    }

    [Fact]
    public async Task a_list_in_a_room_being_deleted_is_not_visible_to_a_members_turn_elsewhere()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var k = await f.CreateSharedRoomAsync(fam.Jeff, "Planning", [fam.Jeff, fam.Amanda], ["jules"]);
        await f.SeedListAsync(org, $"room:{k}", "Plans", fam.Jeff, "surprise party");
        var pa = await f.PrivateRoomAsync(fam.Amanda);
        var amandaAlone = new Where(org, pa, fam.Amanda, [fam.Amanda]);
        var read = System.Text.Json.JsonSerializer.Serialize(new { name = "Plans" });

        // Control: before the delete, a turn in her private room reads the list.
        var before = await f.ExecutedListAsync(amandaAlone.ListCall("list_read", read));
        before.Outcome.ShouldBe(ToolOutcome.Succeeded);
        before.Content.ShouldContain("surprise party");

        // The room is marked and its erase has not reached its lists yet.
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var r = (await session.LoadAsync<Room>(k))!;
            r.DeletingAt = f.Clock.GetUtcNow();
            session.Store(r);
            await session.SaveChangesAsync();
        }

        var after = await f.ExecutedListAsync(amandaAlone.ListCall("list_read", read));
        after.Outcome.ShouldBe(ToolOutcome.Failed);
        after.Content.ShouldNotContain("surprise party");
        var all = await f.ExecutedListAsync(amandaAlone.ListCall("list_read", "{}"));
        all.Content.ShouldNotContain("surprise party");
        all.Content.ShouldNotContain("other list");
    }

    [Fact]
    public async Task the_download_decides_per_viewer_against_the_org_now()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        await f.CreateAgentAsync(admin);
        var room = await f.CreateSharedRoomAsync(admin, "Room", [admin, member], ["jules"]);
        var thread = await f.StartThreadAsync(admin, room, "Chat");
        await f.SeedFileAsync(thread, $"room:{room}", SeedFile.Text("kept for the room", "notes.txt"));
        var urls = new[] { $"/api/rooms/{room}/download", $"/api/threads/{thread}/download", $"/api/rooms/{room}/loss", $"/api/threads/{thread}/loss" };

        async Task<int> StatusAsync(string url) =>
            (await f.Host.Scenario(s => { s.AsPerson(member); s.Get.Url(url); s.IgnoreStatusCode(); })).Status();

        // Control: while they are in the room, the files were shared with them and every route answers.
        foreach (var url in urls) (await StatusAsync(url)).ShouldBe(200, url);

        // Taken out of the room after the files were shared: the same four requests, now answered as if nothing were there.
        await f.SetRoomPeopleAsync(admin, room, admin);
        foreach (var url in urls) (await StatusAsync(url)).ShouldBe(404, url);
    }

    private async Task<List<Guid>> ListedAsync(Guid caller, string url)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(caller); s.Get.Url(url); s.StatusCodeShouldBe(200); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetGuid()).ToList();
    }
}
