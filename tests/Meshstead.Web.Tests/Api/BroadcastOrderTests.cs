using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A page appends the messages it is sent in the order they arrive, so people's messages must be broadcast in the order they
/// were posted. Their broadcasts run one at a time, on their own queue (<see cref="BroadcastMessageHandler.Queue"/>); a default
/// local queue runs messages side by side, and the later of two quick posts can then reach the page first.
/// </summary>
[Collection("meshstead")]
public class BroadcastOrderTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const int Count = 30;

    /// <summary>The ids of every messagePosted the client has had, in the order it had them.</summary>
    private static List<Guid> Posted(HubClient client) =>
        [.. client.Received.Where(r => r.Name == "messagePosted").Select(r => r.Payload.GetProperty("messageId").GetGuid())];

    private static async Task UntilAllArrivedAsync(HubClient client, IReadOnlyCollection<Guid> ids)
    {
        foreach (var id in ids) await client.WaitForAsync((n, p) => n == "messagePosted" && p.GetProperty("messageId").GetGuid() == id);
    }

    [Fact]
    public async Task broadcasts_sent_in_quick_succession_reach_a_page_in_the_order_they_were_sent()
    {
        var fam = await f.FamilyAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < Count; i++) ids.Add(await f.SeedMessageAsync(fam.GThread, fam.Jeff, $"message {i:00}"));
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);
        await amanda.JoinAsync(fam.GThread);

        // As the outbox sends them after each post's commit: one after another, as fast as they come.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async bus =>
        {
            foreach (var id in ids) await bus.PublishAsync(new BroadcastMessage(id));
        }));
        await UntilAllArrivedAsync(amanda, ids);

        Posted(amanda).ShouldBe(ids);
    }

    [Fact]
    public async Task messages_posted_one_after_another_reach_a_page_in_the_order_they_were_posted()
    {
        var fam = await f.FamilyAsync();
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);
        await amanda.JoinAsync(fam.GThread);

        // Each post's broadcast is sent before its answer comes back, so each is sent before the next post starts.
        for (var i = 0; i < Count; i++)
        {
            var text = $"message {i:00}";
            await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Post.Json(new { text }).ToUrl($"/api/threads/{fam.GThread}/messages"); s.StatusCodeShouldBe(202); });
        }
        // In the thread's order, which is the order they were posted in.
        var ids = (await f.MessagesAsync(fam.Jeff, fam.GThread)).Where(m => m.GetProperty("authorId").GetString() == fam.Jeff.ToString())
            .Select(m => m.GetProperty("messageId").GetGuid()).ToList();
        ids.Count.ShouldBe(Count);
        await UntilAllArrivedAsync(amanda, ids);

        Posted(amanda).Where(ids.Contains).ShouldBe(ids);
    }

    [Fact]
    public void broadcasts_have_a_durable_queue_of_their_own_that_runs_one_at_a_time()
    {
        var runtime = f.Host.GetRuntime();
        var destination = runtime.RoutingFor(typeof(BroadcastMessage)).RouteForPublish(new BroadcastMessage(Guid.NewGuid()), null)
            .ShouldHaveSingleItem().Destination.ShouldNotBeNull();
        destination.ToString().ShouldBe($"local://{BroadcastMessageHandler.Queue}/");

        var queue = runtime.Endpoints.EndpointFor(destination).ShouldNotBeNull();
        queue.MaxDegreeOfParallelism.ShouldBe(1);
        queue.Mode.ShouldBe(EndpointMode.Durable);
    }
}
