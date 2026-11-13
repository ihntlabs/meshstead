using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Meshstead.Web.Setup;
using Microsoft.AspNetCore.Http.HttpResults;
using Wolverine.Http;

namespace Meshstead.Web.Tests.Rooms;

/// <summary>
/// The decisions of a room endpoint, called as plain functions: no host and no database. What Wolverine does with them (the
/// order, the stop, the commit) is pinned through the host in <c>RoomManageTests</c> and <c>WireSurfaceTests</c>.
/// </summary>
public class RoomEndpointDecisionTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void the_gate_answers_continue_403_or_404()
    {
        // WolverineContinue is a struct: it is recognised by type, never by reference.
        (RoomGate.Allowed.Answer() is WolverineContinue).ShouldBeTrue();

        var forbidden = RoomGate.Forbidden.Answer().ShouldBeOfType<StatusCodeHttpResult>();
        forbidden.StatusCode.ShouldBe(403);

        RoomGate.NotFound.Answer().ShouldBeOfType<NotFound>();
    }

    public static TheoryData<string> TooLong() => [new string('n', Names.MaxLength + 1)];

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [MemberData(nameof(TooLong))]
    public void a_blank_or_long_name_is_a_400(string name)
    {
        var problem = RenameRoomEndpoint.Validate(new RenameRoom(name)).ShouldBeOfType<ProblemHttpResult>();

        problem.StatusCode.ShouldBe(400);
        problem.ProblemDetails.Title.ShouldBe(RenameRoomEndpoint.NameTitle);
    }

    public static TheoryData<string> GoodNames() =>
        ["Family", new string('n', Names.MaxLength), "  " + new string('n', Names.MaxLength) + "  "];

    /// <summary>Includes a name of exactly the longest length, and one that is only that long once trimmed.</summary>
    [Theory]
    [MemberData(nameof(GoodNames))]
    public void a_good_name_continues(string name) =>
        (RenameRoomEndpoint.Validate(new RenameRoom(name)) is WolverineContinue).ShouldBeTrue();

    [Fact]
    public void renaming_trims_notes_and_tells_the_room()
    {
        var owner = new Person { Id = Guid.NewGuid(), OrgId = Guid.NewGuid() };
        var member = Guid.NewGuid();
        var room = new Room
        {
            Id = Guid.NewGuid(), OrgId = owner.OrgId, Kind = RoomKind.Shared, Name = "Old", Owner = owner.Id, People = [member],
        };

        var (change, notice) = RenameRoomEndpoint.Put(new RenameRoom("  New  "), room, owner, new FixedClock());

        change.Room.Name.ShouldBe("New");
        change.IsNew.ShouldBeFalse();
        var audit = change.Audits.ShouldHaveSingleItem();
        (audit.Kind, audit.Actor, audit.Subject, audit.At).ShouldBe((RoomEventKind.Renamed, owner.Id, null, Now));
        change.Notices.ShouldBeEmpty();
        notice.Event.ShouldBe("roomChanged");
        notice.RoomId.ShouldBe(room.Id);
        notice.People.ShouldBe(HubRoomNotifier.Audience(room, room.People));
        notice.People.ShouldBe([member, owner.Id], ignoreOrder: true);
    }

    [Fact]
    public void deleting_a_room_tells_its_people_and_its_owner_who_is_not_one_of_them()
    {
        var owner = Guid.NewGuid();
        var member = Guid.NewGuid();
        var room = new Room
        {
            Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), Kind = RoomKind.Shared, Name = "Old", Owner = owner, People = [member],
        };

        var notice = LifecycleNotice.RoomDeleted(room);

        notice.Event.ShouldBe("roomDeleted");
        notice.RoomId.ShouldBe(room.Id);
        notice.ThreadId.ShouldBeNull();
        notice.People.ShouldBe(HubRoomNotifier.Audience(room, room.People));
        notice.People.ShouldBe([member, owner], ignoreOrder: true);
    }
}
