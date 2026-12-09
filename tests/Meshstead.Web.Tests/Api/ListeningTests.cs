using System.Text.Json;
using Marten;
using Meshstead.Addressing;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class ListeningTests(MeshsteadFixture f) : IAsyncLifetime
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

    // ---- Send away stops a listening turn at its next step (plan v5, Task 1) -------------------------------------------
    //
    // Jeff and Amanda in G, jules listening after "@jules hi", Amanda's message untagged: a listening (Optional) turn. Its steps
    // ask for echo_tool (a Read tool, so a listening turn may run it). A later step's model call is held while the room changes.

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private EngagementSettings Engagement => f.Host.Services.GetRequiredService<EngagementSettings>();

    private async Task<Family> EngagedAsync()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["echo_tool"]);
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");
        return fam;
    }

    private static FakeStep Echoes(string id) => new(Calls: [new FakeCall(id, "echo_tool", $$"""{"text":"{{id}}"}""")]);

    private Task PostAsync(Guid person, Guid thread, string text) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Post.Json(new { text }).ToUrl($"/api/threads/{thread}/messages"); s.StatusCodeShouldBe(202); });

    /// <summary>Holds the model call <paramref name="later"/> calls from now (1 is the next): its reached signal, and its release.</summary>
    private (TaskCompletionSource Reached, TaskCompletionSource Release) HoldCall(int later)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.HoldCall(f.Model.Calls.Count + later, reached, release);
        return (reached, release);
    }

    /// <summary>Runs <paramref name="act"/> and waits until everything it set off has finished: what was sent is in the session.</summary>
    private Task<ITrackedSession> TrackAsync(Func<Task> act) =>
        f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(_ => act()));

    private async Task<HubClient> JoinedAsync(Guid person, Guid thread)
    {
        var client = await HubClient.ConnectAsync(f, person);
        await client.JoinAsync(thread);
        return client;
    }

    private static bool Is(string name, JsonElement p, string expected, Guid turn) =>
        name == expected && p.ValueKind == JsonValueKind.Object && p.TryGetProperty("turnId", out var t) && t.ValueKind == JsonValueKind.String && t.GetGuid() == turn;

    /// <summary>jules's listening lapses by drift (kept short), not by a Send away: it is in neither Engaged nor Dismissed.</summary>
    private async Task DriftAsync(Family fam)
    {
        Engagement.DriftMessages = 1;
        await PostAsync(fam.Jeff, fam.GThread, "lol nice");
        await PostAsync(fam.Jeff, fam.GThread, "brb coffee");
        await using var q = f.Query();
        var thread = (await q.LoadAsync<ConversationThread>(fam.GThread))!;
        thread.Engaged.ShouldNotContainKey("jules");
        thread.Dismissed.ShouldNotContain("jules", "a lapse, not a Send away");
    }

    /// <summary>The turn's step <paramref name="step"/> call <paramref name="callId"/>: how it ended.</summary>
    private static ToolCallCompleted EndOf(IReadOnlyList<object> events, Guid turn, int step, string callId)
    {
        events.OfType<TurnStepDecided>().Single(d => d.TurnId == turn && d.Step == step).Calls.ShouldContain(c => c.CallId == callId);
        return events.OfType<ToolCallCompleted>().Single(c => c.TurnId == turn && c.CallId == callId);
    }

    [Fact]
    public async Task sent_away_between_steps_sends_no_more_calls_and_ends()
    {
        var fam = await EngagedAsync();
        await using var amanda = await JoinedAsync(fam.Amanda, fam.GThread);
        f.Model.Script(Echoes("c1"), Echoes("c2"));
        var (reached, release) = HoldCall(2); // step 2's
        var before = (await f.AgentMessagesAsync(fam.GThread)).Count;

        var tracked = await TrackAsync(async () =>
        {
            await PostAsync(fam.Amanda, fam.GThread, "can you check the page?");
            await reached.Task.WaitAsync(Wait);
            await SendAwayAsync(fam.Amanda, fam.GThread, "jules", 204);
            release.SetResult();
        });

        f.Tools.Echo.Runs.ShouldBe(1, "step 1's call ran; step 2's was never sent");
        var events = await f.ThreadEventsAsync(fam.GThread);
        var started = events.OfType<TurnStarted>().Last();
        started.Mode.ShouldBe(TurnMode.Optional);
        var turn = started.TurnId;
        var ended = EndOf(events, turn, 2, "c2");
        (ended.Outcome, ended.Content).ShouldBe((ToolOutcome.Refused, "You were sent away, so this was not run."));
        events.OfType<TurnPassed>().ShouldHaveSingleItem().ShouldBe(new TurnPassed(turn, "sent-away"));
        tracked.Sent.MessagesOf<ExecuteTool>().Select(e => e.Call.CallId).ShouldBe(["c1"]);
        tracked.Sent.MessagesOf<DecideNext>().ShouldNotContain(d => d.TurnId == turn && d.Step == 3);
        tracked.Sent.MessagesOf<SettleCheckpoint>().ShouldContain(s => s.TurnId == turn);
        (await f.AgentMessagesAsync(fam.GThread)).Count.ShouldBe(before, "nothing is posted");
        await amanda.WaitForAsync((n, p) => Is(n, p, "turnCompleted", turn));
    }

    /// <summary>
    /// F1: after Send away, someone names the agent (the natural reply to a stop that has not visibly stopped yet). Naming brings it
    /// back for new turns only: the turn it was sent away from still stops at its next step.
    /// </summary>
    [Theory]
    [InlineData("jules stop")]
    [InlineData("@jules stop")]
    [InlineData("why is Jules still going?")]
    public async Task naming_the_agent_after_send_away_does_not_bring_back_the_stopped_turn(string text)
    {
        var fam = await EngagedAsync();
        f.Model.Script(Echoes("c1"), Echoes("c2"));
        var (reached, release) = HoldCall(2); // step 2's
        Guid turn = default;

        var tracked = await TrackAsync(async () =>
        {
            await PostAsync(fam.Amanda, fam.GThread, "can you check the page?");
            await reached.Task.WaitAsync(Wait);
            turn = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().Last().TurnId;
            await SendAwayAsync(fam.Amanda, fam.GThread, "jules", 204);
            await PostAsync(fam.Jeff, fam.GThread, text);
            await using (var q = f.Query())
                (await q.LoadAsync<ConversationThread>(fam.GThread))!.Dismissed.ShouldNotContain("jules", "the premise: named again");
            release.SetResult();
        });

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnStarted>().Single(t => t.TurnId == turn).Mode.ShouldBe(TurnMode.Optional);
        tracked.Sent.MessagesOf<ExecuteTool>().Where(e => e.TurnId == turn).Select(e => e.Call.CallId).ShouldBe(["c1"]);
        EndOf(events, turn, 2, "c2").Content.ShouldBe(Approvals.SentAway);
        events.OfType<TurnPassed>().ShouldContain(new TurnPassed(turn, "sent-away"));
        events.OfType<MessagePosted>().ShouldNotContain(m => m.TurnId == turn);
        f.Tools.Echo.Runs.ShouldBe(1);
    }

    /// <summary>The control for F1: once named again, a listening turn that starts after that runs and posts.</summary>
    [Fact]
    public async Task a_listening_turn_started_after_the_agent_is_named_again_runs()
    {
        var fam = await EngagedAsync();
        await SendAwayAsync(fam.Amanda, fam.GThread, "jules", 204);
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules you can come back");
        f.Model.Script(Echoes("c1"), new FakeStep("checked"));

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "can you check the page?");

        var events = await f.ThreadEventsAsync(fam.GThread);
        var started = events.OfType<TurnStarted>().Last();
        started.Mode.ShouldBe(TurnMode.Optional);
        f.Tools.Echo.Runs.ShouldBe(1);
        (await f.AgentMessagesAsync(fam.GThread)).Last().Text.ShouldBe("checked");
        events.OfType<TurnPassed>().ShouldNotContain(p => p.TurnId == started.TurnId);
    }

    [Fact]
    public async Task sent_away_while_the_step_waits_for_the_lock_is_seen()
    {
        var fam = await EngagedAsync();
        // A listening turn for Amanda's message, through step 1 (an echo_tool call that ran), so its next step is 2.
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "can you check the page?");
        var turn = TurnIds.ForTrigger(trigger, "jules").Value;
        var now = DateTimeOffset.UtcNow;
        await using (var seed = f.Host.DocumentStore().LightweightSession())
        {
            seed.Events.Append(fam.GThread,
                new TurnStarted(turn, fam.Amanda, "jules", trigger, TurnMode.Optional, now, Audience: [fam.Jeff, fam.Amanda]),
                new TurnStepDecided(turn, 1, trigger, "jules", null, [new RequestedCall("c1", "echo_tool", """{"text":"c1"}""")], null, now),
                new ToolCallCompleted(turn, 1, "c1", ToolOutcome.Succeeded, "c1", $"room:{fam.G}", false, now));
            await seed.SaveChangesAsync();
        }
        f.Model.Script(Echoes("c2"));
        var (reached, release) = HoldCall(1);

        var run = f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(new DecideNext(fam.GThread, turn, 2));
        await reached.Task.WaitAsync(Wait);
        // The model has answered, and jules was not sent away, when the step goes to write it: a holder has the chat's lock.
        await using (var holder = f.Host.DocumentStore().LightweightSession())
        {
            var stream = await holder.Events.FetchForExclusiveWriting<ConversationThread>(fam.GThread);
            stream.Aggregate!.Dismissed.ShouldNotContain("jules");
            release.SetResult();
            await f.UntilWaitingOnLockAsync("the step's write", orDone: run);
            run.IsCompleted.ShouldBeFalse("the step waits on the lock");
            stream.AppendOne(new AgentDisengaged("jules", DisengageReason.Dismissed, fam.Amanda, DateTimeOffset.UtcNow));
            await holder.SaveChangesAsync();
        }
        var tracked = await run;

        f.Tools.Echo.Runs.ShouldBe(0);
        var events = await f.ThreadEventsAsync(fam.GThread);
        var ended = EndOf(events, turn, 2, "c2");
        (ended.Outcome, ended.Content).ShouldBe((ToolOutcome.Refused, Approvals.SentAway));
        events.OfType<TurnPassed>().ShouldHaveSingleItem().ShouldBe(new TurnPassed(turn, Approvals.SentAwayReason));
        tracked.Sent.MessagesOf<ExecuteTool>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_listening_turn_whose_listening_lapsed_between_steps_carries_on()
    {
        var fam = await EngagedAsync();
        f.Model.Script(Echoes("c1"), Echoes("c2"), new FakeStep(Text: "REPLY-MARKER"));
        var (reached, release) = HoldCall(2); // step 2's
        var before = (await f.AgentMessagesAsync(fam.GThread)).Count;

        var tracked = await TrackAsync(async () =>
        {
            await PostAsync(fam.Amanda, fam.GThread, "can you check the page?");
            await reached.Task.WaitAsync(Wait);
            await DriftAsync(fam);
            release.SetResult();
        });

        f.Tools.Echo.Runs.ShouldBe(2, "a lapse matters only at a turn's start");
        var events = await f.ThreadEventsAsync(fam.GThread);
        var started = events.OfType<TurnStarted>().Last();
        started.Mode.ShouldBe(TurnMode.Optional);
        EndOf(events, started.TurnId, 2, "c2").Outcome.ShouldBe(ToolOutcome.Succeeded);
        tracked.Sent.MessagesOf<ExecuteTool>().Select(e => e.Call.CallId).ShouldBe(["c1", "c2"]);
        var reply = (await f.AgentMessagesAsync(fam.GThread)).Skip(before).ShouldHaveSingleItem();
        (reply.Text, reply.TurnId).ShouldBe(("REPLY-MARKER", started.TurnId));
        events.OfType<TurnCompleted>().ShouldContain(c => c.TurnId == started.TurnId);
        events.OfType<TurnPassed>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_listening_turn_whose_listening_lapsed_while_thinking_posts_its_reply()
    {
        var fam = await EngagedAsync();
        f.Model.Script(Echoes("c1"), new FakeStep(Text: "REPLY-MARKER"));
        var (reached, release) = HoldCall(2); // the final call, after step 1's echo
        var before = (await f.AgentMessagesAsync(fam.GThread)).Count;

        await TrackAsync(async () =>
        {
            await PostAsync(fam.Amanda, fam.GThread, "can you check the page?");
            await reached.Task.WaitAsync(Wait);
            await DriftAsync(fam);
            release.SetResult();
        });

        var events = await f.ThreadEventsAsync(fam.GThread);
        var started = events.OfType<TurnStarted>().Last();
        started.Mode.ShouldBe(TurnMode.Optional);
        var reply = (await f.AgentMessagesAsync(fam.GThread)).Skip(before).ShouldHaveSingleItem();
        (reply.Text, reply.TurnId).ShouldBe(("REPLY-MARKER", started.TurnId));
        var posted = events.ToList().FindIndex(e => e is MessagePosted m && m.TurnId == started.TurnId);
        var completed = events.ToList().FindIndex(e => e is TurnCompleted c && c.TurnId == started.TurnId);
        posted.ShouldBeGreaterThanOrEqualTo(0);
        completed.ShouldBe(posted + 1, "the reply is posted, then the turn completes");
        events.OfType<TurnPassed>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_named_turn_whose_agent_is_sent_away_keeps_working()
    {
        var fam = await EngagedAsync();
        await using var amanda = await JoinedAsync(fam.Amanda, fam.GThread);
        f.Model.Script(Echoes("c1"), Echoes("c2"), new FakeStep("all checked"));
        var (reached, release) = HoldCall(2); // step 2's

        var tracked = await TrackAsync(async () =>
        {
            await PostAsync(fam.Amanda, fam.GThread, "@jules can you check the page?");
            await reached.Task.WaitAsync(Wait);
            await SendAwayAsync(fam.Amanda, fam.GThread, "jules", 204);
            release.SetResult();
        });

        f.Tools.Echo.Runs.ShouldBe(2, "Send away does not stop a named turn");
        var events = await f.ThreadEventsAsync(fam.GThread);
        var started = events.OfType<TurnStarted>().Last();
        started.Mode.ShouldBe(TurnMode.Required);
        events.OfType<AgentDisengaged>().ShouldContain(d => d.Agent == "jules" && d.Reason == DisengageReason.Dismissed);
        EndOf(events, started.TurnId, 2, "c2").Outcome.ShouldBe(ToolOutcome.Succeeded);
        tracked.Sent.MessagesOf<ExecuteTool>().Select(e => e.Call.CallId).ShouldBe(["c1", "c2"]);
        (await f.AgentMessagesAsync(fam.GThread)).Last().Text.ShouldBe("all checked");
        events.OfType<TurnCompleted>().ShouldContain(c => c.TurnId == started.TurnId);
        events.OfType<TurnPassed>().ShouldBeEmpty();
        // Its bubble never says listening (trap 8): no Send away is offered on a named job, though its steps sent calls.
        await amanda.WaitForAsync((n, p) => Is(n, p, "turnCompleted", started.TurnId));
        amanda.Received.Where(r => Is(r.Name, r.Payload, "turnStarted", started.TurnId))
            .Select(r => r.Payload.TryGetProperty("listening", out _)).ShouldBe([false]);
    }

    /// <summary>The acting sentence's own condition: a listener offered only tools that read is not told it can change things.</summary>
    [Fact]
    public async Task a_listener_offered_only_tools_that_read_is_not_told_it_can_change_things()
    {
        var fam = await EngagedAsync();
        var first = f.Model.Calls.Count;

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "can you check the page?");

        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().Last().Mode.ShouldBe(TurnMode.Optional);
        f.Model.OfferedTools[first].Select(t => t.Name).ShouldBe(["artifact_read", "echo_tool", "react_to_message", "send_message", "stay_quiet"]);
        var tail = f.Model.Calls[first].TailText();
        tail.ShouldContain("## Listening", Case.Sensitive);
        tail.ShouldNotContain("You can change things", Case.Sensitive);
    }

    // ---- Send away always lands (plan v5, Task 2) ------------------------------------------------------------------------------

    /// <summary>
    /// F2: jules's listening lapsed by drift while its listening turn works, so the Listening list no longer shows it. A Send away
    /// still records the dismissal, and the turn's next step stops (Task 1).
    /// </summary>
    [Fact]
    public async Task an_agent_whose_listening_lapsed_can_still_be_sent_away()
    {
        var fam = await EngagedAsync();
        f.Model.Script(Echoes("c1"), Echoes("c2"));
        var (reached, release) = HoldCall(2); // step 2's
        var count = 0;

        await TrackAsync(async () =>
        {
            await PostAsync(fam.Amanda, fam.GThread, "can you check the page?");
            await reached.Task.WaitAsync(Wait);
            await DriftAsync(fam);
            count = (await f.ThreadEventsAsync(fam.GThread)).Count;
            await SendAwayAsync(fam.Amanda, fam.GThread, "jules", 204);
            release.SetResult();
        });

        f.Tools.Echo.Runs.ShouldBe(1, "step 2's call was never sent");
        var events = await f.ThreadEventsAsync(fam.GThread);
        // Recorded by the Send away itself, while the step was held: the first thing after the lapse.
        var ended = events.Skip(count).First().ShouldBeOfType<AgentDisengaged>();
        (ended.Agent, ended.Reason, ended.By).ShouldBe(("jules", DisengageReason.Dismissed, (Guid?)fam.Amanda));
        var turn = events.OfType<TurnStarted>().Last().TurnId;
        EndOf(events, turn, 2, "c2").Content.ShouldBe(Approvals.SentAway);
        events.OfType<TurnPassed>().ShouldHaveSingleItem().ShouldBe(new TurnPassed(turn, Approvals.SentAwayReason));
    }

    public enum CannotMatter { AlreadySentAway, NotInTheRoom, PrivateRoom }

    /// <summary>
    /// A Send away that cannot matter is a 204 that records and sends nothing: an agent already sent away and not named since (no card
    /// can have been asked since, so none is left to withdraw), an agent that is not in the room (nothing arbitrary is kept), and any
    /// agent in a private room (it never listens there, and a dismissal would change what the room's sole person can say to it).
    /// </summary>
    [Theory]
    [InlineData(CannotMatter.AlreadySentAway)]
    [InlineData(CannotMatter.NotInTheRoom)]
    [InlineData(CannotMatter.PrivateRoom)]
    public async Task send_away_records_nothing_when_it_cannot_matter(CannotMatter row)
    {
        var fam = await EngagedAsync();
        var (thread, agent) = row switch
        {
            CannotMatter.NotInTheRoom => (fam.GThread, "sage"),
            CannotMatter.PrivateRoom => (fam.PJThread, "jules"),
            _ => (fam.GThread, "jules"),
        };
        if (row == CannotMatter.NotInTheRoom)
            await f.CreateAgentAsync(fam.Jeff, id: "sage", provider: "fake", displayName: "Sage");
        if (row == CannotMatter.PrivateRoom)
            await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");
        if (row == CannotMatter.AlreadySentAway)
            await SendAwayAsync(fam.Amanda, fam.GThread, "jules", 204);
        await using (var q = f.Query())
        {
            (await q.LoadAsync<ConversationThread>(thread))!.Dismissed.Contains(agent).ShouldBe(row == CannotMatter.AlreadySentAway, "the row's premise");
            // Only the room-agent row has an agent the room does not have: the private row is a no-op for being private.
            (await q.LoadAsync<Room>(row == CannotMatter.PrivateRoom ? fam.PJ : fam.G))!.Agents.Contains(agent).ShouldBe(row != CannotMatter.NotInTheRoom, "the row's premise");
        }
        var before = (await f.ThreadEventsAsync(thread)).Count;

        // The private room is Jeff's own.
        var caller = row == CannotMatter.PrivateRoom ? fam.Jeff : fam.Amanda;
        var tracked = await TrackAsync(() => SendAwayAsync(caller, thread, agent, 204));

        (await f.ThreadEventsAsync(thread)).Count.ShouldBe(before, "nothing is recorded");
        tracked.Sent.AllMessages().ShouldBeEmpty();
    }

    /// <summary>
    /// A job's post (scheduling S1, Task 2) is not a person speaking: it moves neither the drift count nor the idle clock of an agent
    /// listening in the chat, and no listening turn starts on it.
    /// </summary>
    [Fact]
    public async Task a_job_post_neither_drifts_nor_wakes_a_listener()
    {
        // Two members and the agent in a shared room; naming the agent sets it listening.
        var w = await f.SkillWorldAsync(provider: "fake");
        var thread = await f.StartThreadAsync(w.MemberA, w.Shared);
        await f.PostAndWaitAsync(w.MemberA, thread, $"@{SkillWorld.Agent} hi");
        async Task<Engagement> ListeningAsync()
        {
            await using var q = f.Query();
            return (await q.LoadAsync<ConversationThread>(thread))!.Engaged[SkillWorld.Agent];
        }
        var before = await ListeningAsync();
        var turns = (await f.ThreadEventsAsync(thread)).OfType<TurnQueued>().Count();
        var calls = f.Model.Calls.Count;

        foreach (var part in new[] { JobPart.Trigger, JobPart.Output, JobPart.Notice })
            await f.SeedJobPostAsync(thread, w.MemberA, Guid.NewGuid(), "Nothing changed.", part);

        var after = await ListeningAsync();
        (after.PeopleMessagesSince, after.LastActivity).ShouldBe((before.PeopleMessagesSince, before.LastActivity));
        (await f.ThreadEventsAsync(thread)).OfType<TurnQueued>().Count().ShouldBe(turns);
        f.Model.Calls.Count.ShouldBe(calls);

        // Control: a person's message counts towards drift, and the listening agent gets a turn on it.
        await f.PostAndWaitAsync(w.MemberB, thread, "and the rest?");
        (await ListeningAsync()).PeopleMessagesSince.ShouldBe(before.PeopleMessagesSince + 1);
        (await f.ThreadEventsAsync(thread)).OfType<TurnQueued>().Count().ShouldBe(turns + 1);
    }
}
