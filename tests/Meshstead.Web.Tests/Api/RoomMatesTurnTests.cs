using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The roster ("Other agents here") and "On this message", end to end: the turn is told the room's other agents (never the
/// org's, never itself, never a soul) and, when it may pass, what they did with the message, in the tail only.
/// </summary>
[Collection("meshstead")]
public class RoomMatesTurnTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private IDocumentStore Store => f.Host.DocumentStore();

    /// <summary>Gives jules (as <see cref="RoomTestData.FamilyAsync"/> made it, on the fake provider) a role.</summary>
    private Task JulesRoleAsync(Guid admin, string role) =>
        f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { displayName = "Jules", soul = "# Jules", provider = "fake", model = "m", role }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(204);
        });

    /// <summary>Test-only: replaces a room's agents straight in the store, bypassing the API (and its de-duplication).</summary>
    private async Task SetAgentsAsync(Guid roomId, params string[] agents)
    {
        await using var s = Store.LightweightSession();
        var room = (await s.LoadAsync<Room>(roomId))!;
        room.Agents = [.. agents];
        s.Store(room);
        await s.SaveChangesAsync();
    }

    private async Task<LoadedTurn> LoadAsync(Guid thread, Guid turn)
    {
        using var scope = f.Host.Services.CreateScope();
        return (await TurnLoader.LoadAsync(Store, scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>(), thread, turn, default))!;
    }

    private static int Count(string text, string part)
    {
        var n = 0;
        for (var i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    [Fact]
    public async Task a_shared_room_turn_lists_the_other_agents_and_never_their_souls()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await JulesRoleAsync(fam.Jeff, "Keeps the house running.");
        await f.CreateAgentAsync(fam.Jeff, id: "sage", provider: "fake", displayName: "Sage", soul: "# SAGE-SOUL-MARKER",
            // artifact_read is offered to every agent, so the roster leaves it out of sage's tools.
            tools: ["artifact_read", "web_fetch"], role: "Finds things out.");
        await SetAgentsAsync(fam.G, "jules", "sage");

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        f.Model.Calls.Count.ShouldBe(1);
        // Checked first: a soul that leaks into the roster fails here, before the roster lines are looked at.
        foreach (var call in f.Model.Calls)
            call.Everything().ShouldNotContain(t => t.Contains("SAGE-SOUL-MARKER", StringComparison.Ordinal));
        var tail = f.Model.Calls[0].TailText();
        tail.Contains("Your own role: Keeps the house running.", StringComparison.Ordinal).ShouldBeTrue(tail);
        tail.Contains("- Sage (agent id `sage`). Role: Finds things out. Tools: web_fetch.", StringComparison.Ordinal).ShouldBeTrue(tail);
    }

    [Fact]
    public async Task the_head_is_the_same_with_and_without_a_second_agent()
    {
        var fam = await f.FamilyAsync(provider: "fake");

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "@jules hi");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");
        await f.CreateAgentAsync(fam.Jeff, id: "sage", provider: "fake", displayName: "Sage", role: "Finds things out.");
        await SetAgentsAsync(fam.G, "jules", "sage");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        f.Model.Calls.Count.ShouldBe(3);
        // The third call really is in a room with another agent: its tail lists it.
        f.Model.Calls[2].TailText().Contains("## Other agents here", StringComparison.Ordinal).ShouldBeTrue();
        f.Model.Calls[1][0].Text.ShouldBe(f.Model.Calls[0][0].Text);
        f.Model.Calls[2][0].Text.ShouldBe(f.Model.Calls[0][0].Text);
    }

    [Fact]
    public async Task a_private_chat_has_no_roster()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.CreateAgentAsync(fam.Jeff, id: "sage", provider: "fake", displayName: "Sage", role: "Finds things out.");

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        var tail = f.Model.Calls.ShouldHaveSingleItem().TailText();
        tail.Contains("## Other agents here", StringComparison.Ordinal).ShouldBeFalse(tail);
        tail.Contains("Sage", StringComparison.Ordinal).ShouldBeFalse(tail);
    }

    [Fact]
    public async Task the_second_listener_is_told_the_first_has_answered()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.CreateAgentAsync(fam.Jeff, id: "sage", provider: "fake", displayName: "Sage");
        await SetAgentsAsync(fam.G, "jules", "sage");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules and @sage, hi");
        f.Model.Calls.Count.ShouldBe(2);
        var before = (await f.ThreadEventsAsync(fam.GThread)).Count;
        f.Model.SendMessage = n => n == 3 ? "Research is mine." : null;

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "Who is best suited for research?");

        var after = (await f.ThreadEventsAsync(fam.GThread)).Skip(before).ToList();
        after.OfType<TurnCompleted>().ShouldHaveSingleItem();
        after.OfType<TurnPassed>().ShouldHaveSingleItem();
        f.Model.Calls.Count.ShouldBe(4);
        var (first, other) = f.Model.Calls[2][0].Text.StartsWith("You are Jules (agent id `jules`)", StringComparison.Ordinal)
            ? ("Jules", "Sage") : ("Sage", "Jules");
        var firstTail = f.Model.Calls[2].TailText();
        firstTail.Contains($"{other} has not had its turn on it yet", StringComparison.Ordinal).ShouldBeTrue(firstTail);
        var secondTail = f.Model.Calls[3].TailText();
        var answeredMarker = $"{first} has already answered it (above)";
        secondTail.Contains(answeredMarker, StringComparison.Ordinal).ShouldBeTrue(secondTail);
        secondTail.IndexOf(PromptBuilder.QuietRule, secondTail.IndexOf(answeredMarker, StringComparison.Ordinal), StringComparison.Ordinal)
            .ShouldBeGreaterThan(-1, secondTail);
        (await f.AgentMessagesAsync(fam.GThread)).Select(m => m.Text).ShouldBe(["ok", "ok", "Research is mine."]);
    }

    /// <summary>
    /// The live case: an old question that looks unanswered, then a greeting. The turn on the greeting is told which message
    /// it is about, so it answers the greeting and not the question.
    /// </summary>
    [Fact]
    public async Task a_greeting_after_an_old_question_is_anchored_to_the_greeting()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.CreateAgentAsync(fam.Jeff, id: "sage", provider: "fake", displayName: "Sage");
        await SetAgentsAsync(fam.G, "jules", "sage");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules and @sage, hi"); // both are engaged now
        f.Model.SendMessage = _ => null; // both pass
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "What's the latest php release?");
        var asked = f.Model.Calls.Count;
        asked.ShouldBe(4);

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hey");

        // Jules was named, so its turn is a Required one: no listening note.
        var required = f.Model.Calls.Skip(asked)
            .Where(c => c[0].Text.StartsWith("You are Jules (agent id `jules`)", StringComparison.Ordinal))
            .Single(c => !c.TailText().Contains("## Listening", StringComparison.Ordinal));
        var tail = required.TailText();
        tail.Contains(PromptBuilder.Anchor("Jeff", "@jules hey"), StringComparison.Ordinal).ShouldBeTrue(tail);
        tail.Contains("php release?\" (their words", StringComparison.Ordinal).ShouldBeFalse(tail);
        // The old question's own turns were anchored to it.
        f.Model.Calls[2].TailText().Contains(PromptBuilder.Anchor("Jeff", "What's the latest php release?"), StringComparison.Ordinal).ShouldBeTrue();
        f.Model.Calls[3].TailText().Contains(PromptBuilder.Anchor("Jeff", "What's the latest php release?"), StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task an_agent_with_no_role_reads_as_no_role_given()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.CreateAgentAsync(fam.Jeff, id: "sage", provider: "fake", displayName: "Sage");
        await SetAgentsAsync(fam.G, "jules", "sage");

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        var tail = f.Model.Calls.ShouldHaveSingleItem().TailText();
        tail.Contains("\nYou have no role given.\n", StringComparison.Ordinal).ShouldBeTrue(tail);
        tail.Contains("- Sage (agent id `sage`). No role given. No tools.", StringComparison.Ordinal).ShouldBeTrue(tail);
    }

    /// <summary>
    /// Stored data can list an agent twice (a direct write, an older row) and the org holds agents that are not in the room:
    /// the loader's roster is the room's agents that exist in its org, each once, ordered by id, never the agent itself.
    /// </summary>
    [Fact]
    public async Task the_roster_is_the_rooms_own_agents_each_once_and_never_the_agent_itself()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.CreateAgentAsync(fam.Jeff, id: "sage", provider: "fake", displayName: "Sage");
        await f.CreateAgentAsync(fam.Jeff, id: "scout", provider: "fake", displayName: "Scout");
        await f.CreateAgentAsync(fam.Jeff, id: "ada", provider: "fake", displayName: "Ada");
        await SetAgentsAsync(fam.G, "sage", "jules", "sage", "ada", "gone");

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        var started = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().ShouldHaveSingleItem();
        var loaded = await LoadAsync(fam.GThread, started.TurnId);
        loaded.RoomAgents.Select(a => a.Id).ShouldBe(["ada", "sage"]);
        var tail = f.Model.Calls.ShouldHaveSingleItem().TailText();
        Count(tail, "(agent id `sage`)").ShouldBe(1);
        Count(tail, "(agent id `ada`)").ShouldBe(1);
        tail.Contains("(agent id `jules`)", StringComparison.Ordinal).ShouldBeFalse(tail);
        tail.Contains("Scout", StringComparison.Ordinal).ShouldBeFalse(tail);
    }

    /// <summary>
    /// The other agents' turns on the message are read for a turn that may pass (it is the only one that is told), and keyed
    /// by agent; a turn that must answer reads none.
    /// </summary>
    [Fact]
    public async Task the_others_turns_on_this_message_are_loaded_only_for_a_turn_that_may_pass()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.CreateAgentAsync(fam.Jeff, id: "sage", provider: "fake", displayName: "Sage");
        await SetAgentsAsync(fam.G, "jules", "sage");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules and @sage, hi");
        var named = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().Single(s => s.Agent == "jules");
        (await LoadAsync(fam.GThread, named.TurnId)).OnTrigger.ShouldBeEmpty();

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "anything else?");

        var listening = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().Where(s => s.Mode == TurnMode.Optional).ToList();
        listening.Count.ShouldBe(2);
        foreach (var turn in listening)
        {
            var other = turn.Agent == "jules" ? "sage" : "jules";
            var onTrigger = (await LoadAsync(fam.GThread, turn.TurnId)).OnTrigger;
            onTrigger.Keys.ShouldBe([other]);
            onTrigger[other].ShouldBe(TurnStatus.Passed);
        }
    }
}
