using JasperFx.Events;
using JasperFx.Events.Daemon;
using Microsoft.Extensions.AI;
using Meshstead.Addressing;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using A = Meshstead.Addressing.Addressing;

namespace Meshstead.Core.Tests;

public class SteerAndAgentCollabUnitTests
{
    private static readonly OrgId Org = new(Guid.NewGuid());
    private static readonly RoomId Room = new(Guid.NewGuid());
    private static readonly ThreadId Thread = new(Guid.NewGuid());
    private static readonly PersonId Jeff = new(Guid.NewGuid());
    private static readonly PersonId Amanda = new(Guid.NewGuid());
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private static AgentDefinition MakeAgent(string id, string displayName = "Agent") => new()
    {
        Id = id,
        OrgId = Org.Value,
        DisplayName = displayName,
        Soul = "Be helpful.",
        Provider = "echo",
        Model = "m",
    };

    private static Room MakeSharedRoom(params string[] agents) => new()
    {
        Id = Room.Value,
        OrgId = Org.Value,
        Kind = RoomKind.Shared,
        Name = "Shared",
        People = [Jeff.Value, Amanda.Value],
        Agents = [.. agents],
        Owner = Jeff.Value,
    };

    [Fact]
    public void turn_record_projection_evolves_turn_steered_and_agent_hop()
    {
        var proj = new TurnRecordProjection();
        var turnId = Guid.NewGuid();
        var triggerId = Guid.NewGuid();
        var streamId = Thread.Value;

        var started = new Event<TurnStarted>(new TurnStarted(
            turnId, Jeff.Value, "alpha", triggerId, TurnMode.Required, Now, false, [Jeff.Value], [Initiators.Person(Jeff)], AgentHop: 2))
        { StreamId = streamId };

        var record = proj.Evolve(null, turnId, started);
        record.AgentHop.ShouldBe(2);
        record.SteeringNotes.ShouldBeEmpty();

        var steeredAt = Now.AddSeconds(5);
        var steered = new Event<TurnSteered>(new TurnSteered(turnId, Jeff.Value, "Focus on tests", steeredAt))
        { StreamId = streamId };

        record = proj.Evolve(record, turnId, steered);
        record.SteeringNotes.Count.ShouldBe(1);
        record.SteeringNotes[0].By.ShouldBe(Jeff.Value);
        record.SteeringNotes[0].Text.ShouldBe("Focus on tests");
        record.SteeringNotes[0].At.ShouldBe(steeredAt);
        record.LastActivityAt.ShouldBe(steeredAt);
    }

    [Fact]
    public void message_record_projection_projects_acts_for_and_agent_hop()
    {
        var proj = new MessageRecordProjection();
        var msgId = Guid.NewGuid();
        var ev = new Event<MessagePosted>(new MessagePosted(
            msgId, Thread.Value, Room.Value, Org.Value, AuthorKind.Agent, "alpha", "hello @beta",
            Scope.Room(Room).ToString(), Now, Guid.NewGuid(), Guid.NewGuid(),
            ActsFor: Jeff.Value, AgentHop: 3))
        { Version = 42 };

        var record = proj.Evolve(null, msgId, ev)!;
        record.ActsFor.ShouldBe(Jeff.Value);
        record.AgentHop.ShouldBe(3);
    }

    [Fact]
    public void prompt_builder_puts_steering_notes_and_agent_collaboration_in_tail_only()
    {
        var agent = MakeAgent("alpha", "Alpha");
        var triggerId = Guid.NewGuid();
        var ctx = new TurnContext(
            Org, Room, Thread, Jeff, new HashSet<PersonId> { Jeff, Amanda }, new AgentId("alpha"), null,
            [Initiators.Person(Jeff)], new TurnId(Guid.NewGuid()));
        var names = new Dictionary<PersonId, string> { [Jeff] = "Jeff", [Amanda] = "Amanda" };
        var history = new List<MessageRecord>
        {
            new()
            {
                Id = triggerId, ThreadId = Thread.Value, RoomId = Room.Value, OrgId = Org.Value,
                AuthorKind = AuthorKind.Person, AuthorId = Jeff.Value.ToString(), Text = "Start", At = Now, Version = 1,
            },
        };
        var others = new OtherAgents("planner", [new RoomMate("beta", "Beta", "reviewer", [])], triggerId, new Dictionary<string, TurnStatus>());
        var steering = new List<SteeringNote> { new(Jeff.Value, "Check edge cases", Now.AddSeconds(1)) };

        var messages = PromptBuilder.Build(
            ctx, agent, names, history,
            others: others,
            steeringNotes: steering,
            remainingAgentHops: 3);

        var head = messages.First(m => m.Role == ChatRole.System).Text;
        var tail = messages.Last(m => m.Role == ChatRole.System).Text;

        head.ShouldNotContain("Mid-turn steering");
        head.ShouldNotContain("Agent collaboration");
        tail.ShouldContain("## Mid-turn steering from the user");
        tail.ShouldContain("- [Jeff]: Check edge cases");
        tail.ShouldContain("## Agent collaboration");
        tail.ShouldContain("@beta");
        tail.ShouldContain("3 agent handoffs remaining");

        var exhausted = PromptBuilder.Build(
            ctx, agent, names, history,
            others: others,
            remainingAgentHops: 0);
        exhausted.Last(m => m.Role == ChatRole.System).Text.ShouldContain("Agent handoff limit reached");
    }

