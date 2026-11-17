using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Turns;
using Meshstead.Web.Chat;
using Wolverine.Tracking;
using static Meshstead.Web.Tests.ArtifactTestData;

namespace Meshstead.Web.Tests.Api;

/// <summary>A test client: every server event is recorded as (name, payload) in arrival order.</summary>
public sealed class HubClient : IAsyncDisposable
{
    public static readonly string[] Events = ["messagePosted", "turnStarted", "turnDelta", "turnCompleted", "turnFailed", "listeningChanged", "toolStarted", "toolFinished", "turnPart",
        "approvalRequested", "approvalResolved", "approvalDecidedForYou", "standingApprovalTakenBack", "roomChanged", "roomDeleted", "threadDeleted", "sentinel"];
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private readonly ConcurrentQueue<(string Name, JsonElement Payload)> _received = new();
    private readonly List<(Func<string, JsonElement, bool> Match, TaskCompletionSource<JsonElement> Tcs)> _waiters = [];
    private readonly Lock _lock = new();

    public required HubConnection Connection { get; init; }

    public IReadOnlyList<(string Name, JsonElement Payload)> Received => _received.ToList();

    public static async Task<HubClient> ConnectAsync(MeshsteadFixture f, Guid person)
    {
        var server = f.Host.Server;
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, "/hubs/chat"), o =>
            {
                o.Transports = HttpTransportType.LongPolling;
                o.HttpMessageHandlerFactory = _ => server.CreateHandler();
                o.Headers[TestAuthHandler.HeaderName] = person.ToString();
            })
            .Build();
        var client = new HubClient { Connection = connection };
        foreach (var name in Events)
            connection.On<JsonElement>(name, payload => client.Record(name, payload));
        await connection.StartAsync();
        return client;
    }

    private void Record(string name, JsonElement payload)
    {
        _received.Enqueue((name, payload));
        lock (_lock)
        {
            foreach (var w in _waiters.Where(w => w.Match(name, payload)).ToList())
            {
                w.Tcs.TrySetResult(payload);
                _waiters.Remove(w);
            }
        }
    }

    /// <summary>Completes when an event matching <paramref name="match"/> arrives (or has arrived).</summary>
    public Task<JsonElement> WaitForAsync(Func<string, JsonElement, bool> match)
    {
        lock (_lock)
        {
            foreach (var (name, payload) in _received)
                if (match(name, payload)) return Task.FromResult(payload);
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((match, tcs));
            return tcs.Task.WaitAsync(Wait);
        }
    }

    public Task JoinAsync(Guid thread) => Connection.InvokeAsync("JoinThread", thread);

    public void Clear() => _received.Clear();

    /// <summary>
    /// A fence for a negative: a sentinel sent to the thread's group after everything else. A connection's events arrive in
    /// the order they were sent, so once it reaches a client, anything sent to that client before has too, and what the
    /// client has not had by then it was never sent. Each client must still be in the group, or it never comes.
    /// </summary>
    public static Task SentinelAsync(MeshsteadFixture f, Guid thread, params HubClient[] clients) =>
        FenceAsync(f, clients, (hub, _, mark) => hub.Clients.Group(ChatHub.Group(thread)).SendAsync("sentinel", new { mark }));

    /// <summary>The same fence for clients in no thread's group (an outsider, or someone removed): each gets it on its own connection.</summary>
    public static Task SentinelAsync(MeshsteadFixture f, params HubClient[] clients) =>
        FenceAsync(f, clients, async (hub, all, mark) =>
        {
            foreach (var c in all) await hub.Clients.Client(c.Connection.ConnectionId!).SendAsync("sentinel", new { mark });
        });

    private static async Task FenceAsync(MeshsteadFixture f, HubClient[] clients, Func<IHubContext<ChatHub>, HubClient[], string, Task> send)
    {
        // Its own mark, so a second sentinel in one test is not answered by the first.
        var mark = Guid.NewGuid().ToString();
        await send(f.Host.Services.GetRequiredService<IHubContext<ChatHub>>(), clients, mark);
        foreach (var c in clients) await c.WaitForAsync((n, p) => n == "sentinel" && p.GetProperty("mark").GetString() == mark);
    }

    public async ValueTask DisposeAsync() => await Connection.DisposeAsync();
}

