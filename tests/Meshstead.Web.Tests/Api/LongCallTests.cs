using Marten;
using Microsoft.Extensions.Logging.Abstractions;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A long tool call (a command) keeps its turn alive while it runs: the step that sends it stores when it must end
/// (<see cref="TurnRecord.CallsEndBy"/>), and the lease runs to then. The agent's command time is unset, so a long call's
/// budget is 180 + 45 = 225 s, and the step's calls end by the decision + 60 (start window) + 225 + 30 (margin) = 315 s.
/// Without that, the test host's lease is 180 s from the decision (timeout 120 s + 60 s), so every "not closed" check
/// here is made after 180 s. The host's clock is moved by the test (<see cref="TestClock"/>); its timers run in real
/// time, so a tool's own timeout never fires here: the tools are held and let go by hand.
/// </summary>
[Collection("meshstead")]
public class LongCallTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();

    public ValueTask DisposeAsync()
    {
        // Nothing a test held is left running into the next one.
        f.Tools.Long.Gate.Release();
        f.Tools.LongAsk.Gate.Release();
        f.Tools.Held.Gate.Release();
        return ValueTask.CompletedTask;
    }

    private static readonly string[] AgentTools = ["held_tool", "list_add", "long_ask_tool", "long_tool"];
    private static readonly TimeSpan Seconds225 = TimeSpan.FromSeconds(225);

    private Task<Family> FamilyAsync() => f.FamilyAsync(provider: "fake", tools: AgentTools);

    /// <summary>Posts without waiting for the turn: its held calls would keep a tracked session open.</summary>
    private Task PostAsync(Guid person, Guid thread, string text) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Post.Json(new { text }).ToUrl($"/api/threads/{thread}/messages"); s.StatusCodeShouldBe(202); });

    private async Task<TurnRecord> RecordAsync(Guid turn)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
    }

    private static async Task EventuallyAsync(Func<Task<bool>> done, string what, TimeSpan? timeout = null)
    {
        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        while (!await done())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"Timed out waiting for {what}.");
            await Task.Delay(25);
        }
    }

    /// <summary>Moves the host's clock to <paramref name="seconds"/> after <paramref name="from"/>.</summary>
    private void MoveTo(DateTimeOffset from, int seconds) => f.Clock.Advance(from + TimeSpan.FromSeconds(seconds) - f.Clock.GetUtcNow());

    private async Task<ITrackedSession> CheckAsync(Guid thread, Guid turn) =>
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(new CheckTurn(thread, turn));

    /// <summary>Jeff asks in the shared room's thread for <paramref name="calls"/> and waits for <paramref name="started"/> runs of <paramref name="gate"/>.</summary>
    private async Task<TurnStepDecided> AskAsync(Family fam, TestTools.Hold gate, int started, params FakeCall[] calls)
    {
        f.Model.Script(new FakeStep(Calls: calls));
        // Whenever the turn carries on, its next step answers this.
        f.Model.Reply = _ => "all done";
        await PostAsync(fam.Jeff, fam.GThread, "@jules run it");
        await gate.WaitForStartsAsync(started);
        return (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStepDecided>().ShouldHaveSingleItem();
    }

    private async Task ShouldBeRunningAsync(Guid thread, Guid turn)
    {
        (await RecordAsync(turn)).Status.ShouldBe(TurnStatus.Started);
        (await f.ThreadEventsAsync(thread)).OfType<TurnFailed>().ShouldBeEmpty();
    }

    private async Task ShouldBeClosedAsync(Guid thread, Guid turn)
    {
        (await f.ThreadEventsAsync(thread)).OfType<TurnFailed>().ShouldHaveSingleItem().ShouldBe(new TurnFailed(turn, "interrupted"));
        (await RecordAsync(turn)).Status.ShouldBe(TurnStatus.Failed);
    }

    private async Task UpdateAgentAsync(Guid admin, int? commandSeconds) =>
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { displayName = "Jules", soul = "# Jules", provider = "fake", model = "m", tools = AgentTools, commandSeconds })
                .ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(204);
        });

    [Fact]
    public async Task a_long_call_is_not_closed_as_a_dead_turn()
    {
        var fam = await FamilyAsync();
        var decided = await AskAsync(fam, f.Tools.Long.Gate, 1, new FakeCall("c1", "long_tool", "{}"));
        var turn = decided.TurnId;

        decided.CallsEndBy.ShouldBe(decided.At + TimeSpan.FromSeconds(315));   // 60 to start + 225 budget + 30 margin
        var record = await RecordAsync(turn);
        record.CallsEndBy.ShouldBe(decided.At + TimeSpan.FromSeconds(315));
        record.OpenCalls.ShouldHaveSingleItem().BudgetSeconds.ShouldBe(225);

        MoveTo(decided.At, 200);
        var tracked = await CheckAsync(fam.GThread, turn);
        await ShouldBeRunningAsync(fam.GThread, turn);
        // The watchdog looks again when the calls' time is up, not when the old lease would have ended.
        tracked.Scheduled.Envelopes().Where(e => e.Message is CheckTurn).ShouldHaveSingleItem()
            .ScheduledTime.ShouldBe(decided.At + TimeSpan.FromSeconds(315));

        MoveTo(decided.At, 290);
        await CheckAsync(fam.GThread, turn);
        await ShouldBeRunningAsync(fam.GThread, turn);

        f.Tools.Long.Gate.Release();
        await EventuallyAsync(async () => (await RecordAsync(turn)).Status == TurnStatus.Completed, "the turn to complete");
        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<ToolCallCompleted>().ShouldHaveSingleItem().Content.ShouldBe("long done");
        events.OfType<TurnFailed>().ShouldBeEmpty();
        (await f.AgentMessagesAsync(fam.GThread)).ShouldHaveSingleItem().Text.ShouldBe("all done");
        (await RecordAsync(turn)).CallsEndBy.ShouldBeNull();
    }

    [Fact]
    public async Task without_the_calls_end_the_turn_is_closed_at_the_old_lease()
    {
        // The control for the test above: the same turn, with what the step stored about its calls taken away.
        var fam = await FamilyAsync();
        var decided = await AskAsync(fam, f.Tools.Long.Gate, 1, new FakeCall("c1", "long_tool", "{}"));
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var record = (await session.LoadAsync<TurnRecord>(decided.TurnId))!;
            record.CallsEndBy.ShouldNotBeNull();
            record.CallsEndBy = null;
            session.Store(record);
            await session.SaveChangesAsync();
        }

        MoveTo(decided.At, 181);
        await CheckAsync(fam.GThread, decided.TurnId);

        await ShouldBeClosedAsync(fam.GThread, decided.TurnId);
    }

    [Fact]
    public async Task the_thread_is_not_taken_from_a_turn_whose_call_is_still_inside_its_time()
    {
        var fam = await FamilyAsync();
        var decided = await AskAsync(fam, f.Tools.Long.Gate, 1, new FakeCall("c1", "long_tool", "{}"));

        MoveTo(decided.At, 200);
        var tracked = await f.PostTrackedAsync(fam.Amanda, fam.GThread, "@jules hello");

        await ShouldBeRunningAsync(fam.GThread, decided.TurnId);
        var events = await f.ThreadEventsAsync(fam.GThread);
        var waiting = events.OfType<TurnWaiting>().ShouldHaveSingleItem();
        events.OfType<TurnStarted>().ShouldNotContain(s => s.TurnId == waiting.TurnId);
        await using (var q = f.Query())
            (await q.LoadAsync<ConversationThread>(fam.GThread))!.ActiveTurn.ShouldBe(decided.TurnId);
        // Its backstop is due when the call's time is up.
        tracked.Scheduled.Envelopes().Where(e => e.Message is RunTurn).ShouldHaveSingleItem()
            .ScheduledTime.ShouldNotBeNull().ShouldBeGreaterThan(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(90));
    }

    [Fact]
    public async Task a_call_that_hangs_past_its_own_timeout_is_closed()
    {
        var fam = await FamilyAsync();
        var decided = await AskAsync(fam, f.Tools.Long.Gate, 1, new FakeCall("c1", "long_tool", "{}"));

        MoveTo(decided.At, 314);
        await CheckAsync(fam.GThread, decided.TurnId);
        await ShouldBeRunningAsync(fam.GThread, decided.TurnId);

        // Nothing came back: the call is past the time it was given.
        MoveTo(decided.At, 316);
        await CheckAsync(fam.GThread, decided.TurnId);
        await ShouldBeClosedAsync(fam.GThread, decided.TurnId);

        // Its late result is dropped.
        f.Tools.Long.Gate.Release();
        await EventuallyAsync(() => Task.FromResult(f.Logs.Entries.Any(e =>
            e.Contains($"Result for call c1 of turn {decided.TurnId} came when the call was not open; dropping it."))), "the late result to be dropped");
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ToolCallCompleted>().ShouldBeEmpty();
    }

    [Fact]
    public async Task an_ordinary_tools_lease_is_what_it_was()
    {
        var fam = await FamilyAsync();
        var decided = await AskAsync(fam, f.Tools.Held.Gate, 1, new FakeCall("c1", "held_tool", "{}"));

        // 60 s to start, the tool's own 60 s, and the margin: inside the 180 s lease.
        decided.Calls.ShouldHaveSingleItem().BudgetSeconds.ShouldBeNull();
        decided.CallsEndBy.ShouldBe(decided.At + TimeSpan.FromSeconds(150));

        MoveTo(decided.At, 179);
        await CheckAsync(fam.GThread, decided.TurnId);
        await ShouldBeRunningAsync(fam.GThread, decided.TurnId);

        MoveTo(decided.At, 181);
        await CheckAsync(fam.GThread, decided.TurnId);
        await ShouldBeClosedAsync(fam.GThread, decided.TurnId);
    }

    [Fact]
    public async Task the_budget_follows_the_agents_setting_and_is_stored_on_the_call()
    {
        var fam = await FamilyAsync();
        f.Tools.Long.Gate.Release();
        f.Tools.Held.Gate.Release();

        async Task<IReadOnlyList<ExecuteTool>> RunAsync(Guid thread)
        {
            f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "long_tool", "{}"), new FakeCall("c2", "held_tool", "{}")]));
            f.Model.Reply = _ => "all done";
            var tracked = await f.PostTrackedAsync(fam.Jeff, thread, "@jules run it");
            var decided = (await f.ThreadEventsAsync(thread)).OfType<TurnStepDecided>().First();
            var sent = tracked.Sent.MessagesOf<ExecuteTool>().OrderBy(m => m.Call.CallId).ToList();
            sent.Select(m => m.BudgetSeconds).ShouldBe(decided.Calls.OrderBy(c => c.CallId).Select(c => c.BudgetSeconds));
            return sent;
        }

        var sent = await RunAsync(fam.GThread);
        sent.Select(m => m.BudgetSeconds).ShouldBe([225, null]);
        // And the tool is told, through its call's scope.
        f.Tools.Long.Gate.Calls.ShouldHaveSingleItem().Budget.ShouldBe(Seconds225);
        f.Tools.Held.Gate.Calls.ShouldHaveSingleItem().Budget.ShouldBe(TimeSpan.FromSeconds(60));

        await UpdateAgentAsync(fam.Jeff, 600);
        sent = await RunAsync(fam.PJThread);
        // 600 + 30, which is also the tool's own timeout.
        sent.Select(m => m.BudgetSeconds).ShouldBe([630, null]);
    }

    [Fact]
    public async Task a_long_call_granted_on_a_running_turn_gets_its_lease_from_the_grant()
    {
        var fam = await FamilyAsync();
        var decided = await AskAsync(fam, f.Tools.Held.Gate, 1, new FakeCall("c1", "held_tool", "{}"), new FakeCall("c2", "long_ask_tool", "{}"));
        var turn = decided.TurnId;
        await EventuallyAsync(async () => (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalRequested>().Any(), "the card");
        // held_tool is still running, so the turn runs on instead of parking: the watchdog still watches it.
        (await RecordAsync(turn)).Status.ShouldBe(TurnStatus.Started);

        MoveTo(decided.At, 30);
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/threads/{fam.GThread}/approvals/{turn}/c2/grant");
            s.StatusCodeShouldBe(204);
        });
        await f.Tools.LongAsk.Gate.WaitForStartsAsync(1);
        var grant = (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldHaveSingleItem();
        grant.CallsEndBy.ShouldBe(grant.At + TimeSpan.FromSeconds(315));

        f.Tools.Held.Gate.Release();
        await EventuallyAsync(async () => (await RecordAsync(turn)).OpenCalls.Count == 1, "held_tool's result");
        (await RecordAsync(turn)).CallsEndBy.ShouldBe(grant.At + TimeSpan.FromSeconds(315));

        MoveTo(grant.At, 200);
        await CheckAsync(fam.GThread, turn);
        await ShouldBeRunningAsync(fam.GThread, turn);
        await f.PostTrackedAsync(fam.Amanda, fam.GThread, "@jules hello");
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnWaiting>().ShouldHaveSingleItem();
        await ShouldBeRunningAsync(fam.GThread, turn);

        // Still inside the grant's + 315 s (the decision's + 345 s), so it runs; past it, the watchdog closes it.
        MoveTo(grant.At, 290);
        await CheckAsync(fam.GThread, turn);
        await ShouldBeRunningAsync(fam.GThread, turn);

        MoveTo(grant.At, 316);
        await CheckAsync(fam.GThread, turn);
        await ShouldBeClosedAsync(fam.GThread, turn);
    }

    [Fact]
    public async Task an_approved_long_call_keeps_the_agents_budget()
    {
        var fam = await FamilyAsync();
        f.Tools.LongAsk.Gate.Release();

        async Task<ExecuteTool> GrantAsync(Guid thread)
        {
            f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "long_ask_tool", "{}")]));
            f.Model.Reply = _ => "all done";
            await f.PostTrackedAsync(fam.Jeff, thread, "@jules run it");
            var asked = (await f.ThreadEventsAsync(thread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
            var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(fam.Jeff);
                    s.Post.Url($"/api/threads/{thread}/approvals/{asked.TurnId}/c1/grant");
                    s.StatusCodeShouldBe(204);
                })));
            return tracked.Sent.MessagesOf<ExecuteTool>().ShouldHaveSingleItem();
        }

        var sent = await GrantAsync(fam.GThread);
        sent.Approved.ShouldBeTrue();
        sent.BudgetSeconds.ShouldBe(225);

        await UpdateAgentAsync(fam.Jeff, 600);
        (await GrantAsync(fam.PJThread)).BudgetSeconds.ShouldBe(630);
    }

    private ExecuteTool LongCall(int? budget, DateTimeOffset now)
    {
        var (jeff, room, thread, turn) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        return new ExecuteTool(thread, turn, 1, new ToolCall("call_1", "long_tool", "{}"),
            new TurnContextWire(Guid.NewGuid(), room, thread, jeff, [jeff], "jules", turn), now.AddMinutes(1), BudgetSeconds: budget);
    }

    /// <summary>Runs the handler directly on <paramref name="clock"/>, whose timers the test fires by moving it.</summary>
    /// <remarks>The thread must exist already (<see cref="RoomTestData.EnsureThreadAsync"/>): a call for one that does not is not run.</remarks>
    private Task<object> HandleAsync(ExecuteTool cmd, TimeProvider clock)
    {
        var services = f.Host.Services;
        return ExecuteToolHandler.Handle(cmd, services.GetRequiredService<ToolRegistry>(), services.GetRequiredService<ToolSettings>(),
            services.GetRequiredService<IDocumentStore>(), services.GetRequiredService<IServiceScopeFactory>(), clock,
            NullLogger<ExecuteTool>.Instance, CancellationToken.None)!;
    }

    /// <summary>
    /// Moves <paramref name="clock"/> to <paramref name="seconds"/> after <paramref name="from"/>. Its timers that are due fire
    /// before this returns (<see cref="TestClock"/>), so the call's token is cancelled by then if the budget ran out; there is
    /// nothing to wait for, and <see cref="StillRunning"/> reads the answer.
    /// </summary>
    private static void MoveTo(TestClock clock, DateTimeOffset from, int seconds) =>
        clock.Advance(from + TimeSpan.FromSeconds(seconds) - clock.GetUtcNow());

    /// <summary>
    /// The handler has not given up on the one long call it is running. Read from the call's own token, which the budget's timer
    /// cancels at once, not from <c>handling.IsCompleted</c>: giving up is followed by writes that take a moment, so a handler that
    /// had wrongly given up would still look unfinished right after the clock moved.
    /// </summary>
    private void StillRunning(Task<object> handling)
    {
        f.Tools.Long.Gate.Started.ShouldBe(1);
        f.Tools.Long.Gate.Cancelled.ShouldBe(0, "the handler gave up on the call before its budget");
        handling.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task a_long_tool_with_no_budget_gets_the_default_not_its_maximum()
    {
        var clock = new TestClock(jumpTimers: true);
        var start = clock.GetUtcNow();
        var call = LongCall(null, start);
        await f.EnsureThreadAsync(call.ThreadId);
        var handling = HandleAsync(call, clock);
        await f.Tools.Long.Gate.WaitForStartsAsync(1);
        f.Tools.Long.Gate.Calls.ShouldHaveSingleItem().Budget.ShouldBe(ToolRegistry.DefaultLongBudget);
        ToolRegistry.DefaultLongBudget.ShouldBe(Seconds225);

        MoveTo(clock, start, 224);
        StillRunning(handling);

        MoveTo(clock, start, 226);
        f.Tools.Long.Gate.Cancelled.ShouldBe(1, "the budget's timer fired and cancelled the call");
        var reply = (await handling.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeOfType<ToolExecuted>();
        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("long_tool did not finish within 225 seconds and may still have made its change. Check before trying again.");
    }

    [Fact]
    public async Task the_handler_gives_up_on_a_long_tool_at_its_budget_not_at_sixty_seconds()
    {
        var clock = new TestClock(jumpTimers: true);
        var start = clock.GetUtcNow();
        var call = LongCall(300, start);
        await f.EnsureThreadAsync(call.ThreadId);
        var handling = HandleAsync(call, clock);
        await f.Tools.Long.Gate.WaitForStartsAsync(1);
        f.Tools.Long.Gate.Calls.ShouldHaveSingleItem().Budget.ShouldBe(TimeSpan.FromSeconds(300));

        // Past an ordinary tool's 60 s, and past the old handler limit of 90 s.
        MoveTo(clock, start, 61);
        StillRunning(handling);
        MoveTo(clock, start, 91);
        StillRunning(handling);
        MoveTo(clock, start, 299);
        StillRunning(handling);

        MoveTo(clock, start, 301);
        f.Tools.Long.Gate.Cancelled.ShouldBe(1, "the budget's timer fired and cancelled the call");
        var reply = (await handling.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeOfType<ToolExecuted>();
        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("long_tool did not finish within 300 seconds and may still have made its change. Check before trying again.");
    }

    [Fact]
    public async Task ordinary_tools_are_not_held_up_by_long_ones()
    {
        var fam = await FamilyAsync();
        var calls = Enumerable.Range(1, 8).Select(i => new FakeCall($"c{i}", "long_tool", "{}")).ToArray();
        var decided = await AskAsync(fam, f.Tools.Long.Gate, 8, calls);

        // Eight commands are running. Another thread's turn adds to a list.
        f.Model.Script(new FakeStep(Calls: [new FakeCall("add", "list_add", """{"name":"Shopping","items":["milk"]}""")]));
        await PostAsync(fam.Jeff, fam.PJThread, "@jules add milk to the list");

        await EventuallyAsync(async () => (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnCompleted>().Any(),
            "the list turn to complete", TimeSpan.FromSeconds(15));
        var added = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        added.Outcome.ShouldBe(ToolOutcome.Succeeded);
        // All eight are still running.
        f.Tools.Long.Gate.Started.ShouldBe(8);
        (await RecordAsync(decided.TurnId)).OpenCalls.Count.ShouldBe(8);
    }

    private static readonly Uri SandboxQueue = new("local://sandbox/");

    /// <summary>Every <see cref="ExecuteTool"/> the session saw sent to the sandbox queue, and every one it handled.</summary>
    private static (int Sent, int Handled) SandboxTraffic(ITrackedSession tracked) =>
        (tracked.Sent.Envelopes().Count(e => e.Message is ExecuteTool && e.Destination == SandboxQueue),
         tracked.Executed.MessagesOf<ExecuteTool>().Count());

    [Fact]
    public async Task a_long_tools_message_is_stored_with_its_decision()
    {
        var sandbox = f.Host.GetRuntime().Endpoints.EndpointFor(SandboxQueue).ShouldNotBeNull();
        sandbox.Mode.ShouldBe(EndpointMode.Durable);
        sandbox.MaxDegreeOfParallelism.ShouldBe(8);

        var fam = await FamilyAsync();
        f.Tools.Long.Gate.Release();
        // The decision's first commit fails, as a lost lock race does, and TurnWriter writes it again. A message that
        // commits with the decision is sent once, by the commit that succeeded; one sent outside it would also have
        // gone out from the attempt that failed.
        f.CommitFailure.Arm(e => e is TurnStepDecided d && d.Calls.Any(c => c.Tool == "long_tool"));
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "long_tool", "{}")]));
        f.Model.Reply = _ => "all done";

        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.GThread, "@jules run it");

        f.CommitFailure.Fired.ShouldBe(1);
        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnStepDecided>().Count(d => d.Calls.Count > 0).ShouldBe(1);
        SandboxTraffic(tracked).ShouldBe((1, 1));
        f.Tools.Long.Gate.Started.ShouldBe(1);
        events.OfType<ToolCallCompleted>().ShouldHaveSingleItem().Content.ShouldBe("long done");
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_send_outside_the_decisions_transaction_is_left_behind_when_its_commit_fails()
    {
        // The control for the test above: the same failing commit, with the message sent by hand on a bus that is not
        // the write's outbox. The attempt that failed still sent it, and the retry sends it again.
        var fam = await FamilyAsync();
        f.Tools.Long.Gate.Release();
        var turn = Guid.NewGuid();
        var (room, jeff) = (fam.G, fam.Jeff);
        var message = new ExecuteTool(fam.GThread, turn, 1, new ToolCall("c1", "long_tool", "{}"),
            new TurnContextWire(Guid.NewGuid(), room, fam.GThread, jeff, [jeff], "jules", turn), DateTimeOffset.UtcNow.AddMinutes(1),
            BudgetSeconds: 225);
        f.CommitFailure.Arm(e => e is TurnStepRetried r && r.TurnId == turn);
        var writer = f.Host.Services.GetRequiredService<TurnWriter>();

        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await writer.WriteAsync(fam.GThread, turn, _ => true, async w =>
            {
                w.Stream.AppendOne(new TurnStepRetried(turn, 1, 1, "test", DateTimeOffset.UtcNow));
                await using var scope = f.Host.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IMessageBus>().EndpointFor(ToolSends.LongQueue).SendAsync(message);
            }, CancellationToken.None);
        }));

        f.CommitFailure.Fired.ShouldBe(1);
        // One write committed, but two messages went out: the failed attempt's is an orphan, and the call is sent twice.
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStepRetried>().Count(r => r.TurnId == turn).ShouldBe(1);
        SandboxTraffic(tracked).ShouldBe((2, 2));
    }
}
