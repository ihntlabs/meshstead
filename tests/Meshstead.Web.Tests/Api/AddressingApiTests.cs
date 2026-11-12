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
    public async Task at_mention_runs_a_required_turn_and_engages()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<AgentEngaged>().ShouldHaveSingleItem().Agent.ShouldBe("jules");
        events.OfType<TurnStarted>().ShouldHaveSingleItem().Mode.ShouldBe(TurnMode.Required);
        (await f.AgentMessagesAsync(fam.GThread)).ShouldHaveSingleItem();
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
