using Meshstead.Messages;
using Meshstead.Turns;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Runtime.Partitioning;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A page appends the messages it is sent in the order they arrive, so people's messages must be broadcast in the order they
/// were posted. One thread's broadcasts run one at a time, on queues partitioned by thread (<see cref="BroadcastMessageHandler.Queue"/>);
/// a plain local queue runs messages side by side, and the later of two quick posts can then reach the page first.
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
            foreach (var id in ids) await bus.PublishAsync(new BroadcastMessage(id, fam.GThread));
        }));
        await UntilAllArrivedAsync(amanda, ids);

        Posted(amanda).ShouldBe(ids);
    }

    /// <summary>
    /// End to end, through the post's outbox. An illustration, not a proof: on a parallel queue it fails only in some runs (about
    /// half on one machine, none in five on another), because each post's whole request gives its broadcast a head start. The
    /// test above and the configuration test below are what fail on the bug.
    /// </summary>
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
    public void broadcasts_are_partitioned_by_thread_over_durable_queues_that_keep_each_threads_order()
    {
        var runtime = f.Host.GetRuntime();
        var router = runtime.RoutingFor(typeof(BroadcastMessage));
        var route = router.Routes.ShouldHaveSingleItem().Describe();
        route.Description.ShouldBe("Partitioned");
        var queues = route.Partitions.Select(p => p.Endpoint.ToString()).ToList();
        queues.ShouldBe(Enumerable.Range(1, BroadcastMessageHandler.Queues).Select(i => $"local://{BroadcastMessageHandler.Queue}{i}/"));

        foreach (var uri in queues)
        {
            var queue = runtime.Endpoints.EndpointFor(new Uri(uri)).ShouldNotBeNull();
            queue.Mode.ShouldBe(EndpointMode.Durable);
            // Sorted into single-worker lanes by group id: one group's messages run one at a time, in arrival order.
            queue.GroupShardingSlotNumber.ShouldBe(PartitionSlots.Five);
        }

        // The group is the thread: every broadcast of one thread goes to the same queue, and different threads spread out.
        string QueueOf(Guid thread) =>
            router.RouteForPublish(new BroadcastMessage(Guid.NewGuid(), thread), null).ShouldHaveSingleItem().Destination!.ToString();
        var threads = Enumerable.Range(0, 40).Select(_ => Guid.NewGuid()).ToList();
        foreach (var thread in threads)
            Enumerable.Range(0, 10).Select(_ => QueueOf(thread)).Distinct().ShouldHaveSingleItem();
        threads.Select(QueueOf).Distinct().Count().ShouldBeGreaterThan(1);
    }

    [Fact]
    public async Task all_thread_broadcast_types_co_partition_to_same_queue_and_preserve_order()
    {
        var runtime = f.Host.GetRuntime();
        var thread = Guid.NewGuid();
        var msgId = Guid.NewGuid();

        string RouteOf(object message) =>
            runtime.RoutingFor(message.GetType()).RouteForPublish(message, null).ShouldHaveSingleItem().Destination!.ToString();

        var expectedQueue = RouteOf(new BroadcastMessage(msgId, thread));
        RouteOf(new BroadcastMessageEdited(msgId, thread)).ShouldBe(expectedQueue);
        RouteOf(new BroadcastMessageReactionsChanged(msgId, thread)).ShouldBe(expectedQueue);
        RouteOf(new BroadcastMessageDeleted(msgId, thread, Guid.NewGuid(), Guid.NewGuid(), "room:x")).ShouldBe(expectedQueue);

        // End-to-end ordering through the outbox: post then edit then react on one message arrive in order.
        var fam = await f.FamilyAsync();
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);
        await amanda.JoinAsync(fam.GThread);

        var postRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { text = "original" }).ToUrl($"/api/threads/{fam.GThread}/messages");
            s.StatusCodeShouldBe(202);
        });
        var postedId = (await f.MessagesAsync(fam.Jeff, fam.GThread)).Last().GetProperty("messageId").GetGuid();

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { text = "edited" }).ToUrl($"/api/threads/{fam.GThread}/messages/{postedId}");
            s.StatusCodeShouldBe(200);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { emoji = "👍" }).ToUrl($"/api/threads/{fam.GThread}/messages/{postedId}/reactions");
            s.StatusCodeShouldBe(200);
        });

        await amanda.WaitForAsync((n, p) => n == "messagePosted" && p.GetProperty("messageId").GetGuid() == postedId);
        await amanda.WaitForAsync((n, p) => n == "messageEdited" && p.GetProperty("messageId").GetGuid() == postedId);
        await amanda.WaitForAsync((n, p) => n == "messageReactionsChanged" && p.GetProperty("messageId").GetGuid() == postedId);

        var eventsForMsg = amanda.Received
            .Where(r => r.Payload.TryGetProperty("messageId", out var id) && id.GetGuid() == postedId)
            .Select(r => r.Name)
            .ToList();
        eventsForMsg.ShouldBe(["messagePosted", "messageEdited", "messageReactionsChanged"]);
    }
}
