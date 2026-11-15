using Marten;
using System.Text.Json;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Web.Tests.Api;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// Leak suite, who a turn speaks to: the people in its room when it started, less anyone who has left since. Someone
/// who joins mid-turn gets none of its stream, none of its cards, is not in any later step's audience, and is not given
/// a narrowed output. A turn that only started after they joined speaks to them.
/// </summary>
[Collection("meshstead")]
public class TurnAudienceTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly string[] AgentTools = ["terminal", "echo_tool", "room_danger_tool", "read_file"];

    private static string Command(string command) => JsonSerializer.Serialize(new { command });

    private Task<Family> FamilyAsync() => f.FamilyAsync(provider: "fake", tools: AgentTools);

    private async Task UntilAsync(Func<Task<bool>> done)
    {
        var until = DateTimeOffset.UtcNow + TurnTestData.TrackingTimeout;
        while (!await done())
        {
            if (DateTimeOffset.UtcNow > until) throw new TimeoutException("waited too long; events: " + string.Join(", ", (await LastThreadEventsAsync()).Select(e => e.GetType().Name)));
            await Task.Delay(50);
        }
    }

    private Guid _thread;
    private async Task<IReadOnlyList<object>> LastThreadEventsAsync() => _thread == Guid.Empty ? [] : await f.ThreadEventsAsync(_thread);

    private async Task SetPeopleAsync(Guid admin, Guid room, params Guid[] people) =>
        await f.Host.Scenario(s => { s.AsPerson(admin); s.Put.Json(people).ToUrl($"/api/rooms/{room}/people"); s.StatusCodeShouldBe(204); });

    private async Task<List<JsonElement>> CardsAsync(Guid person, Guid thread)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url($"/api/threads/{thread}/approvals"); s.IgnoreStatusCode(); });
        if (r.Context.Response.StatusCode != 200) return [];
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private async Task GrantAsync(Guid person, Guid thread, ApprovalRequested asked) =>
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s =>
            {
                s.AsPerson(person);
                s.Post.Url($"/api/threads/{thread}/approvals/{asked.TurnId}/{asked.CallId}/grant");
                s.StatusCodeShouldBe(204);
            })));

    [Fact]
    public async Task someone_who_joins_mid_turn_is_not_spoken_to_by_it()
    {
        var fam = await FamilyAsync();
        // Jeff alone: step 1 reads his workspace, and Amanda is added while it runs. Her page joins the thread at once, so it
        // is open before step 2's card and every later step are sent.
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);
        f.Sandbox.OnRun = (_, _) =>
        {
            SetPeopleAsync(fam.Jeff, room, fam.Jeff, fam.Amanda).GetAwaiter().GetResult();
            amanda.JoinAsync(thread).GetAwaiter().GetResult();
            return new RunResult(0, "the code is 9090", "", RunEnd.Exited, false);
        };
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c1", "terminal", Command("cat notes.txt"))]),
            new FakeStep(Calls: [new FakeCall("c2", "room_danger_tool", "{}")]));
        f.Model.Reply = _ => "reply-2424 there friend";
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules use the code");

        // Step 2's card is for the audience the turn started with.
        var asked = (await f.ThreadEventsAsync(thread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        asked.Audience.ShouldBe([fam.Jeff]);
        (await CardsAsync(fam.Amanda, thread)).ShouldBeEmpty();
        (await CardsAsync(fam.Jeff, thread)).ShouldHaveSingleItem();

        await GrantAsync(fam.Jeff, thread, asked);

        // The reply is narrowed to the audience: Jeff, shared with no one.
        // The approved call ran with the same audience: its result is not shared with her either.
        var granted = (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().Single(c => c.CallId == "c2");
        granted.Scope.ShouldBe($"person:{fam.Jeff}");
        granted.SharedWith.ShouldBeEmpty();
        var reply = (await f.AgentMessagesAsync(thread)).Single(m => m.Text == "reply-2424 there friend");
        reply.Scope.ShouldBe($"person:{fam.Jeff}");
        reply.SharedWith.ShouldBeEmpty();
        // The group's sentinel: she is in the thread, and has had everything sent to her before it.
        await HubClient.SentinelAsync(f, thread, amanda);
        amanda.Received.Count(e => e.Name == "turnDelta").ShouldBe(0);
        amanda.Received.Count(e => e.Name == "approvalRequested").ShouldBe(0);
        (await f.MessagesAsync(fam.Amanda, thread)).Texts().ShouldNotContain("reply-2424 there friend");
    }

    [Fact]
    public async Task someone_who_leaves_mid_turn_drops_out_of_it()
    {
        var fam = await FamilyAsync();
        f.Sandbox.OnRun = (_, _) =>
        {
            SetPeopleAsync(fam.Jeff, fam.G, fam.Jeff).GetAwaiter().GetResult();
            return new RunResult(0, "", "", RunEnd.Exited, false);
        };
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c1", "terminal", Command("ls"))]),
            new FakeStep(Calls: [new FakeCall("c2", "room_danger_tool", "{}")]));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules tidy up");

        var started = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().ShouldHaveSingleItem();
        started.Audience.ShouldNotBeNull().Order().ShouldBe(new[] { fam.Jeff, fam.Amanda }.Order());
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalRequested>().ShouldHaveSingleItem().Audience.ShouldBe([fam.Jeff]);

        // The context a notice about this turn is sent with holds the same people.
        TurnRecord record;
        await using (var q = f.Query()) record = (await q.LoadAsync<TurnRecord>(started.TurnId))!;
        var notice = (await Meshstead.Turns.TurnLoader.NoticeContextAsync(f.Host.Services.GetRequiredService<IDocumentStore>(), record, default))!;
        notice.Audience.ShouldBe([new PersonId(fam.Jeff)]);
    }

    [Fact]
    public async Task a_turn_queued_before_someone_joins_and_started_after_speaks_to_them()
    {
        var fam = await FamilyAsync();
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        _thread = thread;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.BlockNextCall(gate);
        f.Model.Script(new FakeStep("first"), new FakeStep(Calls: [new FakeCall("c1", "room_danger_tool", "{}")]));

        // The first turn holds the thread; the second is queued behind it. Amanda joins while it waits to start.
        var first = f.PostTrackedAsync(fam.Jeff, thread, "@jules one");
        await UntilAsync(async () => (await f.ThreadEventsAsync(thread)).OfType<TurnStarted>().Any());
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Post.Json(new { text = "@jules two" }).ToUrl($"/api/threads/{thread}/messages"); s.StatusCodeShouldBe(202); });
        await UntilAsync(async () => (await f.ThreadEventsAsync(thread)).OfType<TurnQueued>().Count() == 2);
        await SetPeopleAsync(fam.Jeff, room, fam.Jeff, fam.Amanda);
        gate.SetResult();
        await first;
        await UntilAsync(async () => (await f.ThreadEventsAsync(thread)).OfType<ApprovalRequested>().Any());

        var starts = (await f.ThreadEventsAsync(thread)).OfType<TurnStarted>().ToList();
        starts.Count.ShouldBe(2);
        starts[0].Audience.ShouldBe([fam.Jeff]);
        starts[1].Audience.ShouldNotBeNull().Order().ShouldBe(new[] { fam.Jeff, fam.Amanda }.Order());
        (await f.ThreadEventsAsync(thread)).OfType<ApprovalRequested>().ShouldHaveSingleItem().Audience.Order()
            .ShouldBe(new[] { fam.Jeff, fam.Amanda }.Order());
    }

    [Fact]
    public async Task an_ordinary_turn_with_an_unchanged_audience_behaves_as_before()
    {
        var fam = await FamilyAsync();
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "room_danger_tool", "{}")]));
        f.Model.Reply = _ => "reply-1515";
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules do it");

        var both = new[] { fam.Jeff, fam.Amanda }.Order().ToList();
        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnStarted>().ShouldHaveSingleItem().Audience.ShouldNotBeNull().Order().ShouldBe(both);
        var asked = events.OfType<ApprovalRequested>().ShouldHaveSingleItem();
        asked.Audience.Order().ShouldBe(both);
        (await CardsAsync(fam.Amanda, fam.GThread)).ShouldHaveSingleItem();

        await GrantAsync(fam.Jeff, fam.GThread, asked);
        var reply = (await f.AgentMessagesAsync(fam.GThread)).Single(m => m.Text == "reply-1515");
        reply.Scope.ShouldBe($"room:{fam.G}");
        (await f.MessagesAsync(fam.Amanda, fam.GThread)).Texts().ShouldContain("reply-1515");
    }

    [Fact]
    public async Task a_pinned_turn_that_read_something_private_still_sees_its_own_calls()
    {
        var fam = await FamilyAsync();
        // Jeff's own note, shared with Amanda: private, and readable by this audience.
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "my note", scope: $"person:{fam.Jeff}", sharedWith: [fam.Amanda]);
        // The room's workspace holds work files; work is Jeff's alone, so its results are withheld from this audience.
        await f.WorkTagRuleAsync(fam.Jeff);
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var call = scope.ServiceProvider.GetRequiredService<Meshstead.Tools.ToolCallScope>();
            call.SourceTags = ["work"];
            await Meshstead.Tools.Workspaces.TaintAsync(new Meshstead.Tools.Workspace(WorkspaceKey.ForRoom(fam.G), Scope.Room(new RoomId(fam.G))),
                scope.ServiceProvider, default);
        }
        var before = f.Model.Calls.Count;
        f.Model.Script(
            new FakeStep("Reading plan-8383.", Calls: [new FakeCall("c1", "terminal", Command("cat plan-8384.txt"))]),
            new FakeStep(Calls: [new FakeCall("c2", "echo_tool", JsonSerializer.Serialize(new { text = "x" }))]),
            new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules read the plan");

        // Step 2 read something private (the note), so step 3 runs with ReadPrivate set; pinned, it keeps its own words.
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStepDecided>().Single(d => d.Step == 2).ReadPrivate.ShouldBeTrue();
        var third = f.Model.Calls[before + 2].Everything().ToList();
        third.ShouldContain(Meshstead.Turns.PromptBuilder.WithheldResult);
        third.ShouldContain(t => t.Contains("plan-8383"));
        third.ShouldContain(t => t.Contains("plan-8384"));
    }

    [Fact]
    public async Task a_turn_from_before_pinning_does_not_keep_its_own_words_beside_a_withheld_call()
    {
        var fam = await FamilyAsync();
        // The room's workspace holds work files; work is Jeff's alone, so read_file's result is withheld from this audience.
        await f.WorkTagRuleAsync(fam.Jeff);
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var call = scope.ServiceProvider.GetRequiredService<Meshstead.Tools.ToolCallScope>();
            call.SourceTags = ["work"];
            await Meshstead.Tools.Workspaces.TaintAsync(new Meshstead.Tools.Workspace(WorkspaceKey.ForRoom(fam.G), Scope.Room(new RoomId(fam.G))),
                scope.ServiceProvider, default);
        }
        f.Sandbox.Files[WorkspaceKey.ForRoom(fam.G)] = new() { ["plan-7676.txt"] = "x" };
        // While step 1's call runs, the turn is made to look like one started before audiences were pinned.
        f.Sandbox.OnRead = async (_, _) =>
        {
            await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
            var record = (await session.Query<TurnRecord>().Where(r => r.ThreadId == fam.GThread).ToListAsync()).Single();
            record.Audience = null;
            session.Store(record);
            await session.SaveChangesAsync();
        };
        var before = f.Model.Calls.Count;
        f.Model.Script(
            new FakeStep("Reading plan-7677.", Calls: [new FakeCall("c1", "read_file", JsonSerializer.Serialize(new { path = "plan-7676.txt" }))]),
            new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules read the plan");

        var own = f.Model.Calls[before + 1].Everything().ToList();
        own.ShouldContain(Meshstead.Turns.PromptBuilder.WithheldResult);
        own.ShouldNotContain(t => t.Contains("plan-767"));
    }
}
