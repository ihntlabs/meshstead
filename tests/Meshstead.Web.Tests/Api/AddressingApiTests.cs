using Alba;
using Marten;
using Meshstead.Rooms;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class AddressingApiTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private IDocumentStore Store => f.Host.DocumentStore();

    [Fact]
    public async Task unnamed_shared_room_message_runs_no_turn()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "dinner at 6?");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnQueued>().ShouldBeEmpty();
        events.OfType<TurnStarted>().ShouldBeEmpty();
        f.Model.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task the_only_person_in_a_room_with_two_agents_naming_nobody_is_answered_by_both_and_they_keep_listening()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.CreateAgentAsync(fam.Jeff, id: "sage", provider: "fake", displayName: "Sage");
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Just Jeff", [fam.Jeff], ["jules", "sage"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        f.Model.SendMessage = n => n == 1 ? "Hi, Jeff." : null; // one agent speaks, the other passes: both ran

        await f.PostAndWaitAsync(fam.Jeff, thread, "Hey guys.");

        var events = await f.ThreadEventsAsync(thread);
        var message = events.OfType<MessagePosted>().Where(m => m.AuthorKind == AuthorKind.Person).ShouldHaveSingleItem();
        var queued = events.OfType<TurnQueued>().ToList();
        queued.Select(q => q.Agent).ShouldBe(["jules", "sage"]);
        queued.ShouldAllBe(q => q.Mode == TurnMode.Optional && q.TriggerMessageId == message.MessageId);
        events.OfType<AgentEngaged>().Select(e => e.Agent).ShouldBe(["jules", "sage"], "each agent starts listening, so its optional turn may run");
        events.OfType<TurnSkipped>().ShouldBeEmpty();
        events.OfType<TurnStarted>().Select(t => t.Agent).ShouldBe(["jules", "sage"], ignoreOrder: true);
        (events.OfType<TurnCompleted>().Count() + events.OfType<TurnPassed>().Count()).ShouldBe(2);
        f.Model.Calls.Count.ShouldBe(2);
        (await f.AgentMessagesAsync(thread)).Select(m => m.Text).ShouldBe(["Hi, Jeff."]);

        // A second message naming nobody: both are listening already, so no new engagement, and both are given a turn again.
        var before = events.Count;
        await f.PostAndWaitAsync(fam.Jeff, thread, "and what do you think?");

        var after = (await f.ThreadEventsAsync(thread)).Skip(before).ToList();
        after.OfType<AgentEngaged>().ShouldBeEmpty();
        after.OfType<TurnSkipped>().ShouldBeEmpty();
        after.OfType<TurnQueued>().Select(q => q.Agent).ShouldBe(["jules", "sage"]);
        (after.OfType<TurnCompleted>().Count() + after.OfType<TurnPassed>().Count()).ShouldBe(2);
        f.Model.Calls.Count.ShouldBe(4);
    }

    [Fact]
    public async Task the_only_person_in_a_room_with_one_agent_naming_nobody_gets_a_required_turn_and_the_agent_listens()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Just Jeff", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);

        await f.PostAndWaitAsync(fam.Jeff, thread, "anyone seen my keys?");

        var events = await f.ThreadEventsAsync(thread);
        var message = events.OfType<MessagePosted>().Where(m => m.AuthorKind == AuthorKind.Person).ShouldHaveSingleItem();
        var queued = events.OfType<TurnQueued>().ShouldHaveSingleItem();
        queued.Agent.ShouldBe("jules");
        queued.Mode.ShouldBe(TurnMode.Required);
        queued.TriggerMessageId.ShouldBe(message.MessageId);
        events.OfType<AgentEngaged>().ShouldHaveSingleItem().Agent.ShouldBe("jules");
        events.OfType<TurnSkipped>().ShouldBeEmpty();
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        (await f.AgentMessagesAsync(thread)).ShouldHaveSingleItem();
    }

    private Task SendAwayAsync(Guid person, Guid thread, string agent) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Post.Url($"/api/threads/{thread}/agents/{agent}/send-away"); s.StatusCodeShouldBe(204); });

    private async Task<ConversationThread> ThreadAsync(Guid thread)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<ConversationThread>(thread))!;
    }

    [Fact]
    public async Task an_agent_the_only_person_sent_away_stays_away_until_named()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.CreateAgentAsync(fam.Jeff, id: "sage", provider: "fake", displayName: "Sage");
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Just Jeff", [fam.Jeff], ["jules", "sage"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        f.Model.SendMessage = _ => null;
        await f.PostAndWaitAsync(fam.Jeff, thread, "Hey guys.");
        await SendAwayAsync(fam.Jeff, thread, "sage");
        (await ThreadAsync(thread)).Engaged.Keys.ShouldBe(["jules"]);
        var before = (await f.ThreadEventsAsync(thread)).Count;

        await f.PostAndWaitAsync(fam.Jeff, thread, "anything else?");

        var after = (await f.ThreadEventsAsync(thread)).Skip(before).ToList();
        after.OfType<TurnQueued>().ShouldHaveSingleItem().Agent.ShouldBe("jules");
        after.OfType<AgentEngaged>().ShouldBeEmpty("sage was sent away and is not named");
        after.OfType<TurnSkipped>().ShouldBeEmpty();
        (await ThreadAsync(thread)).Engaged.Keys.ShouldBe(["jules"]);

        // Naming it brings it back: it answers and listens again.
        before = (await f.ThreadEventsAsync(thread)).Count;
        await f.PostAndWaitAsync(fam.Jeff, thread, "@sage are you there?");

        after = (await f.ThreadEventsAsync(thread)).Skip(before).ToList();
        after.OfType<TurnQueued>().ShouldHaveSingleItem().Agent.ShouldBe("sage");
        after.OfType<AgentEngaged>().ShouldHaveSingleItem().Agent.ShouldBe("sage");
        after.OfType<TurnCompleted>().ShouldHaveSingleItem();
        var now = await ThreadAsync(thread);
        now.Engaged.Keys.ShouldBe(["jules", "sage"], ignoreOrder: true);
        now.Dismissed.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_thread_saved_before_dismissals_were_remembered_loads_with_none_and_still_works()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.CreateAgentAsync(fam.Jeff, id: "sage", provider: "fake", displayName: "Sage");
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Just Jeff", [fam.Jeff], ["jules", "sage"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        f.Model.SendMessage = _ => null;
        await f.PostAndWaitAsync(fam.Jeff, thread, "Hey guys.");
        await SendAwayAsync(fam.Jeff, thread, "sage");
        (await ThreadAsync(thread)).Dismissed.ShouldBe(["sage"]); // it is there before
        // Strip the field from the stored snapshot, as one saved before it existed would be.
        var store = f.Host.DocumentStore();
        await using (var session = store.LightweightSession())
        {
            session.QueueSqlCommand($"update {store.Options.DatabaseSchemaName}.mt_doc_conversationthread set data = data - 'Dismissed' where id = '{thread}'");
            await session.SaveChangesAsync();
        }

        var loaded = await ThreadAsync(thread);
        loaded.Dismissed.ShouldNotBeNull().ShouldBeEmpty();
        loaded.Engaged.Keys.ShouldBe(["jules"]);
        await using (var session = store.LightweightSession())
        {
            var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(thread);
            stream.Aggregate!.Dismissed.ShouldNotBeNull().ShouldBeEmpty();
        }

        // A post works; the old dismissal is forgotten, so both agents get a turn.
        var before = (await f.ThreadEventsAsync(thread)).Count;
        await f.PostAndWaitAsync(fam.Jeff, thread, "anything else?");
        var after = (await f.ThreadEventsAsync(thread)).Skip(before).ToList();
        after.OfType<TurnQueued>().Select(q => q.Agent).ShouldBe(["jules", "sage"]);
        after.OfType<TurnSkipped>().ShouldBeEmpty();

        // And a new Send away is saved.
        await SendAwayAsync(fam.Jeff, thread, "sage");
        var saved = await ThreadAsync(thread);
        saved.Dismissed.ShouldBe(["sage"]);
        saved.Engaged.Keys.ShouldBe(["jules"]);
    }

    /// <summary>
    /// <see cref="ConversationThread.DismissedAt"/> is additive. A snapshot stored before it loads with none, and its Send away still
    /// counts through <see cref="ConversationThread.Dismissed"/>; a snapshot holding a field this build does not know (one a newer
    /// build wrote) loads too, as an older build will load this one's.
    /// </summary>
    [Fact]
    public async Task a_thread_saved_before_dismissal_times_loads_with_none_and_one_with_an_unknown_field_loads_too()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");
        await SendAwayAsync(fam.Jeff, fam.GThread, "jules");
        (await ThreadAsync(fam.GThread)).DismissedAt.Keys.ShouldBe(["jules"]); // it is there before
        var store = f.Host.DocumentStore();
        await using (var session = store.LightweightSession())
        {
            session.QueueSqlCommand($"update {store.Options.DatabaseSchemaName}.mt_doc_conversationthread " +
                $"set data = (data - 'DismissedAt') || '{{\"AFieldFromANewerBuild\": {{\"x\": 1}}}}'::jsonb where id = '{fam.GThread}'");
            await session.SaveChangesAsync();
        }

        var loaded = await ThreadAsync(fam.GThread);
        loaded.DismissedAt.ShouldNotBeNull().ShouldBeEmpty();
        loaded.Dismissed.ShouldBe(["jules"]);
        loaded.SentAway(new TurnRecord { Id = Guid.NewGuid(), Agent = "jules", Mode = TurnMode.Optional }).ShouldBeTrue();
        await using (var session = store.LightweightSession())
            (await session.Events.FetchForExclusiveWriting<ConversationThread>(fam.GThread)).Aggregate!.DismissedAt.ShouldBeEmpty();

        // Naming it again and sending it away again is saved as usual.
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules back");
        await SendAwayAsync(fam.Jeff, fam.GThread, "jules");
        (await ThreadAsync(fam.GThread)).DismissedAt.Keys.ShouldBe(["jules"]);
    }

    [Fact]
    public async Task an_agent_whose_listening_drifted_out_on_the_only_persons_message_is_listening_again_and_runs()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.CreateAgentAsync(fam.Jeff, id: "sage", provider: "fake", displayName: "Sage");
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Just Jeff", [fam.Jeff], ["jules", "sage"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        f.Model.SendMessage = _ => null; // both pass, so nothing resets the drift count
        f.Host.Services.GetRequiredService<Meshstead.Addressing.EngagementSettings>().DriftMessages = 1;

        await f.PostAndWaitAsync(fam.Jeff, thread, "Hey guys.");
        await f.PostAndWaitAsync(fam.Jeff, thread, "and what do you think?");
        await f.PostAndWaitAsync(fam.Jeff, thread, "anyone?");

        var events = await f.ThreadEventsAsync(thread);
        events.OfType<AgentDisengaged>().Select(e => e.Reason).Distinct().ShouldBe([DisengageReason.Drift], "the drift setting ended their listening");
        events.OfType<AgentDisengaged>().Select(e => e.Agent).Distinct().Order().ShouldBe(["jules", "sage"]);
        events.OfType<TurnSkipped>().ShouldBeEmpty("an agent ended on a message is engaged again by it, so its turn is not skipped as not-engaged");
        events.OfType<TurnPassed>().Count().ShouldBe(6);
        f.Model.Calls.Count.ShouldBe(6);
        (await ThreadAsync(thread)).Engaged.Keys.ShouldBe(["jules", "sage"], ignoreOrder: true);
    }

    [Fact]
    public async Task at_mention_runs_a_required_turn_and_engages()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<AgentEngaged>().ShouldHaveSingleItem().Agent.ShouldBe("jules");
        events.OfType<TurnStarted>().ShouldHaveSingleItem().Mode.ShouldBe(TurnMode.Required);
        (await f.AgentMessagesAsync(fam.GThread)).ShouldHaveSingleItem();
    }

    /// <summary>
    /// A post whose commit is refused (as a lost race on the chat's stream: 409) stores none of what it appended (the message, the
    /// listening agent, the queued turn) and sends none of what it cascaded (the live broadcast, the turn). The events of one post are
    /// one commit, whichever of them is the one refused; the rows fail at the first, a middle and the last of them.
    /// </summary>
    [Theory]
    [InlineData("the message")]
    [InlineData("the agent's engagement")]
    [InlineData("the queued turn")]
    public async Task a_post_that_fails_to_commit_stores_nothing_and_sends_nothing(string failing)
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var before = (await f.ThreadEventsAsync(fam.GThread)).Count;
        f.CommitFailure.Arm(e => failing switch
        {
            "the message" => e is MessagePosted,
            "the agent's engagement" => e is AgentEngaged,
            _ => e is TurnQueued,
        });

        IScenarioResult? result = null;
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
                result = await f.Host.Scenario(s =>
                {
                    s.AsPerson(fam.Jeff);
                    s.Post.Json(new { text = "@jules hi" }).ToUrl($"/api/threads/{fam.GThread}/messages");
                    s.IgnoreStatusCode();
                })));

        f.CommitFailure.Fired.ShouldBe(1);
        result!.Context.Response.StatusCode.ShouldBe(409);
        (await f.ThreadEventsAsync(fam.GThread)).Count.ShouldBe(before, "nothing of the post was stored");
        tracked.Sent.AllMessages().ShouldBeEmpty("the broadcast and the turn are sent only for a commit that happened");
        await using var q = f.Query();
        (await q.Query<MessageRecord>().CountAsync(m => m.ThreadId == fam.GThread)).ShouldBe(0);
    }

    [Fact]
    public async Task private_room_still_answers_everything()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        (await f.AgentMessagesAsync(fam.PJThread)).ShouldHaveSingleItem();
        (await f.ThreadEventsAsync(fam.PJThread)).OfType<AgentEngaged>().ShouldBeEmpty();
    }

    [Fact]
    public async Task two_agents_named_get_two_turns_with_distinct_ids()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.CreateAgentAsync(fam.Jeff, id: "sage", provider: "fake", displayName: "Sage");
        await SetAgentsAsync(fam.G, "jules", "sage");

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules and @sage, thoughts?");

        var started = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().ToList();
        started.Select(s => s.Agent).ShouldBe(["jules", "sage"]);
        started.Select(s => s.TurnId).Distinct().Count().ShouldBe(2);
    }

    [Fact]
    public async Task agent_not_in_room_is_never_addressed()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await SetAgentsAsync(fam.G);

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().ShouldBeEmpty();
        f.Model.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task idle_engagement_is_closed_when_the_next_message_arrives()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var engagedAt = DateTimeOffset.UtcNow.AddMinutes(-61);
        await using (var s = Store.LightweightSession())
        {
            s.Events.Append(fam.GThread, new AgentEngaged("jules", fam.Jeff, Guid.NewGuid(), engagedAt));
            await s.SaveChangesAsync();
        }

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "ok");

        var events = await f.ThreadEventsAsync(fam.GThread);
        var ended = events.OfType<AgentDisengaged>().ShouldHaveSingleItem();
        ended.Reason.ShouldBe(DisengageReason.Idle);
        ended.At.ShouldBe(engagedAt.AddMinutes(60), TimeSpan.FromMilliseconds(1));
        events.OfType<TurnStarted>().ShouldBeEmpty();
    }

    [Fact]
    public async Task agent_messages_never_trigger_a_turn()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Reply = _ => "Jules here, @jules"; // the reply names the agent itself
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules say your name");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnStarted>().ShouldHaveSingleItem();
        f.Model.Calls.Count.ShouldBe(1);
    }

    private async Task SetAgentsAsync(Guid roomId, params string[] agents)
    {
        await using var s = Store.LightweightSession();
        var room = (await s.LoadAsync<Room>(roomId))!;
        room.Agents = [.. agents];
        s.Store(room);
        await s.SaveChangesAsync();
    }

    [Fact]
    public async Task second_agent_sees_the_first_agents_reply()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.CreateAgentAsync(fam.Jeff, id: "sage", provider: "fake", displayName: "Sage");
        await SetAgentsAsync(fam.G, "jules", "sage");
        f.Model.Reply = n => n == 1 ? "tacos" : "agreed";

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules and @sage, dinner?");

        f.Model.Calls.Count.ShouldBe(2);
        f.Model.Calls[1].AllText().ShouldContain(t => t.Contains("tacos"));
    }
}
