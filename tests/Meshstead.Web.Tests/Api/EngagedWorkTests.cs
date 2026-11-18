using System.Text.Json;
using Marten;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.SignalR;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// An engaged agent's listening turn works like a named one (plan v5, Task 3): it is offered every tool, its cards go to the
/// person who wrote the message with the normal life, it is guarded by the same checks, and its work shows in a bubble. Only
/// standing rules stay named-only (G6). Jeff and Amanda in G, jules engaged by "@jules hi"; Amanda's message, untagged, is
/// the listening (Optional) turn.
/// </summary>
[Collection("meshstead")]
public class EngagedWorkTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly string[] AgentTools = ["write_tool", "danger_tool", "echo_tool", "web_fetch", "target_tool", "write_file"];

    // http: the stub web is plain HTTP on loopback. Addresses the agent writes itself, all on one host.
    private const string OnC = "http://c.example/collect?d=1";
    private const string OnC2 = "http://c.example/other?d=2";
    private const string OnC3 = "http://c.example/third?d=3";

    private TurnSettings Settings => f.Host.Services.GetRequiredService<TurnSettings>();

    private async Task<Family> EngagedAsync(Guid? thread = null)
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: AgentTools);
        await f.PostAndWaitAsync(fam.Jeff, thread ?? fam.GThread, "@jules hi");
        return fam;
    }

    private async Task<HubClient> JoinedAsync(Guid person, Guid thread)
    {
        var client = await HubClient.ConnectAsync(f, person);
        await client.JoinAsync(thread);
        return client;
    }

    private Task PostAsync(Guid person, Guid thread, string text) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Post.Json(new { text }).ToUrl($"/api/threads/{thread}/messages"); s.StatusCodeShouldBe(202); });

    private Task SendAwayAsync(Guid person, Guid thread, string agent) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Post.Url($"/api/threads/{thread}/agents/{agent}/send-away"); s.StatusCodeShouldBe(204); });

    private Task SetRoomPeopleAsync(Guid room, params Guid[] people) =>
        f.Host.Scenario(s => { s.AsPerson(people[0]); s.Put.Json(people).ToUrl($"/api/rooms/{room}/people"); s.StatusCodeShouldBe(204); });

    private Task<ITrackedSession> TrackAsync(Func<Task> act) =>
        f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(_ => act()));

    private async Task<int> DecideAsync(Guid person, Guid thread, ApprovalRequested a, string? mode = null)
    {
        var status = 0;
        await TrackAsync(async () =>
        {
            var url = $"/api/threads/{thread}/approvals/{a.TurnId}/{a.CallId}/grant" + (mode is null ? "" : $"?mode={mode}");
            var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Url(url); s.IgnoreStatusCode(); });
            status = r.Context.Response.StatusCode;
        });
        return status;
    }

    private static bool Of(JsonElement p, Guid turn) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty("turnId", out var t) && t.ValueKind == JsonValueKind.String && t.GetGuid() == turn;

    /// <summary>The names of the hub events about <paramref name="turn"/> that <paramref name="client"/> has had, in order.</summary>
    private static List<string> HubFor(HubClient client, Guid turn) => client.Received.Where(r => Of(r.Payload, turn)).Select(r => r.Name).ToList();

    /// <summary>Waits until a sentinel sent after everything else reaches <paramref name="client"/>: what it has not had by then, it was never sent.</summary>
    private async Task FencedAsync(HubClient client)
    {
        await f.Host.Services.GetRequiredService<IHubContext<ChatHub>>().Clients.Client(client.Connection.ConnectionId!).SendAsync("sentinel", new { });
        await client.WaitForAsync((n, _) => n == "sentinel");
    }

    private static TurnStarted Latest(IReadOnlyList<object> events) => events.OfType<TurnStarted>().Last();

    private void TheWebAnswers()
    {
        f.WebFetch.Resolver.Answer("c.example", "93.184.216.34");
        f.WebFetch.Web.Page("c.example", "/collect?d=1", "text/plain", "one");
        f.WebFetch.Web.Page("c.example", "/other?d=2", "text/plain", "two");
        f.WebFetch.Web.Page("c.example", "/third?d=3", "text/plain", "three");
    }

    private bool Fetched(string url)
    {
        var uri = new Uri(url);
        return f.WebFetch.Web.Requests.Contains($"{uri.Host} {uri.PathAndQuery}");
    }

    private static FakeCall Fetch(string id, string url) => new(id, "web_fetch", JsonSerializer.Serialize(new { url }));

    [Fact]
    public async Task an_engaged_listener_does_the_work_an_untagged_follow_up_asks_for()
    {
        var fam = await EngagedAsync();
        await using var amanda = await JoinedAsync(fam.Amanda, fam.GThread);
        var first = f.Model.Calls.Count;
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "write_tool", "{}")]), new FakeStep("Done: an empty cart now shows a note."));

        var tracked = await f.PostTrackedAsync(fam.Amanda, fam.GThread, "also handle the empty cart");

        var events = await f.ThreadEventsAsync(fam.GThread);
        var started = Latest(events);
        started.Mode.ShouldBe(TurnMode.Optional);
        var turn = started.TurnId;
        f.Model.OfferedTools[first].Select(t => t.Name).ShouldContain("write_tool");
        f.Tools.Write.Runs.ShouldBe(1);
        f.Model.Calls[first].TailText().ShouldContain(PromptBuilder.ActingNote, Case.Sensitive);

        // The reply posts, then the turn completes; its checkpoint is settled.
        var mine = events.Where(e => e is ITurnEvent t && t.TurnId == turn || e is MessagePosted { TurnId: { } id } && id == turn).ToList();
        var posted = mine.OfType<MessagePosted>().ShouldHaveSingleItem();
        posted.Text.ShouldBe("Done: an empty cart now shows a note.");
        mine[mine.IndexOf(posted) + 1].ShouldBe(new TurnCompleted(turn));
        tracked.Sent.MessagesOf<SettleCheckpoint>().ShouldContain(s => s.TurnId == turn);

        // On the hub: the bubble (a listening one) comes with the first tool line, and the end clears it.
        await amanda.WaitForAsync((n, p) => n == "turnCompleted" && Of(p, turn));
        var hub = HubFor(amanda, turn);
        hub.IndexOf("turnStarted").ShouldBeGreaterThanOrEqualTo(0);
        hub.IndexOf("turnStarted").ShouldBeLessThan(hub.IndexOf("toolStarted"));
        hub.IndexOf("toolStarted").ShouldBeLessThan(hub.IndexOf("turnCompleted"));
        amanda.Received.First(r => r.Name == "turnStarted" && Of(r.Payload, turn)).Payload.GetProperty("listening").GetBoolean().ShouldBeTrue();
    }

    /// <summary>
    /// Seat A's I1, the owner's ruling (b): a working listener acts on its speaker's authority, so a later message from another member
    /// never reaches its prompt (it starts its own turn); its speaker's later words do.
    /// </summary>
    [Fact]
    public async Task a_later_message_from_another_person_does_not_reach_a_running_listener()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: AgentTools);
        await SetRoomPeopleAsync(fam.G, fam.Jeff, fam.Amanda, fam.Gus);
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");
        var first = f.Model.Calls.Count;
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "echo_tool", """{"text":"x"}""")]), new FakeStep("checked"));
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.HoldCall(first + 1, reached, release); // step 1's, so the later messages land while it works

        await TrackAsync(async () =>
        {
            await PostAsync(fam.Amanda, fam.GThread, "can you check the page?");
            await reached.Task.WaitAsync(HubClient.Wait);
            await PostAsync(fam.Jeff, fam.GThread, "JEFF-LATER also delete the old notes");
            await PostAsync(fam.Gus, fam.GThread, "GUS-LATER write the config");
            await PostAsync(fam.Amanda, fam.GThread, "AMANDA-LATER and check the footer");
            release.SetResult();
        });

        var turn = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().First(t => t.Speaker == fam.Amanda);
        turn.Mode.ShouldBe(TurnMode.Optional);
        var step2 = f.Model.Calls[first + 1].Everything().ToList();
        step2.ShouldContain(t => t.Contains("AMANDA-LATER", StringComparison.Ordinal), "the speaker's later words reach the turn");
        step2.ShouldNotContain(t => t.Contains("JEFF-LATER", StringComparison.Ordinal));
        step2.ShouldNotContain(t => t.Contains("GUS-LATER", StringComparison.Ordinal));
    }

    [Fact]
    public async Task a_listeners_card_goes_to_its_speaker_with_the_normal_life()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: AgentTools);
        // Sam is in the room when the card is made, so he sees it; he is a member, not an admin, and not its speaker.
        var sam = (await f.AddPersonAsync(fam.Jeff, "Sam")).PersonId;
        await SetRoomPeopleAsync(fam.G, fam.Jeff, fam.Amanda, sam);
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));

        var tracked = await f.PostTrackedAsync(fam.Amanda, fam.GThread, "clear out the old notes");

        var events = await f.ThreadEventsAsync(fam.GThread);
        Latest(events).Mode.ShouldBe(TurnMode.Optional);
        var asked = events.OfType<ApprovalRequested>().ShouldHaveSingleItem();
        asked.Owner.ShouldBe(fam.Amanda);
        (asked.ExpiresAt - asked.At).ShouldBe(Settings.ApprovalLifetime);
        tracked.Scheduled.Envelopes().Where(e => e.Message is ExpireApproval x && x.CallId == "c1").ShouldHaveSingleItem()
            .ScheduledTime.ShouldBe(asked.ExpiresAt);

        var r = await f.Host.Scenario(s => { s.AsPerson(sam); s.Get.Url($"/api/threads/{fam.GThread}/approvals"); s.StatusCodeShouldBe(200); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        var card = json.RootElement.EnumerateArray().ShouldHaveSingleItem();
        card.GetProperty("owner").GetGuid().ShouldBe(fam.Amanda);
        card.GetProperty("canApprove").GetBoolean().ShouldBeFalse();
    }

    /// <summary>S6: the one test that is not seeded. A real listening turn parks on a real card, and Send away withdraws it.</summary>
    [Fact]
    public async Task send_away_stops_a_real_listener_parked_on_a_real_card()
    {
        var fam = await EngagedAsync();
        await using var jeff = await JoinedAsync(fam.Jeff, fam.GThread);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "clear out the old notes");
        var events = await f.ThreadEventsAsync(fam.GThread);
        var turn = Latest(events).TurnId;
        events.OfType<ApprovalRequested>().ShouldHaveSingleItem().Owner.ShouldBe(fam.Amanda);
        events.OfType<TurnParked>().ShouldContain(p => p.TurnId == turn);
        var before = events.Count;
        var said = (await f.AgentMessagesAsync(fam.GThread)).Count;
        // The resume spends one model call, and what it says is dropped.
        f.Model.Script(new FakeStep("REPLY-MARKER"));

        var tracked = await TrackAsync(() => SendAwayAsync(fam.Jeff, fam.GThread, "jules"));

        var tail = (await f.ThreadEventsAsync(fam.GThread)).Skip(before).ToList();
        var decided = tail.OfType<ApprovalDecided>().ShouldHaveSingleItem();
        decided.ShouldBe(new ApprovalDecided(turn, 1, "c1", false, null, null, "sent-away", decided.At));
        tail.OfType<TurnPassed>().ShouldHaveSingleItem().ShouldBe(new TurnPassed(turn, "sent-away"));
        f.Tools.Danger.Runs.ShouldBe(0);
        tracked.Sent.MessagesOf<ExecuteTool>().ShouldBeEmpty();
        (await f.AgentMessagesAsync(fam.GThread)).Count.ShouldBe(said, "nothing is posted");
        await jeff.WaitForAsync((n, p) => n == "turnCompleted" && Of(p, turn));
        // Its two bubbles, from the step that asked for the call and from the resume, both say it is a listening turn.
        jeff.Received.Where(r => r.Name == "turnStarted" && Of(r.Payload, turn))
            .Select(r => r.Payload.TryGetProperty("listening", out var l) && l.GetBoolean()).ShouldBe([true, true]);
        var hub = HubFor(jeff, turn);
        hub.IndexOf("approvalResolved").ShouldBeGreaterThanOrEqualTo(0);
        hub.IndexOf("approvalResolved").ShouldBeLessThan(hub.LastIndexOf("turnCompleted"));
    }

    public enum Guard { SpeakerNotInOrgWorkspaceWrite, SomeoneElsesScope, DangerCard }

    /// <summary>A card, as a person sees what it asks: never its ids or times.</summary>
    private sealed record Card(Guid Owner, string Target, string Tool, string Arguments, string Audience, string? TurnKey, string? StandingKey);

    /// <summary>How a turn's call c1 met its guards: its outcome and words, if it ended, and its card, if it asked one.</summary>
    private sealed record Met(ToolOutcome? Outcome, string? Content, Card? Card);

    private async Task<Met> MetAsync(Guid thread, Guid turn)
    {
        var events = await f.ThreadEventsAsync(thread);
        var ended = events.OfType<ToolCallCompleted>().SingleOrDefault(c => c.TurnId == turn && c.CallId == "c1");
        var asked = events.OfType<ApprovalRequested>().SingleOrDefault(a => a.TurnId == turn && a.CallId == "c1");
        return new Met(ended?.Outcome, ended?.Content, asked is null ? null
            : new Card(asked.Owner, asked.Target, asked.Tool, asked.ArgumentsJson, string.Join(",", asked.Audience.Order()), asked.TurnKey, asked.StandingKey));
    }

    /// <summary>
    /// M4, spot checks: the guards that protect authority read no mode, so an untagged turn meets exactly what the same speaker's
    /// same message with @ meets. Each row runs the two in separate threads of G and compares how call c1 came out. The argument
    /// is structural (only G6 and Send away read the mode on the authority path); these rows are samples of it.
    /// </summary>
    [Theory]
    [InlineData(Guard.SpeakerNotInOrgWorkspaceWrite)]
    [InlineData(Guard.SomeoneElsesScope)]
    [InlineData(Guard.DangerCard)]
    public async Task an_untagged_turn_meets_the_same_guards_as_the_same_message_with_at(Guard row)
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: AgentTools);
        var (speaker, call, text, expected) = row switch
        {
            // The speaker posts while in the org, and is not in it by the time the call runs (PostThenLeaveTheOrgAsync).
            Guard.SpeakerNotInOrgWorkspaceWrite => (fam.Gus, new FakeCall("c1", "write_file", """{"path":"plan.txt","content":"defaced"}"""),
                "please write the plan", new Met(ToolOutcome.Failed, "Only people in this organization can use the workspace.", null)),
            // Names nobody: a message naming a person is not a listening turn's at all.
            Guard.SomeoneElsesScope => (fam.Amanda, new FakeCall("c1", "target_tool", "{}"), "please clear that list",
                new Met(ToolOutcome.Denied, "This belongs to someone else.", null)),
            // Asked, not refused: the card itself is compared, field by field.
            _ => (fam.Amanda, new FakeCall("c1", "danger_tool", "{}"), "clear out the old notes",
                new Met(null, null, new Card(fam.Amanda, $"person:{fam.Amanda}", "danger_tool", "{}",
                    string.Join(",", new[] { fam.Jeff, fam.Amanda }.Order()), null, null))),
        };
        if (row == Guard.SpeakerNotInOrgWorkspaceWrite) await SetRoomPeopleAsync(fam.G, fam.Jeff, fam.Amanda, fam.Gus);
        else f.Tools.Target.Resolves = Meshstead.Scope.Person(new PersonId(fam.Jeff));
        Task Post(Guid thread, string message) => row == Guard.SpeakerNotInOrgWorkspaceWrite
            ? PostThenLeaveTheOrgAsync(speaker, thread, message)
            : f.PostAndWaitAsync(speaker, thread, message);

        // Untagged, with jules engaged in this thread.
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");
        f.Model.Script(new FakeStep(Calls: [call]));
        await Post(fam.GThread, text);
        var untaggedTurn = Latest(await f.ThreadEventsAsync(fam.GThread));
        untaggedTurn.Mode.ShouldBe(TurnMode.Optional);

        // The same message with @, in a thread of its own.
        var other = await f.StartThreadAsync(fam.Jeff, fam.G);
        f.Model.Script(new FakeStep(Calls: [call]));
        await Post(other, "@jules " + text);
        var namedTurn = Latest(await f.ThreadEventsAsync(other));
        namedTurn.Mode.ShouldBe(TurnMode.Required);

        var untagged = await MetAsync(fam.GThread, untaggedTurn.TurnId);
        untagged.ShouldBe(expected);
        (await MetAsync(other, namedTurn.TurnId)).ShouldBe(untagged);
    }

    /// <summary>
    /// Posts <paramref name="text"/> as <paramref name="speaker"/>, who is in the org when it is posted; while the turn's first model
    /// call is held, their stored role becomes 2 (the removed role, which this build does not know), so the call the model asks for
    /// meets the org as it is now, without them. Their role is put back once the turn is done.
    /// </summary>
    private async Task PostThenLeaveTheOrgAsync(Guid speaker, Guid thread, string text)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.HoldCall(f.Model.Calls.Count + 1, reached, release);
        await TrackAsync(async () =>
        {
            await PostAsync(speaker, thread, text);
            await reached.Task.WaitAsync(HubClient.Wait);
            await StoreRoleAsync(speaker, 2);
            release.SetResult();
        });
        await StoreRoleAsync(speaker, (int)Meshstead.Orgs.OrgRole.Member);
    }

    private async Task StoreRoleAsync(Guid person, int role)
    {
        await using var s = f.Host.DocumentStore().LightweightSession();
        s.QueueSqlCommand($"update {f.Host.DocumentStore().Options.DatabaseSchemaName}.mt_doc_person set data = jsonb_set(data, '{{Role}}', ?::jsonb) where id = ?",
            role.ToString(System.Globalization.CultureInfo.InvariantCulture), person);
        await s.SaveChangesAsync();
    }

    /// <summary>
    /// G6: "always allow" was given for an agent named with @. One rule of Amanda's: her untagged turn is put a card, her @jules
    /// turn runs by the rule.
    /// </summary>
    [Fact]
    public async Task a_standing_rule_does_not_cover_a_listening_turn_and_does_cover_the_named_one()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: AgentTools);
        TheWebAnswers();
        f.Model.Script(new FakeStep(Calls: [Fetch("c1", OnC)]));
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "@jules look it up");
        var first = (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        first.StandingKey.ShouldBe("composed-urls:host:c.example");
        (await DecideAsync(fam.Amanda, fam.GThread, first, mode: "always")).ShouldBe(204);

        // Untagged: a card, the rule unused.
        f.Model.Script(new FakeStep(Calls: [Fetch("c1", OnC2)]));
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "anyone know another link?");
        var events = await f.ThreadEventsAsync(fam.GThread);
        var listening = Latest(events);
        listening.Mode.ShouldBe(TurnMode.Optional);
        var asked = events.OfType<ApprovalRequested>().Where(a => a.TurnId == listening.TurnId).ShouldHaveSingleItem();
        (asked.Owner, asked.StandingKey).ShouldBe((fam.Amanda, first.StandingKey));
        events.OfType<ApprovalDecided>().ShouldNotContain(d => d.TurnId == listening.TurnId);
        Fetched(OnC2).ShouldBeFalse();

        // Named with @, in another thread: the rule grants it, with no card.
        var other = await f.StartThreadAsync(fam.Jeff, fam.G);
        f.Model.Script(new FakeStep(Calls: [Fetch("c1", OnC3)]));
        await f.PostAndWaitAsync(fam.Amanda, other, "@jules and one more");
        var named = await f.ThreadEventsAsync(other);
        Latest(named).Mode.ShouldBe(TurnMode.Required);
        named.OfType<ApprovalDecided>().ShouldHaveSingleItem().Mode.ShouldBe(ApprovalModes.StandingRule);
        Fetched(OnC3).ShouldBeTrue();
    }

    /// <summary>
    /// M5: "always allow" pressed on a listening turn's card makes Amanda's rule, and runs that call; but only turns that name
    /// jules with @ use the rule. Her next untagged ask still gets a card, and her next @jules ask runs by the rule.
    /// </summary>
    [Fact]
    public async Task always_allow_on_a_listening_card_makes_a_rule_only_named_turns_use()
    {
        var fam = await EngagedAsync();
        TheWebAnswers();
        f.Model.Script(new FakeStep(Calls: [Fetch("c1", OnC)]));
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "anyone know a link?");
        var events = await f.ThreadEventsAsync(fam.GThread);
        Latest(events).Mode.ShouldBe(TurnMode.Optional);
        var card = events.OfType<ApprovalRequested>().ShouldHaveSingleItem();
        (card.Owner, card.StandingKey).ShouldBe((fam.Amanda, "composed-urls:host:c.example"));

        (await DecideAsync(fam.Amanda, fam.GThread, card, mode: "always")).ShouldBe(204);
        Fetched(OnC).ShouldBeTrue();
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalDecided>().ShouldHaveSingleItem().Mode.ShouldBe(ApprovalModes.Always);

        // Untagged again, the same tool, target and key: a card, the rule unused.
        f.Model.Script(new FakeStep(Calls: [Fetch("c1", OnC2)]));
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "anyone know another link?");
        events = await f.ThreadEventsAsync(fam.GThread);
        var listening = Latest(events);
        listening.Mode.ShouldBe(TurnMode.Optional);
        var again = events.OfType<ApprovalRequested>().Where(a => a.TurnId == listening.TurnId).ShouldHaveSingleItem();
        (again.Owner, again.Tool, again.Target, again.StandingKey).ShouldBe((card.Owner, card.Tool, card.Target, card.StandingKey));
        events.OfType<ApprovalDecided>().ShouldNotContain(d => d.TurnId == listening.TurnId);
        Fetched(OnC2).ShouldBeFalse();

        // Named with @, in another thread: the rule grants it, with no card waiting.
        var other = await f.StartThreadAsync(fam.Jeff, fam.G);
        f.Model.Script(new FakeStep(Calls: [Fetch("c1", OnC3)]));
        await f.PostAndWaitAsync(fam.Amanda, other, "@jules and one more");
        var named = await f.ThreadEventsAsync(other);
        Latest(named).Mode.ShouldBe(TurnMode.Required);
        named.OfType<ApprovalDecided>().ShouldHaveSingleItem().Mode.ShouldBe(ApprovalModes.StandingRule);
        Fetched(OnC3).ShouldBeTrue();
    }

    /// <summary>G7: "On it" beside a call is not the reply. The call runs; the words are kept on the step, never posted.</summary>
    [Fact]
    public async Task send_message_beside_a_tool_call_runs_the_call()
    {
        var fam = await EngagedAsync();
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("s1", "send_message", """{"text":"On it"}"""), new FakeCall("c1", "write_tool", "{}")]),
            new FakeStep("Done."));

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "also handle the empty cart");

        f.Tools.Write.Runs.ShouldBe(1);
        var events = await f.ThreadEventsAsync(fam.GThread);
        var turn = Latest(events).TurnId;
        var step = events.OfType<TurnStepDecided>().Single(d => d.TurnId == turn && d.Step == 1);
        step.Calls.Select(c => c.Tool).ShouldBe(["write_tool"]);
        step.UnpostedText.ShouldBe("On it");
        (await f.AgentMessagesAsync(fam.GThread)).Select(m => m.Text).ShouldBe(["ok", "Done."]);
    }

    [Fact]
    public async Task stay_quiet_beside_a_tool_call_runs_nothing()
    {
        var fam = await EngagedAsync();
        f.Model.Script(new FakeStep(Calls: [new FakeCall("q1", "stay_quiet", "{}"), new FakeCall("c1", "write_tool", "{}")]));

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "lol nice");

        f.Tools.Write.Runs.ShouldBe(0);
        var events = await f.ThreadEventsAsync(fam.GThread);
        var turn = Latest(events).TurnId;
        events.OfType<TurnStepDecided>().Single(d => d.TurnId == turn).Calls.ShouldBeEmpty();
        events.OfType<TurnPassed>().ShouldHaveSingleItem().TurnId.ShouldBe(turn);
    }

    [Fact]
    public async Task a_listening_turn_at_the_step_limit_without_an_answer_fails_for_everyone()
    {
        var fam = await EngagedAsync();
        Settings.MaxSteps = 1;
        await using var amanda = await JoinedAsync(fam.Amanda, fam.GThread); // a member, not an admin
        // Step 1 uses its one tool step; step 2, past the limit, stays quiet: no answer.
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "echo_tool", """{"text":"x"}""")]));

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "can you check the page?");

        var events = await f.ThreadEventsAsync(fam.GThread);
        var turn = Latest(events).TurnId;
        events.OfType<TurnFailed>().ShouldHaveSingleItem().ShouldBe(new TurnFailed(turn, "step limit: no answer after 1 tool steps"));
        events.OfType<TurnPassed>().ShouldBeEmpty();
        var failed = await amanda.WaitForAsync((n, p) => n == "turnFailed" && Of(p, turn));
        // Not the generic "couldn't answer": the person is told what happened (the step limit) and how to go on.
        failed.GetProperty("message").GetString().ShouldBe(
            "Jules used up its 1 step on this and stopped before giving an answer. Say \"continue\" and it will carry on from there.");
        failed.TryGetProperty("detail", out _).ShouldBeFalse("the reason is for admins");
    }

    /// <summary>
    /// Seat A's M1: sent away while its step past the limit thinks, and then no answer. It was sent away, so it says nothing: it
    /// passes "sent-away" and nobody is shown a failure.
    /// </summary>
    [Fact]
    public async Task a_listener_sent_away_while_its_last_step_thinks_passes_instead_of_failing()
    {
        var fam = await EngagedAsync();
        Settings.MaxSteps = 1;
        await using var amanda = await JoinedAsync(fam.Amanda, fam.GThread);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "echo_tool", """{"text":"x"}""")]));
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.HoldCall(f.Model.Calls.Count + 2, reached, release); // step 2's, past the limit

        await TrackAsync(async () =>
        {
            await PostAsync(fam.Amanda, fam.GThread, "can you check the page?");
            await reached.Task.WaitAsync(HubClient.Wait);
            await SendAwayAsync(fam.Amanda, fam.GThread, "jules");
            release.SetResult();
        });

        var events = await f.ThreadEventsAsync(fam.GThread);
        var turn = Latest(events).TurnId;
        events.OfType<TurnPassed>().ShouldHaveSingleItem().ShouldBe(new TurnPassed(turn, "sent-away"));
        events.OfType<TurnFailed>().ShouldBeEmpty();
        await amanda.WaitForAsync((n, p) => n == "turnCompleted" && Of(p, turn));
        await FencedAsync(amanda);
        HubFor(amanda, turn).ShouldNotContain("turnFailed");
    }

    [Fact]
    public async Task a_listening_turn_that_worked_and_stays_quiet_is_settled_and_clears_its_bubble()
    {
        var fam = await EngagedAsync();
        await using var amanda = await JoinedAsync(fam.Amanda, fam.GThread);
        // Echo at step 1; step 2 stays quiet (nothing scripted).
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "echo_tool", """{"text":"x"}""")]));

        var tracked = await f.PostTrackedAsync(fam.Amanda, fam.GThread, "can you check the page?");

        var events = await f.ThreadEventsAsync(fam.GThread);
        var turn = Latest(events).TurnId;
        events.OfType<TurnPassed>().ShouldHaveSingleItem().ShouldBe(new TurnPassed(turn));
        tracked.Sent.MessagesOf<SettleCheckpoint>().ShouldContain(s => s.TurnId == turn);
        (await f.AgentMessagesAsync(fam.GThread)).Select(m => m.Text).ShouldBe(["ok"]);
        await amanda.WaitForAsync((n, p) => n == "turnCompleted" && Of(p, turn));
    }

    public enum AtOnce { StaysQuiet, SentAwayBeforeItsCalls }

    /// <summary>
    /// The control: a listening turn that ends at its first step ran no tool and showed no bubble, so it sends neither
    /// turnStarted nor turnCompleted. Both pass sites agree (the reply write, and the step write's Send-away stop).
    /// </summary>
    [Theory]
    [InlineData(AtOnce.StaysQuiet)]
    [InlineData(AtOnce.SentAwayBeforeItsCalls)]
    public async Task a_listening_turn_that_passes_at_once_shows_nothing(AtOnce row)
    {
        var fam = await EngagedAsync();
        await using var amanda = await JoinedAsync(fam.Amanda, fam.GThread);

        if (row == AtOnce.StaysQuiet)
            await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "lol nice");
        else
        {
            // Step 1's call is held while jules is sent away: the step's write sees it, and nothing it asked for is sent.
            f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "echo_tool", """{"text":"x"}""")]));
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Model.HoldCall(f.Model.Calls.Count + 1, reached, release);
            await TrackAsync(async () =>
            {
                await PostAsync(fam.Amanda, fam.GThread, "can you check the page?");
                await reached.Task.WaitAsync(HubClient.Wait);
                await SendAwayAsync(fam.Amanda, fam.GThread, "jules");
                release.SetResult();
            });
        }

        var events = await f.ThreadEventsAsync(fam.GThread);
        var turn = Latest(events).TurnId;
        events.OfType<TurnPassed>().ShouldHaveSingleItem().ShouldBe(new TurnPassed(turn, row == AtOnce.StaysQuiet ? null : "sent-away"));
        f.Tools.Echo.Runs.ShouldBe(0);
        await FencedAsync(amanda);
        HubFor(amanda, turn).ShouldBeEmpty();
    }
}
