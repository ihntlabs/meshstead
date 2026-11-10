using System.Text.Json;
using Porchlight.Rooms;
using Wolverine.Tracking;

namespace Porchlight.Web.Tests.Api;

[Collection("porchlight")]
public class ListeningTests(PorchlightFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<JsonElement> ThreadAsync(Guid person, Guid room, Guid thread)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url($"/api/rooms/{room}/threads"); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.EnumerateArray().Single(t => t.GetProperty("id").GetGuid() == thread).Clone();
    }

    private Task SendAwayAsync(Guid person, Guid thread, string agent, int status) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Post.Url($"/api/threads/{thread}/agents/{agent}/send-away"); s.StatusCodeShouldBe(status); });

    [Fact]
    public async Task listening_agents_are_listed_with_expiry()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        (await ThreadAsync(fam.Jeff, fam.G, fam.GThread)).GetProperty("listening").GetArrayLength().ShouldBe(0);

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        var listening = (await ThreadAsync(fam.Amanda, fam.G, fam.GThread)).GetProperty("listening").EnumerateArray().ToList();
        listening.ShouldHaveSingleItem().GetProperty("agent").GetString().ShouldBe("jules");
        var reply = (await f.AgentMessagesAsync(fam.GThread)).Single();
        listening[0].GetProperty("expiresAt").GetDateTimeOffset().ShouldBe(reply.At.AddMinutes(60), TimeSpan.FromMilliseconds(1)); // the reply moved the clock
    }

    [Fact]
    public async Task send_away_ends_engagement_and_is_recorded()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        await SendAwayAsync(fam.Amanda, fam.GThread, "jules", 204);
        await SendAwayAsync(fam.Amanda, fam.GThread, "jules", 204); // already gone: still fine

        var ended = (await f.ThreadEventsAsync(fam.GThread)).OfType<AgentDisengaged>().ShouldHaveSingleItem();
        ended.Reason.ShouldBe(DisengageReason.Dismissed);
        ended.By.ShouldBe(fam.Amanda);
        (await ThreadAsync(fam.Jeff, fam.G, fam.GThread)).GetProperty("listening").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task non_member_cannot_send_away()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        await SendAwayAsync(fam.Gus, fam.GThread, "jules", 404);

        (await f.ThreadEventsAsync(fam.GThread)).OfType<AgentDisengaged>().ShouldBeEmpty();
    }

    [Fact]
    public async Task listening_change_is_pushed_to_room_members()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);
        await amanda.JoinAsync(fam.GThread);

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");
        var engaged = await amanda.WaitForAsync((n, p) => n == "listeningChanged" && p.GetProperty("listening").GetArrayLength() == 1);
        engaged.GetProperty("threadId").GetGuid().ShouldBe(fam.GThread);
        engaged.GetProperty("listening")[0].GetProperty("agent").GetString().ShouldBe("jules");

        amanda.Clear();
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(_ =>
            SendAwayAsync(fam.Jeff, fam.GThread, "jules", 204)));
        await amanda.WaitForAsync((n, p) => n == "listeningChanged" && p.GetProperty("listening").GetArrayLength() == 0);
    }
}
