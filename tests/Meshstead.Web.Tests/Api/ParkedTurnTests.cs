using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.AI;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A turn waiting on an approval is parked: it holds no worker and not the thread, nothing but its expiry and
/// its claim's watchdog is scheduled for it, and it takes the thread back when the approval is answered.
/// </summary>
[Collection("meshstead")]
public class ParkedTurnTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly string[] AgentTools = ["danger_tool", "room_danger_tool", "echo_tool"];
    private static TimeSpan Lease => TurnSettings.Lease(TurnSettings.DefaultTimeout);

    private Task<Family> FamilyAsync(params string[] extra) => f.FamilyAsync(provider: "fake", tools: [.. AgentTools, .. extra]);

    private async Task<(ITrackedSession Tracked, ApprovalRequested Asked)> AskAsync(Guid person, Guid thread, string tool = "danger_tool")
    {
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", tool, "{}")]));
        // Whenever the turn carries on, its next step answers this; anything else a test scripts comes first.
        f.Model.Reply = _ => "all done";
        var tracked = await f.PostTrackedAsync(person, thread, "@jules please do it");
        return (tracked, (await f.ThreadEventsAsync(thread)).OfType<ApprovalRequested>().Last());
    }

    private async Task<TurnRecord> RecordAsync(Guid turn)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<TurnRecord>(turn))!;
    }

    private async Task AppendAsync(Guid thread, params object[] events)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.Append(thread, events);
        await session.SaveChangesAsync();
    }

    private async Task<ITrackedSession> DecideTrackedAsync(Guid person, Guid thread, ApprovalRequested a, string verb) =>
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s =>
            {
                s.AsPerson(person);
                s.Post.Url($"/api/threads/{thread}/approvals/{a.TurnId}/{a.CallId}/{verb}");
                s.StatusCodeShouldBe(204);
            })));

    private static List<FunctionResultContent> Results(IList<ChatMessage> call) =>
        call.Where(m => m.Role == ChatRole.Tool).SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToList();

    private async Task SetRoomAsync(Guid roomId, params Guid[] people)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        var room = (await session.LoadAsync<Room>(roomId))!;
        room.People = [.. people];
        session.Store(room);
        await session.SaveChangesAsync();
    }

    private Task SendSentinelAsync(HubClient client) =>
        f.Host.Services.GetRequiredService<IHubContext<ChatHub>>().Clients.Client(client.Connection.ConnectionId!).SendAsync("sentinel", new { });

    [Fact]
    public async Task while_it_waits_the_turn_holds_nothing()
    {
        var fam = await FamilyAsync();
        var (tracked, asked) = await AskAsync(fam.Amanda, fam.GThread);

        (await RecordAsync(asked.TurnId)).Status.ShouldBe(TurnStatus.AwaitingApproval);
        await using (var q = f.Query())
            (await q.LoadAsync<ConversationThread>(fam.GThread))!.ActiveTurn.ShouldBeNull();
        var scheduled = tracked.Scheduled.Envelopes()
            .Where(e => e.Message is IThreadMessage m && m.ThreadId == fam.GThread)
            .Select(e => e.Message!)
            .ToList();
        scheduled.Count.ShouldBe(2);
        var expire = scheduled.OfType<ExpireApproval>().ShouldHaveSingleItem();
        expire.ShouldBe(new ExpireApproval(fam.GThread, asked.TurnId, "c1"));
        tracked.Scheduled.Envelopes().Single(e => e.Message is ExpireApproval).ScheduledTime.ShouldBe(asked.ExpiresAt);
        scheduled.OfType<CheckTurn>().ShouldHaveSingleItem().TurnId.ShouldBe(asked.TurnId);
        (await f.ThreadEventsAsync(fam.GThread)).Last().ShouldBeOfType<TurnParked>().TurnId.ShouldBe(asked.TurnId);

        // Another person's turn has the thread meanwhile.
        f.Model.Script(new FakeStep("hello Jeff"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        (await f.AgentMessagesAsync(fam.GThread)).ShouldHaveSingleItem().Text.ShouldBe("hello Jeff");
        (await RecordAsync(asked.TurnId)).Status.ShouldBe(TurnStatus.AwaitingApproval);
    }

    [Fact]
    public async Task the_watchdog_does_nothing_to_a_parked_turn()
    {
        var fam = await FamilyAsync();
        var (_, asked) = await AskAsync(fam.Amanda, fam.GThread);
        var before = (await f.ThreadEventsAsync(fam.GThread)).Count;

        var tracked = await f.Host.InvokeMessageAndWaitAsync(new CheckTurn(fam.GThread, asked.TurnId));

        (await f.ThreadEventsAsync(fam.GThread)).Count.ShouldBe(before);
        tracked.Scheduled.Envelopes().ShouldBeEmpty();
        (await RecordAsync(asked.TurnId)).Status.ShouldBe(TurnStatus.AwaitingApproval);
    }

    [Fact]
    public async Task a_repeat_run_turn_for_a_parked_turn_does_nothing()
    {
        var fam = await FamilyAsync();
        var (_, asked) = await AskAsync(fam.Amanda, fam.GThread);
        var trigger = (await RecordAsync(asked.TurnId)).TriggerMessageId;

        var tracked = await f.Host.InvokeMessageAndWaitAsync(new RunTurn(fam.GThread, trigger, "jules"));

        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().ShouldHaveSingleItem();
        f.Model.Calls.Count.ShouldBe(1);
        tracked.Scheduled.Envelopes().ShouldBeEmpty();
        (await RecordAsync(asked.TurnId)).Status.ShouldBe(TurnStatus.AwaitingApproval);
    }

    [Fact]
    public async Task the_waiting_call_is_shown_as_not_done_to_other_turns()
    {
        var fam = await FamilyAsync();
        await AskAsync(fam.Amanda, fam.GThread);
        f.Model.Script(new FakeStep("hello Jeff"));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        var waiting = Results(f.Model.Calls[1]).ShouldHaveSingleItem();
        waiting.CallId.ShouldBe("c1");
        waiting.Result!.ToString()!.ShouldContain("Not done yet: it is waiting for approval in the app. Do not repeat this call.");
    }

    [Fact]
    public async Task a_parked_turn_resumes_behind_a_running_one()
    {
        var fam = await FamilyAsync();
        var (_, asked) = await AskAsync(fam.Amanda, fam.GThread);
        // Jeff's turn holds the thread, inside its lease.
        var other = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "busy");
        var holder = TurnIds.ForTrigger(other, "jules").Value;
        await AppendAsync(fam.GThread, new TurnStarted(holder, fam.Jeff, "jules", other, At: DateTimeOffset.UtcNow));

        var tracked = await DecideTrackedAsync(fam.Amanda, fam.GThread, asked, "deny");

        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnResumed>().ShouldBeEmpty();
        // It waits in line, like a start, rather than polling: once, marked as a resume.
        var waiting = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnWaiting>().ShouldHaveSingleItem();
        (waiting.TurnId, waiting.Resume).ShouldBe((asked.TurnId, true));
        await using (var q = f.Query())
            (await q.LoadAsync<ConversationThread>(fam.GThread))!.Waiting.ShouldHaveSingleItem().Resume.ShouldBeTrue();
        // Its own retry is only a backstop, due when the holder's lease would end.
        var retry = tracked.Scheduled.Envelopes().Where(e => e.Message is ResumeTurn).ShouldHaveSingleItem();
        ((ResumeTurn)retry.Message!).ShouldBe(new ResumeTurn(fam.GThread, asked.TurnId));
        retry.ScheduledTime!.Value.ShouldBeGreaterThan(DateTimeOffset.UtcNow + Lease - TimeSpan.FromSeconds(30));
        f.Model.Calls.Count.ShouldBe(1);
        (await RecordAsync(holder)).Status.ShouldBe(TurnStatus.Started);

        // The holder ends: the thread is handed straight to the parked turn, without any scheduled message being played.
        // Its next model call is held, so the line can be looked at while the resumed turn is still running.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.BlockNextCall(gate);
        var writer = f.Host.Services.GetRequiredService<TurnWriter>();
        var handing = f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await writer.WriteAsync(fam.GThread, holder, _ => true,
                w => { w.Stream.AppendOne(new TurnCompleted(holder)); return ValueTask.CompletedTask; }, CancellationToken.None)));
        var deadline = DateTimeOffset.UtcNow + TurnTestData.TrackingTimeout;
        while (!(await f.ThreadEventsAsync(fam.GThread)).OfType<TurnResumed>().Any())
        {
            DateTimeOffset.UtcNow.ShouldBeLessThan(deadline, "the parked turn was never handed the thread");
            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }
        await using (var q = f.Query())
        {
            var thread = (await q.LoadAsync<ConversationThread>(fam.GThread))!;
            thread.ActiveTurn.ShouldBe(asked.TurnId);
            thread.Waiting.ShouldBeEmpty(); // resuming took it out of the line
        }
        gate.TrySetResult();
        var handed = await handing;

        handed.Executed.MessagesOf<ResumeTurn>().ShouldHaveSingleItem().TurnId.ShouldBe(asked.TurnId);
        handed.Executed.MessagesOf<RunTurn>().ShouldBeEmpty();
        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnResumed>().ShouldHaveSingleItem().TurnId.ShouldBe(asked.TurnId);
        events.Last().ShouldBe(new TurnCompleted(asked.TurnId));
        await using (var q = f.Query())
            (await q.LoadAsync<ConversationThread>(fam.GThread))!.Waiting.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_waiting_entry_written_before_resumes_existed_reads_as_a_start()
    {
        var fam = await FamilyAsync();
        var a = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "first");
        var b = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "second");
        await AppendAsync(fam.GThread,
            new TurnStarted(TurnIds.ForTrigger(a, "jules").Value, fam.Jeff, "jules", a, At: DateTimeOffset.UtcNow),
            new TurnWaiting(TurnIds.ForTrigger(b, "jules").Value, b, "jules", TurnMode.Required, false, DateTimeOffset.UtcNow));
        // Strip the field, as an event stored before it existed would be.
        var schema = f.Host.DocumentStore().Options.Events.DatabaseSchemaName;
        await using (var connection = new Npgsql.NpgsqlConnection(f.ConnectionString))
        {
            await connection.OpenAsync();
            await using var strip = new Npgsql.NpgsqlCommand(
                $"update {schema}.mt_events set data = data - 'resume' - 'Resume' where type = 'turn_waiting' and (data ? 'resume' or data ? 'Resume')", connection);
            (await strip.ExecuteNonQueryAsync()).ShouldBe(1);
        }

        var waiting = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnWaiting>().ShouldHaveSingleItem();
        waiting.Resume.ShouldBeFalse();
    }

    [Fact]
    public async Task a_parked_turn_resuming_frees_a_thread_held_past_its_lease()
    {
        var fam = await FamilyAsync();
        var (_, asked) = await AskAsync(fam.Amanda, fam.GThread);
        var other = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "stuck");
        var holder = TurnIds.ForTrigger(other, "jules").Value;
        await AppendAsync(fam.GThread, new TurnStarted(holder, fam.Jeff, "jules", other, At: DateTimeOffset.UtcNow - Lease - TimeSpan.FromSeconds(1)));

        await DecideTrackedAsync(fam.Amanda, fam.GThread, asked, "deny");

        var events = (await f.ThreadEventsAsync(fam.GThread)).ToList();
        events.OfType<TurnFailed>().ShouldHaveSingleItem().ShouldBe(new TurnFailed(holder, "interrupted"));
        events.IndexOf(events.OfType<TurnResumed>().ShouldHaveSingleItem()).ShouldBeGreaterThan(events.IndexOf(new TurnFailed(holder, "interrupted")));
        events.Last().ShouldBe(new TurnCompleted(asked.TurnId));
        (await f.AgentMessagesAsync(fam.GThread)).ShouldHaveSingleItem().Text.ShouldBe("all done");
    }

    [Fact]
    public async Task resuming_shows_the_typing_bubble_again()
    {
        var fam = await FamilyAsync();
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);
        await amanda.JoinAsync(fam.GThread);
        var (_, asked) = await AskAsync(fam.Amanda, fam.GThread);
        await amanda.WaitForAsync((n, _) => n == "approvalRequested");
        amanda.Clear();

        await DecideTrackedAsync(fam.Amanda, fam.GThread, asked, "grant");

        var started = await amanda.WaitForAsync((n, p) => n == "turnStarted" && p.GetProperty("turnId").GetGuid() == asked.TurnId);
        started.GetProperty("threadId").GetGuid().ShouldBe(fam.GThread);
        await amanda.WaitForAsync((n, _) => n == "turnCompleted");
    }

    [Fact]
    public async Task one_call_running_and_one_waiting_parks_only_when_the_running_one_ends()
    {
        var fam = await FamilyAsync("secret_tool");
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Tools.Secret.BeforeRun = async () =>
        {
            reached.TrySetResult();
            await release.Task;
        };
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "secret_tool", "{}"), new FakeCall("c2", "danger_tool", "{}")]));

        var posting = f.PostTrackedAsync(fam.Amanda, fam.GThread, "@jules both");
        await reached.Task.WaitAsync(TurnTestData.TrackingTimeout);
        // c2 is waiting on Amanda while c1 still runs: the turn keeps the thread until c1 ends.
        var deadline = DateTimeOffset.UtcNow + TurnTestData.TrackingTimeout;
        while (!(await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalRequested>().Any())
        {
            DateTimeOffset.UtcNow.ShouldBeLessThan(deadline, "the approval was never asked for");
            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }
        var turn = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().Single().TurnId;
        (await RecordAsync(turn)).Status.ShouldBe(TurnStatus.Started);
        await using (var q = f.Query())
            (await q.LoadAsync<ConversationThread>(fam.GThread))!.ActiveTurn.ShouldBe(turn);
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnParked>().ShouldBeEmpty();

        release.TrySetResult();
        await posting;

        var events = (await f.ThreadEventsAsync(fam.GThread)).ToList();
        var parked = events.IndexOf(events.OfType<TurnParked>().ShouldHaveSingleItem());
        parked.ShouldBeGreaterThan(events.IndexOf(events.OfType<ToolCallCompleted>().Single(c => c.CallId == "c1")));
        parked.ShouldBeGreaterThan(events.IndexOf(events.OfType<ApprovalRequested>().Single()));
        (await RecordAsync(turn)).Status.ShouldBe(TurnStatus.AwaitingApproval);
        f.Model.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task an_approval_card_reaches_only_those_who_may_see_it_each_with_their_own_buttons()
    {
        var fam = await FamilyAsync();
        await f.SeedMessageAsync(fam.GThread, fam.Amanda, "my appointment is on Tuesday", tags: ["health"]);
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);
        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff);
        await using var gus = await HubClient.ConnectAsync(f, fam.Gus);
        await amanda.JoinAsync(fam.GThread);
        await jeff.JoinAsync(fam.GThread);
        // Gus joined the thread while he was in the room, and has since left it (seeded, so his connection stays joined).
        await SetRoomAsync(fam.G, fam.Jeff, fam.Amanda, fam.Gus);
        await gus.JoinAsync(fam.GThread);
        await SetRoomAsync(fam.G, fam.Jeff, fam.Amanda);

        var (_, asked) = await AskAsync(fam.Amanda, fam.GThread);

        var hers = await amanda.WaitForAsync((n, _) => n == "approvalRequested");
        hers.GetProperty("canApprove").GetBoolean().ShouldBeTrue();
        hers.GetProperty("canDeny").GetBoolean().ShouldBeTrue();
        hers.GetProperty("threadId").GetGuid().ShouldBe(fam.GThread);
        hers.GetProperty("turnId").GetGuid().ShouldBe(asked.TurnId);
        hers.GetProperty("callId").GetString().ShouldBe("c1");
        hers.GetProperty("tool").GetString().ShouldBe("danger_tool");
        hers.GetProperty("owner").GetGuid().ShouldBe(fam.Amanda);
        hers.GetProperty("ownerName").GetString().ShouldBe("Amanda");
        hers.GetProperty("target").GetString().ShouldBe("person");
        var his = await jeff.WaitForAsync((n, _) => n == "approvalRequested");
        his.GetProperty("canApprove").GetBoolean().ShouldBeFalse();
        his.GetProperty("canDeny").GetBoolean().ShouldBeTrue();
        await SendSentinelAsync(gus);
        await gus.WaitForAsync((n, _) => n == "sentinel");
        gus.Received.Select(r => r.Name).ShouldBe(["sentinel"]);

        // The rule comes after the card: Jeff may no longer see it, so he is not told how it ended.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new[] { new { tag = "health", visibleOnlyTo = new[] { fam.Amanda } } }).ToUrl("/api/circle/tag-rules");
            s.StatusCodeShouldBe(204);
        });
        jeff.Clear();

        await DecideTrackedAsync(fam.Amanda, fam.GThread, asked, "deny");

        var resolved = await amanda.WaitForAsync((n, _) => n == "approvalResolved");
        resolved.GetProperty("threadId").GetGuid().ShouldBe(fam.GThread);
        resolved.GetProperty("turnId").GetGuid().ShouldBe(asked.TurnId);
        resolved.GetProperty("callId").GetString().ShouldBe("c1");
        resolved.GetProperty("granted").GetBoolean().ShouldBeFalse();
        resolved.GetProperty("reason").GetString().ShouldBe("denied");
        resolved.GetProperty("by").GetGuid().ShouldBe(fam.Amanda);
        resolved.GetProperty("byName").GetString().ShouldBe("Amanda");
        await SendSentinelAsync(jeff);
        await jeff.WaitForAsync((n, _) => n == "sentinel");
        jeff.Received.Select(r => r.Name).ShouldNotContain("approvalResolved");
    }
}
