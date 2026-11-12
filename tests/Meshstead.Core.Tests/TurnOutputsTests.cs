namespace Meshstead.Core.Tests;

/// <summary>
/// Who may see what a turn puts out: the tags of what it read are added, and once it has read something private, an
/// output as wide as the room or the circle narrows to exactly the people it spoke to. Nothing is ever widened.
/// </summary>
public class TurnOutputsTests
{
    private static readonly PersonId Jeff = new(Guid.NewGuid());
    private static readonly PersonId Amanda = new(Guid.NewGuid());
    private static readonly PersonId Gus = new(Guid.NewGuid());
    private static readonly RoomId Room = new(Guid.NewGuid());
    private static readonly CircleId Circle = new(Guid.NewGuid());

    private static TurnContext Turn(params PersonId[] audience) =>
        new(Circle, Room, new ThreadId(Guid.NewGuid()), Jeff, audience.ToHashSet(), new AgentId("jules"), null,
            [new Initiator(InitiatorKind.Person, Jeff.ToString())], new TurnId(Guid.NewGuid()));

    private static Visibility Of(Scope scope, params PersonId[] shared) =>
        new(scope, new HashSet<string> { "own" }, shared.ToHashSet(), false);

    [Fact]
    public void the_tags_of_what_the_turn_read_are_added_and_nothing_else_changes()
    {
        var out_ = TurnOutputs.For(Of(Scope.Room(Room)), Turn(Jeff, Amanda), ["work"], readPrivate: false);

        out_.Scope.ShouldBe(Scope.Room(Room));
        out_.Tags.Order(StringComparer.Ordinal).ShouldBe(["own", "work"]);
        out_.SharedWith.ShouldBeEmpty();
    }

    [Fact]
    public void after_a_private_read_a_room_output_is_for_exactly_the_people_the_turn_spoke_to()
    {
        var out_ = TurnOutputs.For(Of(Scope.Room(Room)), Turn(Jeff, Amanda), ["work"], readPrivate: true);

        out_.Scope.ShouldBe(Scope.Person(Jeff));
        out_.SharedWith.ShouldBe([Amanda]);
        out_.Tags.Order(StringComparer.Ordinal).ShouldBe(["own", "work"]);
        out_.GuestVisible.ShouldBeFalse();
    }

    [Fact]
    public void a_circle_output_narrows_the_same_way()
    {
        var out_ = TurnOutputs.For(Of(Scope.Circle(Circle)) with { GuestVisible = true }, Turn(Jeff, Amanda), [], readPrivate: true);

        out_.Scope.ShouldBe(Scope.Person(Jeff));
        out_.SharedWith.ShouldBe([Amanda]);
        out_.GuestVisible.ShouldBeFalse();
    }

    [Fact]
    public void a_person_scoped_output_stays_that_persons_with_its_shares_cut_to_the_audience()
    {
        var out_ = TurnOutputs.For(Of(Scope.Person(Amanda), Jeff, Gus), Turn(Jeff, Amanda), ["work"], readPrivate: true);

        out_.Scope.ShouldBe(Scope.Person(Amanda));
        out_.SharedWith.ShouldBe([Jeff]);
        out_.Tags.Order(StringComparer.Ordinal).ShouldBe(["own", "work"]);
    }

    [Fact]
    public void a_narrower_scope_than_the_room_is_never_widened()
    {
        // Another room's record: keeping it as the tool said is narrower than speaker-plus-audience could ever make it wider.
        var other = Scope.Room(new RoomId(Guid.NewGuid()));
        var out_ = TurnOutputs.For(Of(other), Turn(Jeff, Amanda), ["work"], readPrivate: true);

        out_.Scope.ShouldBe(other);
        out_.SharedWith.ShouldBeEmpty();
        out_.Tags.Order(StringComparer.Ordinal).ShouldBe(["own", "work"]);
    }
}
