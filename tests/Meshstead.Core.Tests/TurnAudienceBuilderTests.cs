using Meshstead.Circles;
using Meshstead.Rooms;
using Meshstead.Turns;

namespace Meshstead.Core.Tests;

/// <summary>
/// A turn speaks to the people who were in its room when it started, less anyone who has left since. Someone who joins
/// mid-turn is never in it. A turn from before audiences were pinned is built from the room as it is now.
/// </summary>
public class TurnAudienceBuilderTests
{
    private static readonly Guid Jeff = Guid.NewGuid();
    private static readonly Guid Amanda = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private static readonly CircleSnapshot Circle = new(new CircleId(Guid.NewGuid()), new Dictionary<PersonId, CircleRole>(),
        new Dictionary<RoomId, IReadOnlySet<PersonId>>(), []);

    private static (MessageRecord Trigger, Room Room) Scene(params Guid[] people)
    {
        var room = new Room { Id = Guid.NewGuid(), CircleId = Circle.Id.Value, People = [.. people], Agents = ["jules"] };
        var trigger = new MessageRecord
        {
            Id = Guid.NewGuid(), ThreadId = Guid.NewGuid(), RoomId = room.Id, AuthorKind = AuthorKind.Person, AuthorId = Jeff.ToString(),
        };
        return (trigger, room);
    }

    private static IEnumerable<Guid> Audience(TurnContext ctx) => ctx.Audience.Select(p => p.Value).Order();

    [Fact]
    public void someone_who_joined_since_the_turn_started_is_not_spoken_to()
    {
        var (trigger, room) = Scene(Jeff, Amanda, Bob);

        var ctx = TurnContextBuilder.Build(trigger, room, Circle, new AgentId("jules"), pinned: [Jeff, Amanda]);

        Audience(ctx).ShouldBe(new[] { Jeff, Amanda }.Order());
    }

    [Fact]
    public void someone_who_left_since_the_turn_started_drops_out()
    {
        var (trigger, room) = Scene(Jeff);

        var ctx = TurnContextBuilder.Build(trigger, room, Circle, new AgentId("jules"), pinned: [Jeff, Amanda]);

        Audience(ctx).ShouldBe([Jeff]);
    }

    [Fact]
    public void a_turn_from_before_pinning_speaks_to_the_room_as_it_is_now()
    {
        var (trigger, room) = Scene(Jeff, Amanda, Bob);

        var ctx = TurnContextBuilder.Build(trigger, room, Circle, new AgentId("jules"), pinned: null);

        Audience(ctx).ShouldBe(new[] { Jeff, Amanda, Bob }.Order());
    }
}