    [Fact]
    public void find_mentioned_agents_ignores_code_blocks_self_and_deduplicates_in_order()
    {
        var agents = new[]
        {
            new RoomAgent("alpha", "Alpha"),
            new RoomAgent("beta", "Beta"),
            new RoomAgent("gamma", "Gamma"),
        };

        var text = """
            Here is an example:
            ```csharp
            // @gamma should be ignored inside fenced code
            ```
            Also ignore `@gamma` in inline code and @alpha (self).
            First ask @gamma, then @beta, and again @gamma.
            """;

        var mentioned = A.FindMentionedAgents(text, "alpha", agents);
        mentioned.Select(m => m.Id).ShouldBe(["gamma", "beta"]);
    }

    [Fact]
    public void turn_context_builder_allows_agent_trigger_in_shared_room_and_rejects_private_room()
    {
        var orgSnap = new OrgSnapshot(
            Org,
            new Dictionary<PersonId, OrgRole> { [Jeff] = OrgRole.Admin, [Amanda] = OrgRole.Member },
            new Dictionary<RoomId, IReadOnlySet<PersonId>>());
        var shared = MakeSharedRoom("alpha", "beta");
        var priv = new Room
        {
            Id = Meshstead.Rooms.Room.PrivateRoomId(Jeff, new AgentId("beta")),
            OrgId = Org.Value,
            Kind = RoomKind.Private,
            Name = "Private",
            People = [Jeff.Value],
            Agents = ["beta"],
            Owner = Jeff.Value,
        };

        var cardId = Guid.NewGuid();
        var trigger = new MessageRecord
        {
            Id = Guid.NewGuid(),
            ThreadId = Thread.Value,
            RoomId = shared.Id,
            OrgId = Org.Value,
            AuthorKind = AuthorKind.Agent,
            AuthorId = "alpha",
            ActsFor = Jeff.Value,
            BoardCardId = cardId,
            Text = "Hey @beta",
            At = Now,
            Version = 2,
        };

        var ctx = TurnContextBuilder.Build(trigger, shared, orgSnap, new AgentId("beta"));
        ctx.Speaker.ShouldBe(Jeff);
        ctx.InitiatedBy.ShouldBe([Initiators.Agent(new AgentId("alpha")), Initiators.BoardCard(cardId)]);

        var privTrigger = new MessageRecord
        {
            Id = Guid.NewGuid(),
            ThreadId = Thread.Value,
            RoomId = priv.Id,
            OrgId = Org.Value,
            AuthorKind = AuthorKind.Agent,
            AuthorId = "alpha",
            ActsFor = Jeff.Value,
            Text = "Hey @beta",
            At = Now,
            Version = 2,
        };

        Should.Throw<InvalidOperationException>(() =>
            TurnContextBuilder.Build(privTrigger, priv, orgSnap, new AgentId("beta")));
    }

    [Fact]
    public void prompt_history_arrange_does_not_duplicate_agent_trigger_message()
    {
        var personMsg = new MessageRecord
        {
            Id = Guid.NewGuid(),
            ThreadId = Thread.Value,
            RoomId = Room.Value,
            OrgId = Org.Value,
            AuthorKind = AuthorKind.Person,
            AuthorId = Jeff.Value.ToString(),
            Text = "@alpha please ask beta",
            At = Now,
            Version = 1,
        };
        var agentTrigger = new MessageRecord
        {
            Id = Guid.NewGuid(),
            ThreadId = Thread.Value,
            RoomId = Room.Value,
            OrgId = Org.Value,
            AuthorKind = AuthorKind.Agent,
            AuthorId = "alpha",
            InReplyTo = personMsg.Id,
            Text = "@beta your turn",
            At = Now.AddSeconds(1),
            Version = 2,
        };

        var arranged = PromptHistory.Arrange([personMsg, agentTrigger], agentTrigger, includeLater: false);
        arranged.Count(m => m.Id == agentTrigger.Id).ShouldBe(1);
        arranged.Select(m => m.Id).ShouldBe([personMsg.Id, agentTrigger.Id]);
    }

    [Fact]
    public void turn_settings_validates_agent_hop_limits()
    {
        var valid = new TurnSettings { MaxAgentHops = 0, MaxBoardCardAgentHops = 0 };
        valid.GuardProblem().ShouldBeNull();

        var badHops = new TurnSettings { MaxAgentHops = -1 };
        badHops.GuardProblem().ShouldNotBeNull();

        var badCardHops = new TurnSettings { MaxBoardCardAgentHops = -1 };
        badCardHops.GuardProblem().ShouldNotBeNull();
    }
}
