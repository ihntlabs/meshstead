using System.Text.Json;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Meshstead.Web.Chat;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The running turns of a chat, read back from the server (<c>GET /api/threads/{id}/turns/running</c>): who is working, on which
/// tool, at which step, since when. The pure half is <see cref="RunningTurnView.For"/>; the host half reads the route. The
/// line shows a tool's name and never its arguments, and only to the people the turn speaks to who are in the room.
/// </summary>
[Collection("meshstead")]
public class RunningTurnsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();

    public ValueTask DisposeAsync()
    {
        // Nothing a test held is left running into the next one.
        f.Tools.Held.Gate.Release();
        return ValueTask.CompletedTask;
    }

    private static readonly TurnSettings Settings = new();
    private static readonly TimeSpan Lease = TurnSettings.Lease(Settings.Timeout);
    private static readonly DateTimeOffset Now = new(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A running turn (started, last active <paramref name="idle"/> ago, one call open) that the view lists unless a test changes it.</summary>
    private static TurnRecord Running(TimeSpan? idle = null, TurnStatus status = TurnStatus.Started, TurnMode mode = TurnMode.Required) =>
        new()
        {
            Id = Guid.NewGuid(), ThreadId = Guid.NewGuid(), Agent = "jules", Status = status, Mode = mode, Step = 1,
            StartedAt = Now - TimeSpan.FromMinutes(10), LastActivityAt = Now - (idle ?? TimeSpan.FromSeconds(5)),
            CallIds = ["c1"], OpenCalls = [new OpenCall { Step = 1, CallId = "c1", Tool = "held_tool" }],
        };

    // --- pure: RunningTurnView.For ---

    [Fact]
    public void a_turn_past_its_lease_is_not_running_even_before_the_watchdog_closes_it()
    {
        // Control: one second inside the lease is running, so the refusal below is the lease and nothing else.
        RunningTurnView.For(Running(idle: Lease - TimeSpan.FromSeconds(1)), Settings, Now).ShouldNotBeNull();

        RunningTurnView.For(Running(idle: Lease + TimeSpan.FromSeconds(1)), Settings, Now).ShouldBeNull();
    }

    [Fact]
    public void a_long_call_inside_its_own_time_keeps_its_turn_running()
    {
        var quiet = Running(idle: Lease + TimeSpan.FromSeconds(1));
        RunningTurnView.For(quiet, Settings, Now).ShouldBeNull("control: with no call time of its own it is past its lease");

        quiet.CallsEndBy = Now + TimeSpan.FromSeconds(30);

        RunningTurnView.For(quiet, Settings, Now).ShouldNotBeNull();
    }

    [Fact]
    public void a_listening_turn_is_not_running_before_its_first_call()
    {
        var listening = Running(mode: TurnMode.Optional);
        RunningTurnView.For(listening, Settings, Now).ShouldNotBeNull("control: one call id and it is listed").Listening.ShouldBeTrue();

        // Between its calls (the first has finished, the next model call is running) a listening turn still runs: it has asked for a call.
        listening.OpenCalls = [];
        RunningTurnView.For(listening, Settings, Now).ShouldNotBeNull("a listening turn between its calls is still running");

        listening.CallIds = [];
        RunningTurnView.For(listening, Settings, Now).ShouldBeNull();
        // The rule is for a listening turn only: a named turn is running before its first call.
        var named = Running();
        named.CallIds = [];
        named.OpenCalls = [];
        RunningTurnView.For(named, Settings, Now).ShouldNotBeNull().Listening.ShouldBeFalse();
    }

    [Theory]
    [InlineData(TurnStatus.Completed)]
    [InlineData(TurnStatus.Failed)]
    [InlineData(TurnStatus.Passed)]
    [InlineData(TurnStatus.Skipped)]
    [InlineData(TurnStatus.Queued)]
    public void a_finished_turn_is_not_running(TurnStatus status)
    {
        RunningTurnView.For(Running(), Settings, Now).ShouldNotBeNull("control: the same record while started");

        RunningTurnView.For(Running(status: status), Settings, Now).ShouldBeNull();
    }

    [Fact]
    public void a_turn_with_no_start_time_is_not_running()
    {
        var record = Running();
        RunningTurnView.For(record, Settings, Now).ShouldNotBeNull("control: with its start time it is listed");

        record.StartedAt = null;

        RunningTurnView.For(record, Settings, Now).ShouldBeNull();
    }

    [Fact]
    public void a_parked_turn_is_listed_at_any_age_with_no_tool()
    {
        // A parked turn holds no lease: it waits on a person, and its card's expiry ends it.
        var parked = Running(idle: TimeSpan.FromDays(3), status: TurnStatus.AwaitingApproval);
        parked.OpenCalls[0].AwaitingApproval = true;

        var view = RunningTurnView.For(parked, Settings, Now).ShouldNotBeNull();

        view.Tool.ShouldBeNull();
        view.Step.ShouldBe(1);
    }

    [Fact]
    public void the_tool_is_the_latest_open_call_that_is_not_waiting_for_approval()
    {
        var record = Running();
        record.Step = 3;
        record.OpenCalls =
        [
            new OpenCall { Step = 2, CallId = "a", Tool = "second_step_first_call" },
            new OpenCall { Step = 3, CallId = "b", Tool = "third_step_first_call" },
            new OpenCall { Step = 3, CallId = "c", Tool = "third_step_second_call" },
            new OpenCall { Step = 3, CallId = "d", Tool = "asking_tool", AwaitingApproval = true },
        ];
        record.CallIds = ["a", "b", "c", "d"];

        var view = RunningTurnView.For(record, Settings, Now).ShouldNotBeNull();

        view.Tool.ShouldBe("third_step_second_call");
        (view.Agent, view.Listening, view.Step, view.StartedAt, view.TurnId).ShouldBe(("jules", false, 3, record.StartedAt!.Value, record.Id));
    }

    [Fact]
    public void running_turns_are_listed_oldest_start_first_whatever_order_they_were_read_in()
    {
        var older = Running();
        older.StartedAt = Now - TimeSpan.FromMinutes(30);
        var newer = Running();
        newer.StartedAt = Now - TimeSpan.FromMinutes(2);
        var finished = Running(status: TurnStatus.Completed);

        RunningTurnView.Running([newer, finished, older], Settings, Now).Select(v => v.TurnId).ShouldBe([older.Id, newer.Id]);
        RunningTurnView.Running([older, finished, newer], Settings, Now).Select(v => v.TurnId).ShouldBe([older.Id, newer.Id]);
    }

    // --- host: GET /api/threads/{id}/turns/running ---

    private static readonly string[] AgentTools = ["held_tool", "danger_tool"];

    private Task<Family> FamilyAsync() => f.FamilyAsync(provider: "fake", tools: AgentTools);

    /// <summary>Posts without waiting for the turn: its held call would keep a tracked session open.</summary>
    private Task PostAsync(Guid person, Guid thread, string text) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Post.Json(new { text }).ToUrl($"/api/threads/{thread}/messages"); s.StatusCodeShouldBe(202); });

    private async Task<string> ReadTextAsync(Guid person, Guid thread, int status = 200)
    {
        var result = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url($"/api/threads/{thread}/turns/running"); s.StatusCodeShouldBe(status); });
        return await result.ReadAsTextAsync();
    }

    private async Task<RunningTurnView[]> RunningAsync(Guid person, Guid thread) =>
        JsonSerializer.Deserialize<RunningTurnView[]>(await ReadTextAsync(person, thread), JsonSerializerOptions.Web)!;

    private async Task<TurnRecord> RecordAsync(Guid turn)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
    }

    private async Task<HubClient> JoinedAsync(Guid person, Guid thread)
    {
        var client = await HubClient.ConnectAsync(f, person);
        await client.JoinAsync(thread);
        return client;
    }

    [Fact]
    public async Task a_turn_held_at_a_tool_shows_its_agent_tool_step_and_start()
    {
        var fam = await FamilyAsync();
        await using var amanda = await JoinedAsync(fam.Amanda, fam.GThread);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "held_tool", "{}")]));
        f.Model.Reply = _ => "all done";
        await PostAsync(fam.Jeff, fam.GThread, "@jules run it");
        await f.Tools.Held.Gate.WaitForStartsAsync(1);

        var running = (await RunningAsync(fam.Amanda, fam.GThread)).ShouldHaveSingleItem();

        var decided = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStepDecided>().ShouldHaveSingleItem();
        var record = await RecordAsync(decided.TurnId);
        (running.TurnId, running.Agent, running.Listening, running.Tool, running.Step).ShouldBe((decided.TurnId, "jules", false, "held_tool", 1));
        running.StartedAt.ShouldBe(record.StartedAt!.Value);

        f.Tools.Held.Gate.Release();
        await amanda.WaitForAsync((n, p) => n == "turnCompleted" && p.GetProperty("turnId").GetGuid() == decided.TurnId);
        (await RunningAsync(fam.Amanda, fam.GThread)).ShouldBeEmpty("the turn ended, so the line goes");
    }

    /// <summary>
    /// A turn's line is for its audience (authority slice 1, Task 5), as its hub events are: someone added to the room while it runs
    /// is shown no bubble and no tool for it by a reload either, and so is left with no bubble that its end, which they are not
    /// sent, would have to clear.
    /// </summary>
    [Fact]
    public async Task a_person_added_while_a_turn_runs_is_not_shown_it_running()
    {
        var fam = await FamilyAsync();
        var added = (await f.AddPersonAsync(fam.Jeff, "Second admin", Meshstead.Orgs.OrgRole.Admin)).PersonId;
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "held_tool", "{}")]));
        f.Model.Reply = _ => "all done";
        await PostAsync(fam.Jeff, fam.GThread, "@jules run it");
        await f.Tools.Held.Gate.WaitForStartsAsync(1);

        await f.SetRoomPeopleAsync(fam.Jeff, fam.G, fam.Jeff, fam.Amanda, added);

        // Control: someone the turn speaks to, who is not its speaker, still sees the line.
        (await RunningAsync(fam.Amanda, fam.GThread)).ShouldHaveSingleItem().Tool.ShouldBe("held_tool");
        (await RunningAsync(added, fam.GThread)).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_parked_turn_is_listed()
    {
        var fam = await FamilyAsync();
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));
        f.Model.Reply = _ => "all done";
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "@jules please do it");
        var asked = (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalRequested>().Single();
        (await RecordAsync(asked.TurnId)).Status.ShouldBe(TurnStatus.AwaitingApproval);

        // Jeff is not the asker: anyone the turn speaks to sees the line.
        var running = (await RunningAsync(fam.Jeff, fam.GThread)).ShouldHaveSingleItem();

        (running.TurnId, running.Agent, running.Tool, running.Step).ShouldBe((asked.TurnId, "jules", null, 1));
    }

    [Fact]
    public async Task a_parked_turn_and_a_running_one_are_listed_oldest_first()
    {
        var fam = await FamilyAsync();
        f.Model.Reply = _ => "all done";
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "@jules please do it");
        var parked = (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalRequested>().Single().TurnId;
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c2", "held_tool", "{}")]));
        await PostAsync(fam.Jeff, fam.GThread, "@jules and this");
        await f.Tools.Held.Gate.WaitForStartsAsync(1);
        var held = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStepDecided>().Single(d => d.TurnId != parked).TurnId;

        var running = await RunningAsync(fam.Jeff, fam.GThread);

        // The chat's candidates come active-first (the held turn, then the parked one); the list is by start, so the parked (older) turn comes first.
        running.Select(r => r.TurnId).ShouldBe([parked, held]);
        running[0].StartedAt.ShouldBeLessThan(running[1].StartedAt);
    }

    /// <summary>
    /// Closing a chat does not clear the turn that holds it, so only the gate's closed check keeps its line off a deleted chat. The
    /// endpoint lists from the chat the gate read (plan 2026-11-16-idiom-cleanup-2, Task 1.2: it is not read a second time), so the
    /// check is the gate's, and a closed chat is refused there with the fixed 404 to someone who is still in its room.
    /// </summary>
    [Fact]
    public async Task a_closed_chat_answers_as_one_that_is_gone()
    {
        var fam = await FamilyAsync();
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "held_tool", "{}")]));
        f.Model.Reply = _ => "all done";
        await PostAsync(fam.Jeff, fam.GThread, "@jules run it");
        await f.Tools.Held.Gate.WaitForStartsAsync(1);

        (await RunningAsync(fam.Jeff, fam.GThread)).ShouldHaveSingleItem("control: the open chat lists its turn");

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var stream = await s.Events.FetchForExclusiveWriting<ConversationThread>(fam.GThread);
            ThreadCloser.Close(stream, fam.Jeff, DateTimeOffset.UtcNow).ShouldBeTrue();
            await s.SaveChangesAsync();
        }

        (await ReadTextAsync(fam.Jeff, fam.GThread, status: 404)).ShouldBe(ProblemBodies.NotFound);
    }

    [Fact]
    public async Task the_line_carries_no_arguments_and_outsiders_get_404()
    {
        const string Marker = "ARGUMENT-MARKER-9f3a";
        var fam = await FamilyAsync();
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "held_tool", $$"""{"note":"{{Marker}}"}""")]));
        f.Model.Reply = _ => "all done";
        await PostAsync(fam.Jeff, fam.GThread, "@jules run it");
        await f.Tools.Held.Gate.WaitForStartsAsync(1);
        // Control: the marker is on the turn's record, so a body without it is the view leaving it out.
        var turn = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStepDecided>().Single().TurnId;
        (await RecordAsync(turn)).OpenCalls.Single().ArgumentsJson.ShouldContain(Marker);

        var body = await ReadTextAsync(fam.Amanda, fam.GThread);

        body.ShouldNotContain(Marker);
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.EnumerateArray().Single().EnumerateObject().Select(p => p.Name)
            .ShouldBe(["turnId", "agent", "listening", "startedAt", "step", "tool", "steering"], ignoreOrder: true);

        // A person in the org but not in the room is told nothing, not even that the chat exists.
        (await ReadTextAsync(fam.Gus, fam.GThread, status: 404)).ShouldBe(ProblemBodies.NotFound);
        // A chat that does not exist answers the same.
        (await ReadTextAsync(fam.Jeff, Guid.NewGuid(), status: 404)).ShouldBe(ProblemBodies.NotFound);
    }
}
