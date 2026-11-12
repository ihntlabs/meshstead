using Meshstead.Circles;

namespace Meshstead.Core.Tests;

/// <summary>
/// Who may see what a turn puts out: the tags of what it read are added, and once it has read something private, the
/// output is for exactly those people the turn spoke to who may see it by itself, and for nobody when none may.
/// </summary>
public class TurnOutputsTests
{
    private static readonly PersonId Jeff = new(Guid.NewGuid());
    private static readonly PersonId Amanda = new(Guid.NewGuid());
    private static readonly PersonId Gus = new(Guid.NewGuid());
    private static readonly PersonId Bob = new(Guid.NewGuid());
    private static readonly RoomId Room = new(Guid.NewGuid());
    private static readonly RoomId Other = new(Guid.NewGuid());
    private static readonly CircleId CircleId = new(Guid.NewGuid());

    /// <summary>Jeff and Amanda (members), Gus (a guest) and Bob in the room; Other holds Amanda and Bob.</summary>
    private static readonly CircleSnapshot Circle = new(CircleId,
        new Dictionary<PersonId, CircleRole> { [Jeff] = CircleRole.Admin, [Amanda] = CircleRole.Member, [Gus] = CircleRole.Guest, [Bob] = CircleRole.Member },
        new Dictionary<RoomId, IReadOnlySet<PersonId>> { [Room] = new HashSet<PersonId> { Jeff, Amanda, Gus, Bob }, [Other] = new HashSet<PersonId> { Amanda, Bob } },
        []);

    private static TurnContext Turn(params PersonId[] audience) =>
        new(CircleId, Room, new ThreadId(Guid.NewGuid()), Jeff, audience.ToHashSet(), new AgentId("jules"), null,
            [new Initiator(InitiatorKind.Person, Jeff.ToString())], new TurnId(Guid.NewGuid()));

    private static Visibility Of(Scope scope, params PersonId[] shared) =>
        new(scope, new HashSet<string> { "own" }, shared.ToHashSet(), false);

    private static bool Sees(PersonId p, Visibility v) => VisibilityPolicy.CanSee(p, v, Circle);

    [Fact]
    public void the_tags_of_what_the_turn_read_are_added_and_nothing_else_changes()
    {
        var out_ = TurnOutputs.For(Of(Scope.Room(Room)), Turn(Jeff, Amanda), ["work"], readPrivate: false, Circle);

        out_.Scope.ShouldBe(Scope.Room(Room));
        out_.Tags.Order(StringComparer.Ordinal).ShouldBe(["own", "work"]);
        out_.SharedWith.ShouldBeEmpty();
    }

    [Fact]
    public void after_a_private_read_a_room_output_is_for_exactly_the_people_the_turn_spoke_to()
    {
        var out_ = TurnOutputs.For(Of(Scope.Room(Room)), Turn(Jeff, Amanda), ["work"], readPrivate: true, Circle);

        out_.Scope.ShouldBe(Scope.Person(Jeff));
        out_.SharedWith.ShouldBe([Amanda]);
        out_.Tags.Order(StringComparer.Ordinal).ShouldBe(["own", "work"]);
        out_.GuestVisible.ShouldBeFalse();
    }

    [Fact]
    public void a_circle_output_that_is_not_guest_visible_is_not_shared_with_a_guest()
    {
        var out_ = TurnOutputs.For(Of(Scope.Circle(CircleId)), Turn(Jeff, Amanda, Gus), [], readPrivate: true, Circle);

        out_.Scope.ShouldBe(Scope.Person(Jeff));
        out_.SharedWith.ShouldBe([Amanda]);
        Sees(Gus, out_).ShouldBeFalse();
    }

    [Fact]
    public void a_person_scoped_output_is_only_for_those_of_the_audience_who_could_see_it()
    {
        // Amanda's, shared with Jeff and with Bob, who was not spoken to.
        var out_ = TurnOutputs.For(Of(Scope.Person(Amanda), Jeff, Bob), Turn(Jeff, Amanda), ["work"], readPrivate: true, Circle);

        new[] { Jeff, Amanda }.ShouldAllBe(p => Sees(p, out_));
        Sees(Bob, out_).ShouldBeFalse();
        out_.Tags.Order(StringComparer.Ordinal).ShouldBe(["own", "work"]);
    }

    [Fact]
    public void another_rooms_output_is_only_for_those_of_the_audience_in_that_room()
    {
        // The speaker can't see it himself: the first of the audience who can holds it.
        var out_ = TurnOutputs.For(Of(Scope.Room(Other)), Turn(Jeff, Amanda), [], readPrivate: true, Circle);

        Sees(Amanda, out_).ShouldBeTrue();
        Sees(Jeff, out_).ShouldBeFalse();
        Sees(Bob, out_).ShouldBeFalse();
        out_.Scope.ShouldBe(Scope.Person(Amanda));
    }

    [Fact]
    public void an_output_no_one_spoken_to_may_see_is_visible_to_nobody()
    {
        var out_ = TurnOutputs.For(Of(Scope.Person(Bob)), Turn(Jeff, Amanda), [], readPrivate: true, Circle);

        new[] { Jeff, Amanda, Gus, Bob }.ShouldAllBe(p => !Sees(p, out_));
    }
}
