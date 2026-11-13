using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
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

    private static Room SharedRoom(Person owner, params Guid[] people) => new()
    {
        Id = Guid.NewGuid(), OrgId = owner.OrgId, Kind = RoomKind.Shared, Name = "Room", Owner = owner.Id, People = [.. people],
    };

    private static Person Owner() => new() { Id = Guid.NewGuid(), OrgId = Guid.NewGuid() };

    /// <summary>An admin of the owner's org who is not the owner (nor in the room): the caller who changes a room they do not own.</summary>
    private static Person Admin(Person owner) => new() { Id = Guid.NewGuid(), OrgId = owner.OrgId, Role = OrgRole.Admin };

    [Fact]
    public void archiving_an_archived_room_changes_and_sends_nothing()
    {
        var owner = Owner();
        var earlier = Now.AddDays(-3);
        var by = Guid.NewGuid();
        var room = SharedRoom(owner, Guid.NewGuid());
        room.ArchivedAt = earlier;
        room.ArchivedBy = by;

        var (change, messages) = ArchiveRoomEndpoint.Post(room, owner, new FixedClock());

        change.ShouldBeNull();
        messages.ShouldBeEmpty();
        (room.ArchivedAt, room.ArchivedBy).ShouldBe((earlier, by));
    }

    [Fact]
    public void archiving_notes_stops_the_workspace_and_tells_the_room()
    {
        var owner = Owner();
        var member = Guid.NewGuid();
        var admin = Admin(owner);
        var room = SharedRoom(owner, member);

        var (change, messages) = ArchiveRoomEndpoint.Post(room, admin, new FixedClock());

        change.ShouldNotBeNull().Room.ShouldBeSameAs(room);
        change.IsNew.ShouldBeFalse();
        (room.ArchivedAt, room.ArchivedBy).ShouldBe((Now, admin.Id));
        var audit = change.Audits.ShouldHaveSingleItem();
        (audit.Kind, audit.Actor, audit.Subject, audit.At).ShouldBe((RoomEventKind.Archived, admin.Id, null, Now));
        var notice = change.Notices.ShouldHaveSingleItem();
        (notice.Kind, notice.Actor, notice.Subject, notice.At).ShouldBe((RoomEventKind.Archived, admin.Id, null, Now));

        messages.Count.ShouldBe(3);
        messages[0].ShouldBe(new RoomArchived(room.Id));
        messages[1].ShouldBe(new StopWorkspace(WorkspaceKey.ForRoom(room.Id)));
        var told = messages[2].ShouldBeOfType<LifecycleNotice>();
        (told.Event, told.RoomId, told.ThreadId).ShouldBe(("roomChanged", room.Id, null));
        told.People.ShouldBe(HubRoomNotifier.Audience(room, room.People));
        told.People.ShouldBe([member, owner.Id], ignoreOrder: true);
    }

    [Fact]
    public void restoring_a_live_room_changes_and_sends_nothing()
    {
        var owner = Owner();
        var room = SharedRoom(owner, Guid.NewGuid());

        var (change, messages) = RestoreRoomEndpoint.Post(room, owner, new FixedClock());

        change.ShouldBeNull();
        messages.ShouldBeEmpty();
        room.Archived.ShouldBeFalse();
    }

    [Fact]
    public void restoring_notes_and_tells_the_room()
    {
        var owner = Owner();
        var member = Guid.NewGuid();
        var admin = Admin(owner);
        var room = SharedRoom(owner, member);
        room.ArchivedAt = Now.AddDays(-1);
        room.ArchivedBy = admin.Id;

        var (change, messages) = RestoreRoomEndpoint.Post(room, admin, new FixedClock());

        change.ShouldNotBeNull().Room.ShouldBeSameAs(room);
        (room.ArchivedAt, room.ArchivedBy).ShouldBe((null, null));
        var audit = change.Audits.ShouldHaveSingleItem();
        (audit.Kind, audit.Actor, audit.Subject, audit.At).ShouldBe((RoomEventKind.Restored, admin.Id, null, Now));
        var shown = change.Notices.ShouldHaveSingleItem();
        (shown.Kind, shown.Actor).ShouldBe((RoomEventKind.Restored, admin.Id));
        var told = messages.ShouldHaveSingleItem().ShouldBeOfType<LifecycleNotice>();
        (told.Event, told.RoomId).ShouldBe(("roomChanged", room.Id));
        told.People.ShouldBe(HubRoomNotifier.Audience(room, room.People));
        told.People.ShouldBe([member, owner.Id], ignoreOrder: true);
    }

    [Fact]
    public void handing_to_the_current_owner_changes_nothing()
    {
        var owner = Owner();
        var room = SharedRoom(owner, owner.Id);

        var (change, notice) = TransferRoomEndpoint.Put(new TransferRoom(owner.Id), room, owner, new FixedClock());

        change.ShouldBeNull();
        notice.ShouldBeNull();
        room.Owner.ShouldBe(owner.Id);
    }

    [Fact]
    public void handing_on_notes_the_hand_over_and_tells_the_room()
    {
        var owner = Owner();
        var member = Guid.NewGuid();
        var admin = Admin(owner);
        var room = SharedRoom(owner, owner.Id, member);

        var (change, notice) = TransferRoomEndpoint.Put(new TransferRoom(member), room, admin, new FixedClock());

        room.Owner.ShouldBe(member);
        change.ShouldNotBeNull().Room.ShouldBeSameAs(room);
        var audit = change.Audits.ShouldHaveSingleItem();
        (audit.Kind, audit.Actor, audit.Subject, audit.At).ShouldBe((RoomEventKind.OwnerChanged, admin.Id, member, Now));
        var shown = change.Notices.ShouldHaveSingleItem();
        (shown.Kind, shown.Actor, shown.Subject).ShouldBe((RoomEventKind.OwnerChanged, admin.Id, member));
        audit.Actor.ShouldNotBe(owner.Id, "not the owner it had");
        audit.Actor.ShouldNotBe(member, "not the owner it has");
        notice.ShouldNotBeNull().Event.ShouldBe("roomChanged");
        notice.People.ShouldBe(HubRoomNotifier.Audience(room, room.People));
        notice.People.ShouldBe([owner.Id, member], ignoreOrder: true);
    }

    private static TransferTarget Roles(params (Guid Person, OrgRole Role)[] roles) =>
        new(roles.ToDictionary(r => new PersonId(r.Person), r => r.Role));

    [Fact]
    public void a_target_who_may_not_own_is_a_400()
    {
        var owner = Owner();
        var member = Guid.NewGuid();
        var guest = Guid.NewGuid();
        var outsider = Guid.NewGuid();
        var room = SharedRoom(owner, owner.Id, member, guest);

        void Refused(Guid person, TransferTarget target) =>
            TransferRoomEndpoint.Validate(new TransferRoom(person), room, target).ShouldBeOfType<ProblemHttpResult>().ProblemDetails
                .ShouldSatisfyAllConditions(p => p.Status.ShouldBe(400), p => p.Title.ShouldBe(TransferRoomEndpoint.CannotOwnTitle));

        Refused(guest, Roles((guest, OrgRole.Guest)));           // in the room, but a guest
        Refused(outsider, Roles((outsider, OrgRole.Member)));    // an owner-grade role, but not in the room
        Refused(member, Roles());                                // in the room, but no role was found (missing, or in another org)

        // Control: in the room and not a guest.
        (TransferRoomEndpoint.Validate(new TransferRoom(member), room, Roles((member, OrgRole.Member))) is WolverineContinue).ShouldBeTrue();
        (TransferRoomEndpoint.Validate(new TransferRoom(member), room, Roles((member, OrgRole.Admin))) is WolverineContinue).ShouldBeTrue();
    }

    [Fact]
    public void the_agents_are_stored_distinct()
    {
        var owner = Owner();
        var member = Guid.NewGuid();
        var admin = Admin(owner);
        var room = SharedRoom(owner, member);
        room.Agents = ["old"];

        var (change, notice) = SetRoomAgentsEndpoint.Put(new RoomAgents { "b", "a", "b", "a" }, room, admin, new FixedClock());

        room.Agents.ShouldBe(["b", "a"]);
        change.Room.ShouldBeSameAs(room);
        var audit = change.Audits.ShouldHaveSingleItem();
        (audit.Kind, audit.Actor, audit.Subject, audit.At).ShouldBe((RoomEventKind.AgentsChanged, admin.Id, null, Now));
        change.Notices.ShouldBeEmpty();
        notice.Event.ShouldBe("roomChanged");
        notice.People.ShouldBe(HubRoomNotifier.Audience(room, room.People));
        notice.People.ShouldBe([member, owner.Id], ignoreOrder: true);
    }
}
