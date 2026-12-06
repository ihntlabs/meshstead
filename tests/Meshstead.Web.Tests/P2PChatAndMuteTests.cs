using Alba;
using Marten;
using Meshstead.Delivery;
using Meshstead.Identity;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Meshstead.Web.Tests.Api;
using Meshstead.Web.Tests.Delivery;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests;

[Collection("meshstead")]
public class P2PChatAndMuteTests(MeshsteadFixture f) : IAsyncLifetime
{
    private const string DummyP256dh = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8";
    private const string DummyAuth = "tBHItJI5svbpez7KI4CCXg";

    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task EnsureLoginAsync(Guid personId, string userName)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
        if (await users.FindByIdAsync(personId.ToString()) is not null) return;
        var user = new MeshsteadUser { Id = personId, PersonId = personId, UserName = userName };
        (await users.CreateAsync(user, "correct horse battery")).Succeeded.ShouldBeTrue();
    }

    private async Task RegisterDeviceAsync(Guid personId, string endpoint)
    {
        await f.Host.Scenario(s =>
        {
            s.AsPerson(personId);
            s.Post.Json(new { endpoint, p256dh = DummyP256dh, auth = DummyAuth, label = "Test Device" }).ToUrl("/api/me/push/devices");
            s.StatusCodeShouldBe(200);
        });
    }

    private async Task<IReadOnlyList<RoomView>> ListRoomsAsync(Guid personId)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(personId);
            s.Get.Url("/api/rooms");
            s.StatusCodeShouldBe(200);
        });
        return (await r.ReadAsJsonAsync<List<RoomView>>())!;
    }

    private async Task<IReadOnlyList<ThreadView>> ListThreadsAsync(Guid personId, Guid roomId)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(personId);
            s.Get.Url($"/api/rooms/{roomId}/threads");
            s.StatusCodeShouldBe(200);
        });
        return (await r.ReadAsJsonAsync<List<ThreadView>>())!;
    }

    [Fact]
    public async Task unread_badges_and_read_cursors_track_messages_and_enforce_membership()
    {
        var fam = await f.FamilyAsync(provider: "fake");

        // Jeff posts a message in the shared room thread.
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "Hey Amanda, check this out");

        // Amanda sees unread badge on the room and thread.
        var amandaRooms = await ListRoomsAsync(fam.Amanda);
        var sharedRoom = amandaRooms.Single(r => r.Id == fam.G);
        sharedRoom.UnreadCount.ShouldBe(1);

        var amandaThreads = await ListThreadsAsync(fam.Amanda, fam.G);
        var threadView = amandaThreads.Single(t => t.Id == fam.GThread);
        threadView.HasUnread.ShouldBeTrue();
        threadView.LastMessageAt.ShouldNotBeNull();

        // Non-member cannot mark thread read (404).
        var outsider = (await f.AddPersonAsync(fam.Jeff, "Outsider")).PersonId;
        await f.Host.Scenario(s =>
        {
            s.AsPerson(outsider);
            s.Put.Json(new { }).ToUrl($"/api/threads/{fam.GThread}/read");
            s.StatusCodeShouldBe(404);
        });

        // Amanda marks the thread read -> 204, unread clears.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Put.Json(new { }).ToUrl($"/api/threads/{fam.GThread}/read");
            s.StatusCodeShouldBe(204);
        });

        (await ListRoomsAsync(fam.Amanda)).Single(r => r.Id == fam.G).UnreadCount.ShouldBe(0);
        (await ListThreadsAsync(fam.Amanda, fam.G)).Single(t => t.Id == fam.GThread).HasUnread.ShouldBeFalse();
    }

    [Fact]
    public async Task mute_preferences_persist_validate_and_enforce_delivery_with_expiry()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await EnsureLoginAsync(fam.Amanda, "amanda");
        await RegisterDeviceAsync(fam.Amanda, "https://fcm.googleapis.com/fcm/send/amanda-1");

        // Invalid mute payloads return 400.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Put.Json(new { level = "All", durationMinutes = 0 }).ToUrl($"/api/threads/{fam.GThread}/mute");
            s.StatusCodeShouldBe(400);
        });

        // Non-member cannot mute room or thread (404).
        var outsider = (await f.AddPersonAsync(fam.Jeff, "Outsider")).PersonId;
        await f.Host.Scenario(s =>
        {
            s.AsPerson(outsider);
            s.Put.Json(new { level = "Muted" }).ToUrl($"/api/rooms/{fam.G}/mute");
            s.StatusCodeShouldBe(404);
        });

        // Room mute: MentionsOnly suppresses PersonMessage, delivers PersonMention.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Put.Json(new { level = "MentionsOnly" }).ToUrl($"/api/rooms/{fam.G}/mute");
            s.StatusCodeShouldBe(204);
        });

        var roomView = (await ListRoomsAsync(fam.Amanda)).Single(r => r.Id == fam.G);
        roomView.NotificationLevel.ShouldBe(NotificationLevel.MentionsOnly);
        roomView.MutedUntil.ShouldBeNull();

        var pushTransport = f.WebPush;
        pushTransport.Reset();

        // Unmentioned message -> PersonMessage -> suppressed under MentionsOnly.
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "General update for the room");
        pushTransport.Sent.ShouldBeEmpty();

        // @Amanda mention -> PersonMention -> delivered under MentionsOnly.
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "Hey @Amanda please review");
        pushTransport.Sent.Count.ShouldBe(1);

        // Timed thread mute (30 min): suppresses even @mentions until expiry.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Put.Json(new { level = "Muted", durationMinutes = 30 }).ToUrl($"/api/threads/{fam.GThread}/mute");
            s.StatusCodeShouldBe(204);
        });

        var threadView = (await ListThreadsAsync(fam.Amanda, fam.G)).Single(t => t.Id == fam.GThread);
        threadView.NotificationLevel.ShouldBe(NotificationLevel.Muted);
        threadView.MutedUntil.ShouldNotBeNull();

        pushTransport.Reset();
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@Amanda urgent ping while muted");
        pushTransport.Sent.ShouldBeEmpty();

        // Advance clock past 30 minutes: timed thread mute expires (reverts to room's MentionsOnly).
        f.Clock.Advance(TimeSpan.FromMinutes(31));
        var expiredThreadView = (await ListThreadsAsync(fam.Amanda, fam.G)).Single(t => t.Id == fam.GThread);
        expiredThreadView.NotificationLevel.ShouldBe(NotificationLevel.All);
        expiredThreadView.MutedUntil.ShouldBeNull();

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@Amanda ping after mute expired");
        pushTransport.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task direct_rooms_are_deterministic_display_other_person_and_excluded_from_admin()
    {
        var fam = await f.FamilyAsync(provider: "fake");

        // Deterministic ID regardless of order.
        Room.DirectRoomId(new PersonId(fam.Jeff), new PersonId(fam.Amanda))
            .ShouldBe(Room.DirectRoomId(new PersonId(fam.Amanda), new PersonId(fam.Jeff)));

        // Self-DM -> 400.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/people/{fam.Jeff}/direct-room");
            s.StatusCodeShouldBe(400);
        });

        // Cross-org DM -> 404.
        var outsider = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new Person { Id = outsider, OrgId = Guid.NewGuid(), DisplayName = "Outsider", Role = OrgRole.Member });
            await s.SaveChangesAsync();
        }
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/people/{outsider}/direct-room");
            s.StatusCodeShouldBe(404);
        });

        // Jeff opens DM with Amanda -> 200 { id }.
        var r1 = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/people/{fam.Amanda}/direct-room");
            s.StatusCodeShouldBe(200);
        });
        var created1 = (await r1.ReadAsJsonAsync<RoomCreated>())!;

        // Amanda opens DM with Jeff -> same room id.
        var r2 = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Url($"/api/people/{fam.Jeff}/direct-room");
            s.StatusCodeShouldBe(200);
        });
        var created2 = (await r2.ReadAsJsonAsync<RoomCreated>())!;
        created2.RoomId.ShouldBe(created1.RoomId);

        // RoomView shows the other person's DisplayName for each participant.
        var jeffDirect = (await ListRoomsAsync(fam.Jeff)).Single(r => r.Id == created1.RoomId);
        jeffDirect.Kind.ShouldBe(RoomKind.Direct);
        jeffDirect.Name.ShouldBe("Amanda");

        var amandaDirect = (await ListRoomsAsync(fam.Amanda)).Single(r => r.Id == created1.RoomId);
        amandaDirect.Kind.ShouldBe(RoomKind.Direct);
        amandaDirect.Name.ShouldBe("Jeff");

        // Excluded from admin room management endpoints.
        var adminRoomsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/rooms");
            s.StatusCodeShouldBe(200);
        });
        var adminRooms = (await adminRoomsRes.ReadAsJsonAsync<List<RoomView>>())!;
        adminRooms.ShouldNotContain(r => r.Id == created1.RoomId);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { name = "Renamed" }).ToUrl($"/api/rooms/{created1.RoomId}/name");
            s.StatusCodeShouldBe(404);
        });

        // Start a thread in the direct room and post a message -> PersonMessage notification for Amanda.
        var dmThread = await f.StartThreadAsync(fam.Jeff, created1.RoomId, "DM chat");
        await EnsureLoginAsync(fam.Amanda, "amanda");
        await RegisterDeviceAsync(fam.Amanda, "https://fcm.googleapis.com/fcm/send/amanda-dm");
        var pushTransport = f.WebPush;
        pushTransport.Reset();

        await f.PostAndWaitAsync(fam.Jeff, dmThread, "Hey in DM");
        pushTransport.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task main_thread_endpoint_opens_deterministic_channel_for_shared_and_direct_rooms_and_protects_it()
    {
        var fam = await f.FamilyAsync();
        var shared = fam.G;

        // Shared room: first call creates deterministic MainThreadId; second call is idempotent.
        var s1 = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/rooms/{shared}/main-thread");
            s.StatusCodeShouldBe(200);
        });
        var opened1 = (await s1.ReadAsJsonAsync<MainThreadOpened>())!;
        opened1.ThreadId.ShouldBe(Room.MainThreadIdFor(shared));

        var s2 = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Url($"/api/rooms/{shared}/main-thread");
            s.StatusCodeShouldBe(200);
        });
        var opened2 = (await s2.ReadAsJsonAsync<MainThreadOpened>())!;
        opened2.ThreadId.ShouldBe(opened1.ThreadId);

        // RoomView exposes MainThreadId and ThreadView marks IsMain=true, CanDelete=false.
        var sharedView = (await ListRoomsAsync(fam.Jeff)).Single(r => r.Id == shared);
        sharedView.MainThreadId.ShouldBe(opened1.ThreadId);

        var threadsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/rooms/{shared}/threads");
            s.StatusCodeShouldBe(200);
        });
        var threads = (await threadsRes.ReadAsJsonAsync<List<ThreadView>>())!;
        var mainThread = threads.Single(t => t.Id == opened1.ThreadId);
        mainThread.IsMain.ShouldBeTrue();
        mainThread.CanDelete.ShouldBeFalse();

        // Direct room: main thread works identically.
        var dmRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/people/{fam.Amanda}/direct-room");
            s.StatusCodeShouldBe(200);
        });
        var dmRoom = (await dmRes.ReadAsJsonAsync<RoomCreated>())!;
        var dmMainRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/rooms/{dmRoom.RoomId}/main-thread");
            s.StatusCodeShouldBe(200);
        });
        var dmMain = (await dmMainRes.ReadAsJsonAsync<MainThreadOpened>())!;
        dmMain.ThreadId.ShouldBe(Room.MainThreadIdFor(dmRoom.RoomId));

        // Main thread cannot be deleted or hidden individually.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Delete.Url($"/api/threads/{opened1.ThreadId}");
            s.StatusCodeShouldBe(400);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Url($"/api/threads/{opened1.ThreadId}/hidden");
            s.StatusCodeShouldBe(400);
        });

        // Private room refuses main-thread with 400.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/rooms/{fam.PJ}/main-thread");
            s.StatusCodeShouldBe(400);
        });
    }
}
