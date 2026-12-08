using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class RenameThreadTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task RenameAsync(Guid person, Guid threadId, string? title, int expect = 204) =>
        f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Put.Json(new { title }).ToUrl($"/api/threads/{threadId}/title");
            s.StatusCodeShouldBe(expect);
        });

    [Fact]
    public async Task member_can_rename_thread_and_room_members_receive_thread_changed_notice()
    {
        var fam = await f.FamilyAsync();
        await using var amandaHub = await HubClient.ConnectAsync(f, fam.Amanda);

        await RenameAsync(fam.Jeff, fam.GThread, "  Renamed shared thread  ");

        var notice = await amandaHub.WaitForAsync((name, p) =>
            name == HubRoomNotifier.ThreadChanged && p.GetProperty("threadId").GetGuid() == fam.GThread);
        notice.GetProperty("roomId").GetGuid().ShouldBe(fam.G);

        var threads = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/rooms/{fam.G}/threads");
        })).ReadAsJson<List<ThreadView>>()!;
        threads.Single(t => t.Id == fam.GThread).Title.ShouldBe("Renamed shared thread");

        // Private room thread can also be renamed by its member.
        await RenameAsync(fam.Jeff, fam.PJThread, "My private topic");
        var privateThreads = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/rooms/{fam.PJ}/threads");
        })).ReadAsJson<List<ThreadView>>()!;
        privateThreads.Single(t => t.Id == fam.PJThread).Title.ShouldBe("My private topic");
    }

    [Fact]
    public async Task renaming_to_same_title_is_idempotent_without_appending_duplicate_event()
    {
        var fam = await f.FamilyAsync();
        await RenameAsync(fam.Jeff, fam.GThread, "Sprint planning");
        await RenameAsync(fam.Jeff, fam.GThread, "  Sprint planning  ");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<ThreadRenamed>().ShouldHaveSingleItem().Title.ShouldBe("Sprint planning");
    }

    [Fact]
    public async Task rename_refuses_outsider_blank_or_long_title_archived_room_and_main_thread()
    {
        var fam = await f.FamilyAsync();

        // Outsider receives 404.
        await RenameAsync(fam.Gus, fam.GThread, "Nope", expect: 404);

        // Blank or > 200 chars receives 400.
        await RenameAsync(fam.Jeff, fam.GThread, "   ", expect: 400);
        await RenameAsync(fam.Jeff, fam.GThread, new string('x', 201), expect: 400);

        // Shared room main thread receives 409.
        var mainRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/rooms/{fam.G}/main-thread");
            s.StatusCodeShouldBe(200);
        });
        var mainId = (await mainRes.ReadAsJsonAsync<MainThreadOpened>())!.ThreadId;
        await RenameAsync(fam.Jeff, mainId, "Main rename", expect: 409);

        // Archived room receives 409.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/rooms/{fam.G}/archive");
            s.StatusCodeShouldBe(204);
        });
        await RenameAsync(fam.Jeff, fam.GThread, "Archived rename", expect: 409);
    }
}
