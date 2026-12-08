using System.Text.Json;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class MessageAlertTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<(Guid RoomId, Guid ThreadId)> OpenDirectAsync(Guid caller, Guid peer)
    {
        var dmRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(caller);
            s.Post.Url($"/api/people/{peer}/direct-room");
            s.StatusCodeShouldBe(200);
        });
        var roomId = JsonDocument.Parse(await dmRes.ReadAsTextAsync()).RootElement.GetProperty("roomId").GetGuid();

        var mainRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(caller);
            s.Post.Url($"/api/rooms/{roomId}/main-thread");
            s.StatusCodeShouldBe(200);
        });
        var threadId = (await mainRes.ReadAsJsonAsync<MainThreadOpened>())!.ThreadId;
        return (roomId, threadId);
    }

    [Fact]
    public async Task dm_message_sends_message_alert_to_connected_recipient_not_viewing_thread_and_skips_sender_and_outsider()
    {
        var fam = await f.FamilyAsync();
        var (dmRoomId, dmThreadId) = await OpenDirectAsync(fam.Jeff, fam.Amanda);

        await using var amandaHub = await HubClient.ConnectAsync(f, fam.Amanda, includeAlerts: true);
        await using var jeffHub = await HubClient.ConnectAsync(f, fam.Jeff, includeAlerts: true);
        await using var gusHub = await HubClient.ConnectAsync(f, fam.Gus, includeAlerts: true);

        await f.PostAndWaitAsync(fam.Jeff, dmThreadId, "Hey Amanda, check this out!");

        var alert = await amandaHub.WaitForAsync((n, p) =>
            n == ChatHub.MessageAlert && p.GetProperty("threadId").GetGuid() == dmThreadId);

        alert.GetProperty("roomId").GetGuid().ShouldBe(dmRoomId);
        alert.GetProperty("roomKind").GetString().ShouldBe("Direct");
        alert.GetProperty("authorName").GetString().ShouldBe("Jeff");
        alert.GetProperty("title").GetString().ShouldBe("Jeff");
        alert.GetProperty("preview").GetString().ShouldBe("Hey Amanda, check this out!");
        alert.GetProperty("notify").GetBoolean().ShouldBeTrue();

        await HubClient.SentinelAsync(f, jeffHub, gusHub);
        jeffHub.Received.ShouldNotContain(e => e.Name == ChatHub.MessageAlert);
        gusHub.Received.ShouldNotContain(e => e.Name == ChatHub.MessageAlert);
    }

    [Fact]
    public async Task active_viewer_joined_to_thread_receives_messagePosted_and_no_messageAlert()
    {
        var fam = await f.FamilyAsync();
        var (_, dmThreadId) = await OpenDirectAsync(fam.Jeff, fam.Amanda);

        await using var amandaHub = await HubClient.ConnectAsync(f, fam.Amanda, includeAlerts: true);
        await amandaHub.JoinAsync(dmThreadId);

        await f.PostAndWaitAsync(fam.Jeff, dmThreadId, "Live message while open");

        await amandaHub.WaitForAsync((n, p) =>
            n == "messagePosted" && p.GetProperty("threadId").GetGuid() == dmThreadId);
        await HubClient.SentinelAsync(f, dmThreadId, amandaHub);
        amandaHub.Received.ShouldNotContain(e => e.Name == ChatHub.MessageAlert);
    }

    [Fact]
    public async Task muted_and_mentions_only_rooms_set_notify_flag_appropriately()
    {
        var fam = await f.FamilyAsync();
        await using var jeffHub = await HubClient.ConnectAsync(f, fam.Jeff, includeAlerts: true);

        // Mute the shared room for Jeff -> badge still updates (messageAlert arrives) with notify: false.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { level = "Muted" }).ToUrl($"/api/rooms/{fam.G}/mute");
            s.StatusCodeShouldBe(204);
        });

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "Quiet update in muted room");
        var mutedAlert = await jeffHub.WaitForAsync((n, p) =>
            n == ChatHub.MessageAlert && p.GetProperty("preview").GetString()!.Contains("Quiet update", StringComparison.Ordinal));
        mutedAlert.GetProperty("notify").GetBoolean().ShouldBeFalse();

        // Switch room to MentionsOnly -> plain message has notify: false, @Jeff has notify: true.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { level = "MentionsOnly" }).ToUrl($"/api/rooms/{fam.G}/mute");
            s.StatusCodeShouldBe(204);
        });

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "Plain chatter");
        var plainAlert = await jeffHub.WaitForAsync((n, p) =>
            n == ChatHub.MessageAlert && p.GetProperty("preview").GetString()!.Contains("Plain chatter", StringComparison.Ordinal));
        plainAlert.GetProperty("notify").GetBoolean().ShouldBeFalse();

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "Hey @Jeff please review");
        var mentionAlert = await jeffHub.WaitForAsync((n, p) =>
            n == ChatHub.MessageAlert && p.GetProperty("preview").GetString()!.Contains("please review", StringComparison.Ordinal));
        mentionAlert.GetProperty("notify").GetBoolean().ShouldBeTrue();
        mentionAlert.GetProperty("title").GetString()!.ShouldContain("Amanda mentioned you in");
    }
}
