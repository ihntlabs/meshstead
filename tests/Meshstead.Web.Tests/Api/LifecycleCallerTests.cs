using Marten;
using Wolverine.Tracking;
using Meshstead.Rooms;
using Meshstead.Web.Lifecycle;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The caller arrives on the Lifecycle routes Task 1.3 converted, through the registration in <c>Program.cs</c> (the caller
/// middleware): the endpoints take a <c>[NotBody] Person caller</c> and read no principal. Without the registration a chain that
/// takes one builds it blank (<c>new Person()</c>, empty ids): the owner would then be refused as a stranger, so the owner's rename
/// passing is what shows the middleware ran. The refusals carry the fixed RFC problem body (owner's default 1), on a write and on
/// every read that moved its gate into a <c>LoadAsync</c>.
/// </summary>
[Collection("meshstead")]
public class LifecycleCallerTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Org(Guid Admin, Guid Owner, Guid Member, Guid Outsider, Guid Room, Guid Thread);

    private async Task<Org> OrgAsync()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var owner = (await f.AddPersonAsync(admin, "Owner")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;
        await f.CreateAgentAsync(admin);
        var room = await f.CreateSharedRoomAsync(owner, "Room display name", [member], ["jules"]);
        var thread = await f.StartThreadAsync(owner, room, "Chat title");
        return new Org(admin, owner, member, outsider, room, thread);
    }

    [Fact]
    public async Task the_owners_rename_passes_and_a_members_is_refused_403_with_the_fixed_body()
    {
        var org = await OrgAsync();

        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Owner);
            s.Put.Json(new { name = "  Kitchen  " }).ToUrl($"/api/rooms/{org.Room}/name");
            s.StatusCodeShouldBe(204);
        });
        await using (var q = f.Query()) (await q.LoadAsync<Room>(org.Room))!.Name.ShouldBe("Kitchen", "the owner reached the endpoint as themselves");

        var refused = await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Member);
            s.Put.Json(new { name = "Taken over" }).ToUrl($"/api/rooms/{org.Room}/name");
            s.IgnoreStatusCode();
        });
        refused.Context.Response.StatusCode.ShouldBe(403);
        (await refused.ReadAsTextAsync()).ShouldBe(ProblemBodies.Forbidden);
        refused.Context.Response.ContentType.ShouldStartWith(ProblemBodies.ContentType);
        await using (var q = f.Query()) (await q.LoadAsync<Room>(org.Room))!.Name.ShouldBe("Kitchen");

        // The admin is not in the room and may still change it: the caller is the one signed in, not a room's person.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Admin);
            s.Put.Json(new { name = "Renamed by the admin" }).ToUrl($"/api/rooms/{org.Room}/name");
            s.StatusCodeShouldBe(204);
        });
    }

    public enum Read { Notices, RoomLoss, RoomDownload, ThreadLoss, ThreadDownload }

    private static string Url(Read read, Org org) => read switch
    {
        Read.Notices => $"/api/rooms/{org.Room}/notices",
        Read.RoomLoss => $"/api/rooms/{org.Room}/loss",
        Read.RoomDownload => $"/api/rooms/{org.Room}/download",
        Read.ThreadLoss => $"/api/threads/{org.Thread}/loss",
        _ => $"/api/threads/{org.Thread}/download",
    };

    [Theory]
    [InlineData(Read.Notices)]
    [InlineData(Read.RoomLoss)]
    [InlineData(Read.RoomDownload)]
    [InlineData(Read.ThreadLoss)]
    [InlineData(Read.ThreadDownload)]
    public async Task a_read_whose_gate_moved_into_its_loader_answers_a_member_and_refuses_an_outsider_with_the_fixed_404(Read read)
    {
        var org = await OrgAsync();

        var outsider = await f.Host.Scenario(s => { s.AsPerson(org.Outsider); s.Get.Url(Url(read, org)); s.IgnoreStatusCode(); });
        outsider.Context.Response.StatusCode.ShouldBe(404);
        (await outsider.ReadAsTextAsync()).ShouldBe(ProblemBodies.NotFound);
        outsider.Context.Response.ContentType.ShouldStartWith(ProblemBodies.ContentType);

        // Control: someone in the room is let through, as themselves.
        var member = await f.Host.Scenario(s => { s.AsPerson(org.Member); s.Get.Url(Url(read, org)); s.IgnoreStatusCode(); });
        member.Context.Response.StatusCode.ShouldBe(200);

        // An admin who is not in the room is not told what is in it either: reading is for the room's people.
        var admin = await f.Host.Scenario(s => { s.AsPerson(org.Admin); s.Get.Url(Url(read, org)); s.IgnoreStatusCode(); });
        admin.Context.Response.StatusCode.ShouldBe(404);
        (await admin.ReadAsTextAsync()).ShouldBe(ProblemBodies.NotFound);
    }

    [Fact]
    public async Task the_admin_chat_list_refuses_an_admin_a_private_room_with_the_fixed_404_and_lists_a_shared_one()
    {
        var org = await OrgAsync();
        var mine = await f.PrivateRoomAsync(org.Owner);

        var listed = await f.Host.Scenario(s => { s.AsPerson(org.Admin); s.Get.Url($"/api/admin/rooms/{org.Room}/threads"); s.StatusCodeShouldBe(200); });
        (await listed.ReadAsTextAsync()).ShouldContain(org.Thread.ToString());

        var refused = await f.Host.Scenario(s => { s.AsPerson(org.Admin); s.Get.Url($"/api/admin/rooms/{mine}/threads"); s.IgnoreStatusCode(); });
        refused.Context.Response.StatusCode.ShouldBe(404);
        (await refused.ReadAsTextAsync()).ShouldBe(ProblemBodies.NotFound);
    }

    /// <summary>
    /// The deletes answer 202 with the record and no <c>Location</c> header (a <c>TypedResults.Accepted((string?)null, view)</c>, not an
    /// <c>AcceptResponse</c>, which would stamp a Location and add a <c>url</c> to the body).
    /// </summary>
    [Fact]
    public async Task the_deletes_answer_202_with_the_record_and_no_location()
    {
        var org = await OrgAsync();

        // Tracked: the erase each delete sets going runs to its end inside the test, not into the next one.
        Alba.IScenarioResult? chat = null, room = null;
        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
            chat = await f.Host.Scenario(s => { s.AsPerson(org.Owner); s.Delete.Url($"/api/threads/{org.Thread}"); s.StatusCodeShouldBe(202); })));
        chat!.Context.Response.Headers.ContainsKey("Location").ShouldBeFalse();
        (await chat.ReadAsJsonAsync<ThreadDeletionView>()).ShouldNotBeNull().ThreadId.ShouldBe(org.Thread);
        (await chat.ReadAsTextAsync()).ShouldNotContain("\"url\"");

        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
            room = await f.Host.Scenario(s => { s.AsPerson(org.Owner); s.Delete.Url($"/api/rooms/{org.Room}"); s.StatusCodeShouldBe(202); })));
        room!.Context.Response.Headers.ContainsKey("Location").ShouldBeFalse();
        (await room.ReadAsJsonAsync<RoomDeletionView>()).ShouldNotBeNull().RoomId.ShouldBe(org.Room);
        (await room.ReadAsTextAsync()).ShouldNotContain("\"url\"");
    }

    [Fact]
    public async Task the_deleted_chats_total_is_the_signed_in_admins_org_alone()
    {
        var org = await OrgAsync();
        var orgId = await f.OrgOfAsync(org.Admin);
        var elsewhere = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new ThreadDeletion { Id = org.Thread, OrgId = orgId, RoomId = org.Room, RequestedBy = org.Owner, RequestedAt = f.Clock.GetUtcNow() });
            s.Insert(new ThreadDeletion { Id = Guid.NewGuid(), OrgId = elsewhere, RoomId = Guid.NewGuid(), RequestedBy = Guid.NewGuid(), RequestedAt = f.Clock.GetUtcNow() });
            await s.SaveChangesAsync();
        }

        var result = await f.Host.Scenario(s => { s.AsPerson(org.Admin); s.Get.Url("/api/admin/thread-deletions"); s.StatusCodeShouldBe(200); });
        var total = await result.ReadAsJsonAsync<ThreadDeletionTotal>();
        total.ShouldNotBeNull().Chats.ShouldBe(1, "the caller's org: the person the middleware loaded, not a blank one, and not the other org's record");
    }
}
