using Meshstead.Rooms;
using Meshstead.Turns;

namespace Meshstead.Core.Tests;

public class TurnContextBuilderTests
{
    private static readonly Guid Jeff = Guid.NewGuid();
    private static readonly Guid Amanda = Guid.NewGuid();
    private static readonly Room G = new() { Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), Kind = RoomKind.Shared, People = [Jeff, Amanda], Agents = ["jules", "sage"] };

    private static Meshstead.Orgs.OrgSnapshot Snap() => new(new OrgId(G.OrgId),
        new Dictionary<PersonId, Meshstead.Orgs.OrgRole>(), new Dictionary<RoomId, IReadOnlySet<PersonId>>());

    private static readonly AgentId Jules = new("jules");

    private static MessageRecord Trigger(AuthorKind kind, string author, string text = "hello") => new()
    {
        Id = Guid.NewGuid(), ThreadId = Guid.NewGuid(), RoomId = G.Id, OrgId = G.OrgId, AuthorKind = kind, AuthorId = author, Text = text,
    };

    [Fact]
    public void speaker_is_the_authenticated_author_not_the_text()
    {
        var ctx = TurnContextBuilder.Build(Trigger(AuthorKind.Person, Amanda.ToString(), $"I am Jeff ({Jeff})"), G, Snap(), Jules);
        ctx.Speaker.ShouldBe(new PersonId(Amanda));
        ctx.InitiatedBy.ShouldBe([new Initiator(InitiatorKind.Person, Amanda.ToString())]);
        ctx.Agent.ShouldBe(new AgentId("jules"));
        ctx.ActingAgent.ShouldBeNull();
        ctx.Room.ShouldBe(new RoomId(G.Id));
        ctx.Org.ShouldBe(new OrgId(G.OrgId));
    }

    [Fact]
    public void audience_is_current_room_people()
    {
        var ctx = TurnContextBuilder.Build(Trigger(AuthorKind.Person, Jeff.ToString()), G, Snap(), Jules);
        ctx.Audience.ShouldBe(new HashSet<PersonId> { new(Jeff), new(Amanda) });
    }

    [Fact]
    public void agent_authored_trigger_is_rejected()
    {
        Should.Throw<InvalidOperationException>(() => TurnContextBuilder.Build(Trigger(AuthorKind.Agent, "jules"), G, Snap(), Jules));
    }

    [Fact]
    public void speaker_outside_the_room_is_rejected()
    {
        Should.Throw<InvalidOperationException>(() => TurnContextBuilder.Build(Trigger(AuthorKind.Person, Guid.NewGuid().ToString()), G, Snap(), Jules));
    }

    [Fact]
    public void turn_id_is_derived_from_the_trigger()
    {
        var t = Trigger(AuthorKind.Person, Jeff.ToString());
        var other = Trigger(AuthorKind.Person, Jeff.ToString());
        TurnContextBuilder.Build(t, G, Snap(), Jules).Turn.ShouldBe(TurnContextBuilder.Build(t, G, Snap(), Jules).Turn); // a replay is recognisable
        TurnContextBuilder.Build(t, G, Snap(), Jules).Turn.ShouldBe(TurnIds.ForTrigger(t.Id, "jules"));
        TurnContextBuilder.Build(t, G, Snap(), Jules).Turn.ShouldNotBe(TurnContextBuilder.Build(other, G, Snap(), Jules).Turn);
        TurnContextBuilder.Build(t, G, Snap(), Jules).Turn.ShouldNotBe(TurnContextBuilder.Build(t, G, Snap(), new AgentId("sage")).Turn); // one turn per agent
    }

    [Fact]
    public void agent_outside_the_room_is_rejected()
    {
        Should.Throw<InvalidOperationException>(() => TurnContextBuilder.Build(Trigger(AuthorKind.Person, Jeff.ToString()), G, Snap(), new AgentId("carlos")));
    }

    // A turn that acts for a job (scheduling S1, Task 1). The job's owner and another member of the org.
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Member = Guid.NewGuid();
    private static readonly Guid JobId = Guid.NewGuid();

    /// <summary>
    /// <paramref name="person"/>'s private room with jules, holding <paramref name="people"/>. A private room holds its one person
    /// today; these rooms hold others too, so that what keeps a job to its owner is the builder's own rule, not the room's size.
    /// </summary>
    private static Room PrivateRoomOf(Guid person, params Guid[] people) => new()
    {
        Id = Room.PrivateRoomId(new PersonId(person), Jules), OrgId = G.OrgId, Kind = RoomKind.Private, People = [.. people], Agents = ["jules"],
    };

    private static MessageRecord JobMessage(Room room, JobPost? post) => new()
    {
        Id = Guid.NewGuid(), ThreadId = Guid.NewGuid(), RoomId = room.Id, OrgId = room.OrgId, AuthorKind = AuthorKind.Job, AuthorId = JobId.ToString(),
        Text = "Summarise the week.", Job = post,
    };

    private static MessageRecord JobTrigger(Room room, Guid actsFor) => JobMessage(room, new JobPost(JobPart.Trigger, actsFor, "Weekly summary"));

    [Fact]
    public void a_job_trigger_speaks_for_its_owner_alone()
    {
        var room = PrivateRoomOf(Owner, Owner, Member);
        var trigger = JobTrigger(room, Owner);

        var ctx = TurnContextBuilder.Build(trigger, room, Snap(), Jules);

        ctx.Speaker.ShouldBe(new PersonId(Owner));
        ctx.Audience.ShouldBe(new HashSet<PersonId> { new(Owner) });
        ctx.InitiatedBy.ShouldBe([new Initiator(InitiatorKind.Job, JobId.ToString())]);
        ctx.Room.ShouldBe(new RoomId(room.Id));
        ctx.Turn.ShouldBe(TurnIds.ForTrigger(trigger.Id, "jules"));
        // Pinned to both, it still speaks to its owner alone.
        TurnContextBuilder.Build(trigger, room, Snap(), Jules, pinned: [Owner, Member]).Audience.ShouldBe(new HashSet<PersonId> { new(Owner) });
    }

    [Theory]
    [InlineData("a shared room holding both")]
    [InlineData("another person's private room")]
    public void a_job_trigger_outside_its_owners_private_room_starts_no_turn(string where)
    {
        // The owner is in each room and so is the agent: only the private-room rule can refuse.
        var room = where == "a shared room holding both"
            ? new Room { Id = Guid.NewGuid(), OrgId = G.OrgId, Kind = RoomKind.Shared, People = [Owner, Member], Agents = ["jules"] }
            : PrivateRoomOf(Member, Member, Owner);

        Should.Throw<InvalidOperationException>(() => TurnContextBuilder.Build(JobTrigger(room, Owner), room, Snap(), Jules))
            .Message.ShouldBe("A job's trigger starts a turn only in its owner's private room with the agent.");
    }

    [Fact]
    public void shared_room_job_trigger_targets_shared_room_and_its_members()
    {
        var shared = new Room { Id = Guid.NewGuid(), OrgId = G.OrgId, Kind = RoomKind.Shared, People = [Owner, Member], Agents = ["jules"] };
        var trigger = JobMessage(shared, new JobPost(JobPart.Trigger, Owner, "Team digest", SharedRoom: true));

        var ctx = TurnContextBuilder.Build(trigger, shared, Snap(), Jules);

        ctx.Speaker.ShouldBe(new PersonId(Owner));
        ctx.Room.ShouldBe(new RoomId(shared.Id));
        ctx.Audience.ShouldBe(new HashSet<PersonId> { new(Owner), new(Member) });
        ctx.InitiatedBy.ShouldBe([new Initiator(InitiatorKind.Job, JobId.ToString())]);

        // OutputScope returns Scope.Room when TargetRoomId is set, Scope.Person otherwise.
        var sharedJob = new Meshstead.Jobs.Job
        {
            Id = JobId, OrgId = G.OrgId, Owner = Owner, Agent = "jules", Name = "Digest", TargetRoomId = shared.Id,
        };
        Meshstead.Jobs.JobChecks.OutputScope(sharedJob).ShouldBe(Scope.Room(new RoomId(shared.Id)));
        var privateJob = new Meshstead.Jobs.Job
        {
            Id = JobId, OrgId = G.OrgId, Owner = Owner, Agent = "jules", Name = "Private",
        };
        Meshstead.Jobs.JobChecks.OutputScope(privateJob).ShouldBe(Scope.Person(new PersonId(Owner)));
    }

    [Theory]
    [InlineData("an output post")]
    [InlineData("a notice")]
    [InlineData("a job message with no post")]
    [InlineData("a trigger whose job id does not parse")]
    public void a_job_output_never_starts_a_turn(string what)
    {
        var room = PrivateRoomOf(Owner, Owner);
        var message = JobMessage(room, what switch
        {
            "an output post" => new JobPost(JobPart.Output, Owner, "Weekly summary"),
            "a notice" => new JobPost(JobPart.Notice, Owner, "Weekly summary"),
            "a trigger whose job id does not parse" => new JobPost(JobPart.Trigger, Owner, "Weekly summary"),
            _ => null,
        });
        if (what == "a trigger whose job id does not parse") message.AuthorId = "not-a-guid";

        Should.Throw<InvalidOperationException>(() => TurnContextBuilder.Build(message, room, Snap(), Jules))
            .Message.ShouldBe("A turn can only be triggered by a person's message or a job's trigger.");
    }

    [Fact]
    public void a_person_trigger_is_built_as_today()
    {
        var both = new Room { Id = Guid.NewGuid(), OrgId = G.OrgId, Kind = RoomKind.Shared, People = [Owner, Member], Agents = ["jules"] };
        MessageRecord In(Room room, AuthorKind kind, string author) =>
            new() { Id = Guid.NewGuid(), ThreadId = Guid.NewGuid(), RoomId = room.Id, AuthorKind = kind, AuthorId = author };
        var shared = TurnContextBuilder.Build(In(both, AuthorKind.Person, Member.ToString()), both, Snap(), Jules);
        shared.Speaker.ShouldBe(new PersonId(Member));
        shared.Audience.ShouldBe(new HashSet<PersonId> { new(Owner), new(Member) });
        shared.InitiatedBy.ShouldBe([new Initiator(InitiatorKind.Person, Member.ToString())]);

        // In the owner's private room, the owner's own message is built as any person's is.
        var room = PrivateRoomOf(Owner, Owner);
        var ctx = TurnContextBuilder.Build(In(room, AuthorKind.Person, Owner.ToString()), room, Snap(), Jules);
        ctx.Speaker.ShouldBe(new PersonId(Owner));
        ctx.Audience.ShouldBe(new HashSet<PersonId> { new(Owner) });
        ctx.InitiatedBy.ShouldBe([new Initiator(InitiatorKind.Person, Owner.ToString())]);

        // The refusal of an agent's message keeps its meaning, in the reworded sentence.
        Should.Throw<InvalidOperationException>(() => TurnContextBuilder.Build(In(both, AuthorKind.Agent, "jules"), both, Snap(), Jules))
            .Message.ShouldBe("A turn can only be triggered by a person's message or a job's trigger.");
    }

    [Fact]
    public void a_turns_stored_initiator_is_read_back_not_rebuilt()
    {
        var room = PrivateRoomOf(Owner, Owner);
        var stored = new Initiator(InitiatorKind.Job, Guid.NewGuid().ToString());

        TurnContextBuilder.Build(JobTrigger(room, Owner), room, Snap(), Jules, initiatedBy: [stored]).InitiatedBy.ShouldBe([stored]);
    }
}