[Collection("meshstead")]
public class HubTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static bool Is(string name, JsonElement p, string expected, string? text = null) =>
        name == expected && (text is null || p.GetProperty("text").GetString() == text);

    private Task Post(Guid person, Guid thread, string text) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Post.Json(new { text }).ToUrl($"/api/threads/{thread}/messages"); s.StatusCodeShouldBe(202); });

    [Fact]
    public async Task member_receives_agent_reply_stream()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Reply = _ => "hello from jules";
        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff);
        await jeff.JoinAsync(fam.GThread);

        await Post(fam.Jeff, fam.GThread, "@jules hi");
        await jeff.WaitForAsync((n, _) => n == "turnCompleted");

        var events = jeff.Received.ToList();
        var started = events.FindIndex(e => e.Name == "turnStarted");
        var firstDelta = events.FindIndex(e => e.Name == "turnDelta");
        var reply = events.FindIndex(e => e.Name == "messagePosted" && e.Payload.GetProperty("authorKind").GetString() == "Agent");
        var completed = events.FindIndex(e => e.Name == "turnCompleted");

        started.ShouldBeGreaterThanOrEqualTo(0);
        firstDelta.ShouldBeGreaterThan(started);
        reply.ShouldBeGreaterThan(firstDelta);
        completed.ShouldBeGreaterThan(reply);

        var turnId = events[started].Payload.GetProperty("turnId").GetGuid();
        events[started].Payload.GetProperty("threadId").GetGuid().ShouldBe(fam.GThread);
        events[started].Payload.GetProperty("agent").GetString().ShouldBe("jules");
        events[firstDelta].Payload.GetProperty("turnId").GetGuid().ShouldBe(turnId);
        string.Concat(events.Where(e => e.Name == "turnDelta").Select(e => e.Payload.GetProperty("text").GetString())).ShouldBe("hello from jules");
        var posted = events[reply].Payload;
        posted.GetProperty("text").GetString().ShouldBe("hello from jules");
        posted.GetProperty("authorId").GetString().ShouldBe("jules");
        posted.GetProperty("authorName").GetString().ShouldBe("Jules");
        posted.GetProperty("threadId").GetGuid().ShouldBe(fam.GThread);
        posted.GetProperty("turnId").GetGuid().ShouldBe(turnId);
        events[completed].Payload.GetProperty("turnId").GetGuid().ShouldBe(turnId);
    }

    [Fact]
    public async Task person_message_is_broadcast_to_room_members()
    {
        var fam = await f.FamilyAsync();
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);
        await amanda.JoinAsync(fam.GThread);

        await Post(fam.Jeff, fam.GThread, "dinner at 6");

        var posted = await amanda.WaitForAsync((n, p) => Is(n, p, "messagePosted", "dinner at 6"));
        posted.GetProperty("authorKind").GetString().ShouldBe("Person");
        posted.GetProperty("authorId").GetString().ShouldBe(fam.Jeff.ToString());
        posted.GetProperty("authorName").GetString().ShouldBe("Jeff");
        posted.GetProperty("turnId").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task a_broadcast_of_a_message_that_is_gone_does_not_fail()
    {
        // The chat was erased between the post's commit and its broadcast: the message's record is gone, and there is nothing to tell.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(new BroadcastMessage(Guid.NewGuid(), Guid.NewGuid()));
    }

    [Fact]
    public async Task turn_failure_is_broadcast_with_a_clear_message()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.ThrowAfterChunks = 1;
        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff);
        await jeff.JoinAsync(fam.GThread);

        await Post(fam.Jeff, fam.GThread, "@jules hi");

        var failed = await jeff.WaitForAsync((n, _) => n == "turnFailed");
        failed.GetProperty("message").GetString().ShouldBe("Jules couldn't answer just now — try again.");
    }

    [Fact]
    public async Task turn_failure_detail_reaches_admins_only()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.ThrowAfterChunks = 1;
        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff);     // admin
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda); // member
        await jeff.JoinAsync(fam.GThread);
        await amanda.JoinAsync(fam.GThread);

        await Post(fam.Amanda, fam.GThread, "@jules hi");

        var toJeff = await jeff.WaitForAsync((n, _) => n == "turnFailed");
        var toAmanda = await amanda.WaitForAsync((n, _) => n == "turnFailed");
        toJeff.GetProperty("detail").GetString().ShouldNotBeNull().ShouldContain("fake provider exploded");
        toAmanda.GetProperty("message").GetString().ShouldBe("Jules couldn't answer just now — try again.");
        toAmanda.TryGetProperty("detail", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task non_member_cannot_join()
    {
        var fam = await f.FamilyAsync();
        await using var gus = await HubClient.ConnectAsync(f, fam.Gus);
        var e = await Should.ThrowAsync<HubException>(() => gus.JoinAsync(fam.GThread));
        e.Message.ShouldContain("not found");
        await Should.ThrowAsync<HubException>(() => gus.JoinAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task unauthenticated_cannot_connect()
    {
        var server = f.Host.Server;
        await using var anonymous = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, "/hubs/chat"), o =>
            {
                o.Transports = HttpTransportType.LongPolling;
                o.HttpMessageHandlerFactory = _ => server.CreateHandler();
            })
            .Build();
        await Should.ThrowAsync<HttpRequestException>(() => anonymous.StartAsync());
    }

    [Fact]
    public async Task removed_member_stops_receiving_messages()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff);
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);
        await jeff.JoinAsync(fam.GThread);
        await amanda.JoinAsync(fam.GThread);

        // Prove Amanda's connection is live first.
        await Post(fam.Jeff, fam.GThread, "@jules before");
        await amanda.WaitForAsync((n, _) => n == "turnCompleted");
        await jeff.WaitForAsync((n, _) => n == "turnCompleted");

        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff }).ToUrl($"/api/rooms/{fam.G}/people"); s.StatusCodeShouldBe(204); });
        amanda.Clear();
        jeff.Clear();

        await Post(fam.Jeff, fam.GThread, "@jules after");
        await jeff.WaitForAsync((n, _) => n == "turnCompleted");
        await HubClient.SentinelAsync(f, amanda);

        // Nothing of the thread. The one thing she hears is that the room changed (ids only), which is how her page learns she left.
        amanda.Received.Where(r => r.Name is not ("roomChanged" or "sentinel")).ShouldBeEmpty();
        amanda.Received.Where(r => r.Name == "roomChanged").ShouldAllBe(r => r.Payload.GetProperty("roomId").GetGuid() == fam.G);
        await Should.ThrowAsync<HubException>(() => amanda.JoinAsync(fam.GThread));
    }

    private async Task SetPeopleDirectlyAsync(Guid room, params Guid[] people)
    {
        // Bypasses the endpoint, so no RoomPeopleChanged is published.
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var r = (await session.LoadAsync<Room>(room))!;
        r.People = [.. people];
        session.Store(r);
        await session.SaveChangesAsync();
    }

    [Fact]
    public async Task send_time_membership_check_stops_a_removed_member_on_its_own()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff);
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);
        await jeff.JoinAsync(fam.GThread);
        await amanda.JoinAsync(fam.GThread);

        await SetPeopleDirectlyAsync(fam.G, fam.Jeff); // Amanda's connection is still in the thread's group
        await Post(fam.Jeff, fam.GThread, "@jules after");
        await jeff.WaitForAsync((n, _) => n == "turnCompleted");
        await HubClient.SentinelAsync(f, fam.GThread, amanda); // the group's: her connection is still in it

        amanda.Received.Select(r => r.Name).ShouldBe(["sentinel"]);
    }

    [Fact]
    public async Task room_people_changed_removes_connections_from_the_rooms_threads()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff);
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);
        await jeff.JoinAsync(fam.GThread);
        await amanda.JoinAsync(fam.GThread);

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _context =>
            await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff }).ToUrl($"/api/rooms/{fam.G}/people"); s.StatusCodeShouldBe(204); })));

        // Re-admit Amanda behind the API's back: her old connection must not be in the thread any more.
        await SetPeopleDirectlyAsync(fam.G, fam.Jeff, fam.Amanda);
        await Post(fam.Jeff, fam.GThread, "@jules after");
        await jeff.WaitForAsync((n, _) => n == "turnCompleted");
        await HubClient.SentinelAsync(f, amanda);

        // Nothing of the thread. The one thing she hears is that the room changed (ids only), which is how her page learns she left.
        amanda.Received.Where(r => r.Name is not ("roomChanged" or "sentinel")).ShouldBeEmpty();
        amanda.Received.Where(r => r.Name == "roomChanged").ShouldAllBe(r => r.Payload.GetProperty("roomId").GetGuid() == fam.G);
    }

    [Fact]
    public async Task room_people_changed_evicts_the_cached_membership_mid_stream()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Reply = _ => "hello there friend"; // three chunks
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.BlockNextCallAfterFirstChunk(reached, release);
        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff);
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);
        await jeff.JoinAsync(fam.GThread);
        await amanda.JoinAsync(fam.GThread);

        await Post(fam.Jeff, fam.GThread, "@jules hi");
        // The first delta is delivered to Amanda, so the room's membership is cached with her in it.
        await amanda.WaitForAsync((n, _) => n == "turnDelta");
        await reached.Task.WaitAsync(HubClient.Wait);

        // Her connection is still in the thread (nothing has dropped it), so only the evicted cache can stop her.
        await SetPeopleDirectlyAsync(fam.G, fam.Jeff);
        var services = f.Host.Services;
        await using (var q = services.GetRequiredService<IDocumentStore>().QuerySession())
            await RoomPeopleChangedHandler.Handle(new RoomPeopleChanged(fam.G, []), q,
                services.GetRequiredService<ConnectionRegistry>(), services.GetRequiredService<IHubContext<ChatHub>>(),
                services.GetRequiredService<RoomMembershipCache>(), CancellationToken.None);
        release.SetResult();
        await jeff.WaitForAsync((n, _) => n == "turnCompleted");

        jeff.Received.Count(e => e.Name == "turnDelta").ShouldBe(3);
        amanda.Received.Count(e => e.Name == "turnDelta").ShouldBe(1);
    }

    [Fact]
    public async Task someone_added_mid_turn_gets_none_of_that_turns_stream()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        f.Model.Reply = _ => "hello there friend"; // three chunks
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.BlockNextCallAfterFirstChunk(reached, release);
        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff);
        await jeff.JoinAsync(thread);

        await Post(fam.Jeff, thread, "@jules hi");
        await reached.Task.WaitAsync(HubClient.Wait);

        // Amanda is added while the step streams (the cached membership evicted, as the change's handler does), and opens the thread.
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff, fam.Amanda }).ToUrl($"/api/rooms/{room}/people"); s.StatusCodeShouldBe(204); });
        var services = f.Host.Services;
        await using (var q = services.GetRequiredService<IDocumentStore>().QuerySession())
            await RoomPeopleChangedHandler.Handle(new RoomPeopleChanged(room, []), q,
                services.GetRequiredService<ConnectionRegistry>(), services.GetRequiredService<IHubContext<ChatHub>>(),
                services.GetRequiredService<RoomMembershipCache>(), CancellationToken.None);
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);
        await amanda.JoinAsync(thread);
        release.SetResult();
        await jeff.WaitForAsync((n, _) => n == "turnCompleted");

        jeff.Received.Count(e => e.Name == "turnDelta").ShouldBe(3);
        amanda.Received.Count(e => e.Name == "turnDelta").ShouldBe(0);
    }

    [Fact]
    public async Task tagged_message_not_broadcast_to_amanda()
    {
        var fam = await f.FamilyAsync();
        await f.WorkTagRuleAsync(fam.Jeff);
        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff);
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);
        await jeff.JoinAsync(fam.GThread);
        await amanda.JoinAsync(fam.GThread);

        var secret = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "bonus is 9000", tags: ["work"]);
        var open = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "dinner at 6");
        var notifier = f.Host.Services.GetRequiredService<ITurnNotifier>();
        await using (var q = f.Query())
        {
            await notifier.MessagePosted((await q.LoadAsync<MessageRecord>(secret))!);
            await notifier.MessagePosted((await q.LoadAsync<MessageRecord>(open))!);
        }

        await jeff.WaitForAsync((n, p) => Is(n, p, "messagePosted", "bonus is 9000"));
        // Delivery per connection is ordered: once Amanda has the second message, the first was never sent to her.
        await amanda.WaitForAsync((n, p) => Is(n, p, "messagePosted", "dinner at 6"));
        amanda.Received.ShouldNotContain(e => e.Name == "messagePosted" && e.Payload.GetProperty("text").GetString() == "bonus is 9000");
    }

    [Fact]
    public async Task tool_activity_reaches_room_members_only()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["echo_tool"]);
        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff);
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);
        await jeff.JoinAsync(fam.GThread);
        await amanda.JoinAsync(fam.GThread);
        await SetPeopleDirectlyAsync(fam.G, fam.Jeff); // Amanda's connection is still in the thread's group
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "echo_tool", """{"text":"hi"}""")]), new FakeStep("done"));

        await Post(fam.Jeff, fam.GThread, "@jules go");
        await jeff.WaitForAsync((n, _) => n == "turnCompleted");

        var events = jeff.Received.ToList();
        var startedAt = events.FindIndex(e => e.Name == "toolStarted");
        var finishedAt = events.FindIndex(e => e.Name == "toolFinished");
        // Both arrive before the turn ends. Their order is not promised: the call can finish before the decision's
        // own toolStarted goes out, since that is sent only after the decision (and its outbox) commits.
        startedAt.ShouldBeGreaterThanOrEqualTo(0);
        finishedAt.ShouldBeGreaterThanOrEqualTo(0);
        var turnId = events.First(e => e.Name == "turnStarted").Payload.GetProperty("turnId").GetGuid();

        var started = events[startedAt].Payload;
        started.GetProperty("threadId").GetGuid().ShouldBe(fam.GThread);
        started.GetProperty("turnId").GetGuid().ShouldBe(turnId);
        started.GetProperty("callId").GetString().ShouldBe("c1");
        started.GetProperty("tool").GetString().ShouldBe("echo_tool");
        var finished = events[finishedAt].Payload;
        finished.GetProperty("threadId").GetGuid().ShouldBe(fam.GThread);
        finished.GetProperty("turnId").GetGuid().ShouldBe(turnId);
        finished.GetProperty("callId").GetString().ShouldBe("c1");
        finished.GetProperty("outcome").GetString().ShouldBe("Succeeded");

        // A group-wide event sent after the tool events: once it reaches Amanda, anything sent to her before it has too.
        await f.Host.Services.GetRequiredService<IHubContext<ChatHub>>().Clients.Group(ChatHub.Group(fam.GThread)).SendAsync("sentinel", new { });
        await amanda.WaitForAsync((n, _) => n == "sentinel");
        amanda.Received.Select(r => r.Name).ShouldBe(["sentinel"]);
    }

    [Fact]
    public async Task a_shared_file_is_sent_as_a_turn_part_after_tool_finished()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["share_file"]);
        var bytes = "hello from the workspace"u8.ToArray();
        f.Sandbox.Bytes[WorkspaceKey.ForPerson(fam.Jeff, "jules")] = new() { ["outputs/notes.txt"] = bytes };
        await using var owner = await HubClient.ConnectAsync(f, fam.Jeff);
        await owner.JoinAsync(fam.PJThread);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "share_file", """{"path":"outputs/notes.txt"}""")]), new FakeStep("here it is"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "@jules share the notes");

        var sent = await owner.WaitForAsync((n, _) => n == "turnPart");
        await owner.WaitForAsync((n, _) => n == "turnCompleted");
        var events = owner.Received.ToList();
        events.Count(e => e.Name == "turnPart").ShouldBe(1);
        var finishedAt = events.FindIndex(e => e.Name == "toolFinished");
        finishedAt.ShouldBeGreaterThanOrEqualTo(0);
        events.FindIndex(e => e.Name == "turnPart").ShouldBeGreaterThan(finishedAt);

        var stored = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnPartAdded>().ShouldHaveSingleItem();
        await using var q = f.Query();
        var artifact = (await q.LoadAsync<ChatArtifact>(stored.PartId)).ShouldNotBeNull();
        sent.GetProperty("threadId").GetGuid().ShouldBe(fam.PJThread);
        sent.GetProperty("turnId").GetGuid().ShouldBe(stored.TurnId);
        sent.GetProperty("seq").GetInt64().ShouldBe(artifact.Seq);
        sent.GetProperty("at").GetDateTimeOffset().ShouldBe(stored.At, TimeSpan.FromMilliseconds(1));
        var part = sent.GetProperty("part");
        part.GetProperty("partId").GetString().ShouldBe(stored.PartId);
        part.GetProperty("kind").GetString().ShouldBe("file");
        part.GetProperty("kindVersion").GetInt32().ShouldBe(1);
        part.GetProperty("callId").GetString().ShouldBe("c1");
        part.GetProperty("summary").GetString().ShouldBe(stored.Summary);
        var data = part.GetProperty("data");
        data.GetProperty("artifactId").GetString().ShouldBe(stored.PartId);
        data.GetProperty("title").GetString().ShouldBe("notes.txt");
        data.GetProperty("size").GetInt64().ShouldBe(bytes.Length);
        data.GetProperty("display").GetString().ShouldBe("text");
    }

    [Fact]
    public async Task the_hubs_view_equals_the_projected_documents_view()
    {
        var fam = await f.FamilyAsync();
        var turn = await f.StartTurnWithTwoOpenCallsAsync(fam.GThread, fam.Jeff, fam.Jeff, fam.Amanda);
        var id = ArtifactIds.New();

        await f.ReplyWithFilesAsync(fam.GThread, turn, "c1", $"room:{fam.G}", id);

        await using var q = f.Query();
        var storedEvent = (await q.Events.FetchStreamAsync(fam.GThread)).Single(e => e.Data is TurnPartAdded);
        var document = (await q.LoadAsync<ChatArtifact>(id)).ShouldNotBeNull();
        var fromEvent = TurnPartView.From(fam.GThread, (TurnPartAdded)storedEvent.Data, storedEvent.Version);
        var fromDocument = TurnPartView.From(document);

        fromEvent.ShouldBe(fromDocument);
        fromEvent.Seq.ShouldBe(storedEvent.Version);
        fromDocument.Seq.ShouldBe(storedEvent.Version);
        fromEvent.Part.Data.GetProperty("artifactId").GetString().ShouldBe(id);
        // A different file is a different view: the equality is not vacuous.
        var other = ArtifactIds.New();
        await f.ReplyWithFilesAsync(fam.GThread, turn, "c2", $"room:{fam.G}", other);
        TurnPartView.From((await q.LoadAsync<ChatArtifact>(other)).ShouldNotBeNull()).ShouldNotBe(fromDocument);
    }

    [Fact]
    public async Task a_part_the_projection_would_reject_is_not_sent()
    {
        var fam = await f.FamilyAsync();
        var turn = await f.StartTurnWithTwoOpenCallsAsync(fam.GThread, fam.Jeff, fam.Jeff, fam.Amanda);
        await using var owner = await HubClient.ConnectAsync(f, fam.Jeff);
        await owner.JoinAsync(fam.GThread);
        var good = ArtifactIds.New();
        var notJson = ArtifactIds.New();
        var namesAnother = ArtifactIds.New();
        var unknownKind = ArtifactIds.New();
        PartOutput Bad(string id, string kind, int version, string data) => new(id, kind, version, "File: x", data);

        // Every one of these is stored (a part never stops its append), and none of them projects a file.
        await f.ReplyWithPartsAsync(fam.GThread, turn, "c1", $"room:{fam.G}",
            Bad(notJson, TurnPartKinds.File, TurnPartKinds.FileVersion, "this is not json"),
            Bad(namesAnother, TurnPartKinds.File, TurnPartKinds.FileVersion, FilePartOutput(ArtifactIds.New()).DataJson),
            Bad(unknownKind, "chart", 1, "{}"),
            FilePartOutput(good));

        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnPartAdded>().Count().ShouldBe(4);
        await f.Host.Services.GetRequiredService<IHubContext<ChatHub>>().Clients.Group(ChatHub.Group(fam.GThread)).SendAsync("sentinel", new { });
        await owner.WaitForAsync((n, _) => n == "sentinel");
        // Control: the good one is sent, and it is the only one: what is sent is what a reload shows.
        owner.Received.Where(r => r.Name == "turnPart").Select(r => r.Payload.GetProperty("part").GetProperty("partId").GetString()).ShouldBe([good]);
        await using var q = f.Query();
        (await q.Query<ChatArtifact>().Select(a => a.Id).ToListAsync()).ShouldBe([good]);
    }

    /// <summary>
    /// A job's message (scheduling S1, Task 2) is named "Scheduled · {name}" from the name it was posted with, never by the job's id,
    /// and carries its part and name, read back and pushed alike.
    /// </summary>
    [Fact]
    public async Task a_job_post_is_named_as_scheduled_when_read_and_when_pushed()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA);
        var job = Guid.NewGuid();
        var posted = await f.SeedJobPostAsync(thread, w.MemberA, job, "The page changed.", JobPart.Output, name: "Page check");
        await f.SeedMessageAsync(thread, w.MemberA, "thanks");

        var read = await f.MessagesAsync(w.MemberA, thread);
        read.Count.ShouldBe(2);
        read[0].GetProperty("authorKind").GetString().ShouldBe("Job");
        read[0].GetProperty("authorName").GetString().ShouldBe("Scheduled · Page check");
        read[0].GetProperty("job").GetProperty("part").GetString().ShouldBe("Output");
        read[0].GetProperty("job").GetProperty("name").GetString().ShouldBe("Page check");
        // Control: a person's message carries no job.
        read[1].GetProperty("authorName").GetString().ShouldBe("Member A");
        read[1].GetProperty("job").ValueKind.ShouldBe(JsonValueKind.Null);

        await using var member = await HubClient.ConnectAsync(f, w.MemberA);
        await member.JoinAsync(thread);
        MessageRecord record;
        await using (var q = f.Query()) record = (await q.LoadAsync<MessageRecord>(posted))!;
        await f.Host.Services.GetRequiredService<ITurnNotifier>().MessagePosted(record);

        var pushed = await member.WaitForAsync((n, p) => Is(n, p, "messagePosted", "The page changed."));
        pushed.GetProperty("authorKind").GetString().ShouldBe("Job");
        pushed.GetProperty("authorName").GetString().ShouldBe("Scheduled · Page check");
        pushed.GetProperty("job").GetProperty("part").GetString().ShouldBe("Output");
        pushed.GetProperty("job").GetProperty("name").GetString().ShouldBe("Page check");
        pushed.ToString().ShouldNotContain(w.MemberA.ToString(), customMessage: "the job's owner is not sent");
    }
}
