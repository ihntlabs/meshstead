using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Web.Admin;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Meshstead.Web.Setup;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Wolverine;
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

    // ---- SetRoomPeople, LeaveRoom, CreateSharedRoom ----

    private static Person Someone(OrgRole role, Guid orgId, DateTimeOffset? createdAt = null) =>
        new() { Id = Guid.NewGuid(), OrgId = orgId, Role = role, CreatedAt = createdAt };

    /// <summary>What the loader hands <c>Put</c> when the owner goes: every id, and the people themselves.</summary>
    private static OrgPeople Everyone(params Person[] people) => new([.. people.Select(p => p.Id)], people);

    private static OrgPeople IdsOnly(params Guid[] ids) => new(ids, null);

    [Fact]
    public void removing_the_owner_hands_on_and_notes_both()
    {
        var owner = Owner();
        var guest = Someone(OrgRole.Guest, owner.OrgId);
        var caller = Someone(OrgRole.Admin, owner.OrgId, Now.AddDays(-1));
        var fallback = Someone(OrgRole.Admin, owner.OrgId, Now.AddDays(-30)); // the earlier admin: neither the caller nor the owner
        var room = SharedRoom(owner, owner.Id, guest.Id);
        room.JoinedAt = new() { [owner.Id] = Now.AddDays(-9), [guest.Id] = Now.AddDays(-8) };

        // Only a guest is left: a guest never takes a room over, so it falls to the earliest admin, who does not join it.
        var (change, messages) = SetRoomPeopleEndpoint.Put([guest.Id], room, caller, Everyone(owner, guest, caller, fallback), new FixedClock());

        room.Owner.ShouldBe(fallback.Id);
        room.People.ShouldBe([guest.Id]);
        room.JoinedAt.Keys.ShouldBe([guest.Id]);
        change.Room.ShouldBeSameAs(room);
        change.IsNew.ShouldBeFalse();
        change.Audits.Select(a => a.Kind).ShouldBe([RoomEventKind.OwnerChanged, RoomEventKind.PeopleChanged]);
        change.Audits.ShouldAllBe(a => a.Actor == caller.Id && a.At == Now);
        change.Audits.Select(a => a.Subject).ShouldBe([fallback.Id, null]);
        var shown = change.Notices.ShouldHaveSingleItem();
        (shown.Kind, shown.Actor, shown.Subject, shown.At).ShouldBe((RoomEventKind.OwnerChanged, caller.Id, fallback.Id, Now));

        messages.Count.ShouldBe(2);
        var gone = messages[0].ShouldBeOfType<RoomPeopleChanged>();
        gone.RoomId.ShouldBe(room.Id);
        gone.Removed.ShouldBe([owner.Id]);
        var told = messages[1].ShouldBeOfType<LifecycleNotice>();
        (told.Event, told.RoomId, told.ThreadId).ShouldBe(("roomChanged", room.Id, null));
        told.People.ShouldBe([owner.Id, guest.Id, fallback.Id], ignoreOrder: true); // the owner who went, the guest who stays, the new owner
    }

    [Fact]
    public void removing_the_owner_hands_on_to_the_longest_standing_member_who_is_not_a_guest()
    {
        var owner = Owner();
        var guest = Someone(OrgRole.Guest, owner.OrgId);
        var later = Someone(OrgRole.Member, owner.OrgId);
        var earlier = Someone(OrgRole.Member, owner.OrgId);
        var caller = Someone(OrgRole.Admin, owner.OrgId, Now.AddDays(-1));
        var room = SharedRoom(owner, owner.Id, guest.Id, later.Id, earlier.Id);
        room.JoinedAt = new()
        {
            [owner.Id] = Now.AddDays(-9), [guest.Id] = Now.AddDays(-8), [later.Id] = Now.AddDays(-2), [earlier.Id] = Now.AddDays(-4),
        };

        var (change, _) = SetRoomPeopleEndpoint.Put([guest.Id, later.Id, earlier.Id], room, caller,
            Everyone(owner, guest, later, earlier, caller), new FixedClock());

        room.Owner.ShouldBe(earlier.Id);
        change.Audits.First().Subject.ShouldBe(earlier.Id);
        change.Audits.First().Actor.ShouldBe(caller.Id);
    }

    [Fact]
    public void an_admin_adding_themselves_is_announced()
    {
        var owner = Owner();
        var member = Guid.NewGuid();
        var admin = Admin(owner);
        var other = Admin(owner);
        var room = SharedRoom(owner, owner.Id, member);

        // Control: an admin adding someone else (another admin) is audited as a people change and announced to no one.
        var (quiet, _) = SetRoomPeopleEndpoint.Put([owner.Id, member, other.Id], room, admin, IdsOnly(), new FixedClock());
        quiet.Audits.Select(a => a.Kind).ShouldBe([RoomEventKind.PeopleChanged]);
        quiet.Notices.ShouldBeEmpty();

        var (change, messages) = SetRoomPeopleEndpoint.Put([owner.Id, member, other.Id, admin.Id], room, admin, IdsOnly(), new FixedClock());

        change.Audits.Select(a => a.Kind).ShouldBe([RoomEventKind.AdminJoined, RoomEventKind.PeopleChanged]);
        change.Audits.ShouldAllBe(a => a.Actor == admin.Id);
        change.Audits[0].Subject.ShouldBe(admin.Id);
        var shown = change.Notices.ShouldHaveSingleItem();
        (shown.Kind, shown.Actor, shown.Subject, shown.At).ShouldBe((RoomEventKind.AdminJoined, admin.Id, admin.Id, Now));
        room.JoinedAt[admin.Id].ShouldBe(Now);
        messages.ShouldHaveSingleItem().ShouldBeOfType<LifecycleNotice>(); // nobody was removed: no RoomPeopleChanged
    }

    [Fact]
    public void the_people_are_stored_in_the_order_asked()
    {
        var owner = Owner();
        var (a, b, c, fresh) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var room = SharedRoom(owner, owner.Id, a, b, c);
        room.JoinedAt = new() { [owner.Id] = Now.AddDays(-4), [a] = Now.AddDays(-3), [b] = Now.AddDays(-2), [c] = Now.AddDays(-1) };

        // Mutating the list in place (take b out, put fresh on the end) would leave [owner, a, c, fresh].
        SetRoomPeopleEndpoint.Put([c, fresh, a, c, owner.Id], room, owner, IdsOnly(), new FixedClock());

        room.People.ShouldBe([c, fresh, a, owner.Id]);
        room.JoinedAt.Keys.ShouldBe([owner.Id, a, c, fresh], ignoreOrder: true);
    }

    [Fact]
    public void someone_taken_out_is_told_of_the_change_as_well_as_those_who_stay()
    {
        var owner = Owner();
        var staying = Guid.NewGuid();
        var going = Guid.NewGuid();
        var room = SharedRoom(owner, owner.Id, staying, going);

        var (change, messages) = SetRoomPeopleEndpoint.Put([owner.Id, staying], room, owner, IdsOnly(), new FixedClock());

        change.Audits.ShouldHaveSingleItem().Kind.ShouldBe(RoomEventKind.PeopleChanged);
        change.Notices.ShouldBeEmpty();
        messages.Count.ShouldBe(2);
        var gone = messages[0].ShouldBeOfType<RoomPeopleChanged>();
        gone.RoomId.ShouldBe(room.Id);
        gone.Removed.ShouldBe([going]);
        var told = messages[1].ShouldBeOfType<LifecycleNotice>();
        told.People.ShouldBe([going, staying, owner.Id], ignoreOrder: true, "the one taken out was in the room before: told, though no longer in it");
    }

    private static string? Title(IResult result) => (result as ProblemHttpResult)?.ProblemDetails.Title;

    [Fact]
    public void someone_outside_the_org_in_the_list_is_a_400()
    {
        var owner = Owner();
        var member = Guid.NewGuid();
        var room = SharedRoom(owner, owner.Id, member);

        var refused = SetRoomPeopleEndpoint.Validate([owner.Id, member, Guid.NewGuid()], room, owner, IdsOnly(owner.Id, member));

        refused.ShouldBeOfType<ProblemHttpResult>().StatusCode.ShouldBe(400);
        Title(refused).ShouldBe("Every person must be in this organization.");
        // Control: everyone known.
        (SetRoomPeopleEndpoint.Validate([owner.Id, member], room, owner, IdsOnly(owner.Id, member)) is WolverineContinue).ShouldBeTrue();
    }

    [Fact]
    public void an_archived_room_takes_no_one_new_but_lets_people_go()
    {
        var owner = Owner();
        var (member, newcomer) = (Guid.NewGuid(), Guid.NewGuid());
        var room = SharedRoom(owner, owner.Id, member);
        room.ArchivedAt = Now.AddDays(-1);
        var org = IdsOnly(owner.Id, member, newcomer);

        var refused = SetRoomPeopleEndpoint.Validate([owner.Id, member, newcomer], room, owner, org);

        refused.ShouldBeOfType<ProblemHttpResult>().StatusCode.ShouldBe(409);
        Title(refused).ShouldBe(RoomAccess.ArchivedTitle);
        (SetRoomPeopleEndpoint.Validate([owner.Id], room, owner, org) is WolverineContinue).ShouldBeTrue("control: removing from an archived room");
    }

    [Fact]
    public void the_owner_cannot_leave_themselves_out_but_an_owner_outside_the_room_can()
    {
        var owner = Owner();
        var member = Guid.NewGuid();
        var room = SharedRoom(owner, owner.Id, member);
        var org = IdsOnly(owner.Id, member);

        var refused = SetRoomPeopleEndpoint.Validate([member], room, owner, org);

        refused.ShouldBeOfType<ProblemHttpResult>().StatusCode.ShouldBe(409);
        Title(refused).ShouldBe(SetRoomPeopleEndpoint.HandOnFirstTitle);
        (SetRoomPeopleEndpoint.Validate([owner.Id, member], room, owner, org) is WolverineContinue).ShouldBeTrue("control: staying in");

        // An owner who is an admin outside the room has not left by leaving themselves out of the list.
        var outside = Admin(owner);
        room.Owner = outside.Id;
        (SetRoomPeopleEndpoint.Validate([member], room, outside, org) is WolverineContinue).ShouldBeTrue();
    }

    [Fact]
    public void a_people_change_with_two_faults_answers_the_400_first()
    {
        var owner = Owner();
        var member = Guid.NewGuid();
        var room = SharedRoom(owner, owner.Id, member);
        var stranger = Guid.NewGuid();

        // Someone outside the org AND the owner leaving themselves out: the 400, not the hand-on 409.
        Title(SetRoomPeopleEndpoint.Validate([member, stranger], room, owner, IdsOnly(owner.Id, member))).ShouldBe("Every person must be in this organization.");

        // Someone outside the org AND an addition to an archived room: the 400, not the archived 409.
        room.ArchivedAt = Now.AddDays(-1);
        Title(SetRoomPeopleEndpoint.Validate([owner.Id, member, stranger], room, owner, IdsOnly(owner.Id, member))).ShouldBe("Every person must be in this organization.");
    }

    [Fact]
    public void an_archived_room_is_refused_before_the_owner_is_asked_to_hand_on()
    {
        var owner = Owner();
        var (member, newcomer) = (Guid.NewGuid(), Guid.NewGuid());
        var room = SharedRoom(owner, owner.Id, member);
        room.ArchivedAt = Now.AddDays(-1);
        var org = IdsOnly(owner.Id, member, newcomer);

        // The owner leaves themselves out AND adds someone to an archived room: the archived 409 comes first.
        Title(SetRoomPeopleEndpoint.Validate([member, newcomer], room, owner, org)).ShouldBe(RoomAccess.ArchivedTitle);
        // Control: on a live room the same list is the hand-on 409.
        room.ArchivedAt = null;
        Title(SetRoomPeopleEndpoint.Validate([member, newcomer], room, owner, org)).ShouldBe(SetRoomPeopleEndpoint.HandOnFirstTitle);
    }

    [Fact]
    public void leaving_notes_the_leaver_and_tells_who_was_there()
    {
        var owner = Owner();
        var staying = Guid.NewGuid();
        var leaver = Admin(owner); // an org admin who is in the room but does not own it
        var room = SharedRoom(owner, owner.Id, staying, leaver.Id);
        room.JoinedAt = new() { [owner.Id] = Now.AddDays(-3), [staying] = Now.AddDays(-2), [leaver.Id] = Now.AddDays(-1) };

        var (change, messages) = LeaveRoomEndpoint.Post(room, leaver, new FixedClock());

        room.People.ShouldBe([owner.Id, staying]);
        room.JoinedAt.Keys.ShouldBe([owner.Id, staying], ignoreOrder: true);
        change.Room.ShouldBeSameAs(room);
        change.IsNew.ShouldBeFalse();
        var audit = change.Audits.ShouldHaveSingleItem();
        (audit.Kind, audit.Actor, audit.Subject, audit.At).ShouldBe((RoomEventKind.PeopleChanged, leaver.Id, leaver.Id, Now));
        change.Notices.ShouldBeEmpty();

        messages.Count.ShouldBe(2);
        var gone = messages[0].ShouldBeOfType<RoomPeopleChanged>();
        gone.RoomId.ShouldBe(room.Id);
        gone.Removed.ShouldBe([leaver.Id]);
        var told = messages[1].ShouldBeOfType<LifecycleNotice>();
        (told.Event, told.RoomId, told.ThreadId).ShouldBe(("roomChanged", room.Id, null));
        told.People.ShouldBe([owner.Id, staying, leaver.Id], ignoreOrder: true, "the leaver was there: told, though no longer in it");
    }

    [Fact]
    public void leaving_is_refused_for_a_private_room_the_last_person_and_the_owner_in_that_order()
    {
        var owner = Owner();
        var member = Someone(OrgRole.Member, owner.OrgId);

        var privateRoom = new Room { Id = Guid.NewGuid(), OrgId = owner.OrgId, Kind = RoomKind.Private, People = [owner.Id] };
        LeaveRoomEndpoint.Validate(privateRoom, owner).ShouldBeOfType<NotFound>("a private room is not left, even by its only person");

        var alone = SharedRoom(owner, owner.Id);
        var last = LeaveRoomEndpoint.Validate(alone, owner);
        last.ShouldBeOfType<ProblemHttpResult>().StatusCode.ShouldBe(409);
        Title(last).ShouldBe(LeaveRoomEndpoint.LastPersonTitle);

        var shared = SharedRoom(owner, owner.Id, member.Id);
        var handOn = LeaveRoomEndpoint.Validate(shared, owner);
        handOn.ShouldBeOfType<ProblemHttpResult>().StatusCode.ShouldBe(409);
        Title(handOn).ShouldBe(SetRoomPeopleEndpoint.HandOnFirstTitle);

        (LeaveRoomEndpoint.Validate(shared, member) is WolverineContinue).ShouldBeTrue("control: a member who is neither");
    }

    private static CreateSharedRoom Create(string name = "Room", List<Guid>? people = null, List<string>? agents = null) => new(name, people, agents);

    [Fact]
    public async Task a_guest_cannot_create_a_room()
    {
        var guest = Someone(OrgRole.Guest, Guid.NewGuid());

        // No session at all: the guest is refused before anything is read, and before the name is looked at.
        var refused = await CreateSharedRoomEndpoint.ValidateAsync(Create(" ", [Guid.NewGuid()]), guest, null!, CancellationToken.None);

        refused.ShouldBeOfType<StatusCodeHttpResult>().StatusCode.ShouldBe(403);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [MemberData(nameof(TooLong))]
    public async Task a_blank_or_long_room_name_is_a_400_before_anything_is_read(string name)
    {
        var caller = Someone(OrgRole.Member, Guid.NewGuid());

        var refused = await CreateSharedRoomEndpoint.ValidateAsync(Create(name, [Guid.NewGuid()]), caller, null!, CancellationToken.None);

        refused.ShouldBeOfType<ProblemHttpResult>().StatusCode.ShouldBe(400);
        Title(refused).ShouldBe(CreateSharedRoomEndpoint.NameTitle);
    }

    [Fact]
    public void the_creator_is_joined_first()
    {
        var caller = Someone(OrgRole.Admin, Guid.NewGuid());
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());

        // The creator lists themselves last, and someone twice: still first, and each once.
        var (response, change) = CreateSharedRoomEndpoint.Post(
            Create("  Family  ", [first, second, first, caller.Id], ["b", "a", "b"]), caller, new FixedClock());

        var room = change.Room;
        change.IsNew.ShouldBeTrue("a room being created is inserted, not stored over one that exists");
        room.Id.ShouldNotBe(Guid.Empty);
        (room.OrgId, room.Kind, room.Name, room.Owner).ShouldBe((caller.OrgId, RoomKind.Shared, "Family", caller.Id));
        room.People.ShouldBe([caller.Id, first, second]);
        room.Agents.ShouldBe(["b", "a"]);
        room.JoinedAt.Keys.ShouldBe([caller.Id, first, second], ignoreOrder: true);
        room.JoinedAt.Values.ShouldAllBe(at => at == Now);
        var audit = change.Audits.ShouldHaveSingleItem();
        (audit.Kind, audit.Actor, audit.Subject, audit.At, audit.RoomId, audit.OrgId).ShouldBe((RoomEventKind.Created, caller.Id, null, Now, room.Id, caller.OrgId));
        change.Notices.ShouldBeEmpty();

        var created = response.ShouldBeOfType<Created<RoomCreated>>();
        created.Location.ShouldBe($"/api/rooms/{room.Id}");
        created.Value.ShouldBe(new RoomCreated(room.Id));
    }

    /// <summary>A member of the room who is not its owner: the caller who starts, hides or dismisses (every actor is recorded as them).</summary>
    private static Person MemberOf(Person owner) => new() { Id = Guid.NewGuid(), OrgId = owner.OrgId, Role = OrgRole.Member };

    [Theory]
    [InlineData(null, StartThreadEndpoint.DefaultTitle)]
    [InlineData("", StartThreadEndpoint.DefaultTitle)]
    [InlineData("   ", StartThreadEndpoint.DefaultTitle)]
    [InlineData("  Plan the trip  ", "Plan the trip")]
    [InlineData("Plan the trip", "Plan the trip")]
    public void starting_a_thread_defaults_and_trims_the_title(string? asked, string expected)
    {
        var owner = Owner();
        var caller = MemberOf(owner);
        var room = SharedRoom(owner, owner.Id, caller.Id);

        var (response, start) = StartThreadEndpoint.Post(new StartThread(asked), room, caller);

        var created = response.ShouldBeOfType<Created<ThreadCreated>>();
        created.Location.ShouldBe($"/api/threads/{created.Value!.ThreadId}");
        created.Value.ThreadId.ShouldNotBe(Guid.Empty);
        start.StreamId.ShouldBe(created.Value.ThreadId, "the response names the chat that is started");
        var started = start.Events.ShouldHaveSingleItem().ShouldBeOfType<ThreadStarted>();
        // Started by the caller, who is not the room's owner.
        (started.ThreadId, started.RoomId, started.OrgId, started.Title, started.StartedBy)
            .ShouldBe((created.Value.ThreadId, room.Id, room.OrgId, expected, caller.Id));
        started.StartedBy.ShouldNotBe(owner.Id);
    }

    [Fact]
    public void every_chat_started_has_its_own_id()
    {
        var owner = Owner();
        var room = SharedRoom(owner, owner.Id);

        var first = StartThreadEndpoint.Post(new StartThread("a"), room, owner).Item2;
        var second = StartThreadEndpoint.Post(new StartThread("a"), room, owner).Item2;

        first.StreamId.ShouldNotBe(second.StreamId);
    }

    [Fact]
    public void a_long_title_is_a_400_after_the_archive_check()
    {
        var owner = Owner();
        var live = SharedRoom(owner, owner.Id);
        var archived = SharedRoom(owner, owner.Id);
        archived.ArchivedAt = Now;
        var tooLong = new StartThread(new string('t', Meshstead.Web.Chat.Messages.MaxTitleLength + 1));

        var refusedLong = StartThreadEndpoint.Validate(tooLong, live);
        refusedLong.ShouldBeOfType<ProblemHttpResult>().StatusCode.ShouldBe(400);
        Title(refusedLong).ShouldBe(StartThreadEndpoint.TitleLengthTitle);

        // Both faults: the archived 409 comes first.
        var both = StartThreadEndpoint.Validate(tooLong, archived);
        both.ShouldBeOfType<ProblemHttpResult>().StatusCode.ShouldBe(409);
        Title(both).ShouldBe(RoomAccess.ArchivedTitle);

        // The archived room alone is refused too, and a good title in a live room is not.
        StartThreadEndpoint.Validate(new StartThread("Fine"), archived).ShouldBeOfType<ProblemHttpResult>().StatusCode.ShouldBe(409);
        (StartThreadEndpoint.Validate(new StartThread("Fine"), live) is WolverineContinue).ShouldBeTrue();
    }

    public static TheoryData<string> GoodTitles() =>
    [
        "", "   ",
        new string('t', Meshstead.Web.Chat.Messages.MaxTitleLength),
        "  " + new string('t', Meshstead.Web.Chat.Messages.MaxTitleLength) + "  ", // only that long once trimmed
    ];

    /// <summary>Includes a title of exactly the longest length, and one that is only that long once trimmed.</summary>
    [Theory]
    [MemberData(nameof(GoodTitles))]
    public void a_title_within_the_limit_continues(string title) =>
        (StartThreadEndpoint.Validate(new StartThread(title), SharedRoom(Owner())) is WolverineContinue).ShouldBeTrue();

    [Fact]
    public void hiding_stores_the_persons_record_for_that_thread()
    {
        var owner = Owner();
        var caller = MemberOf(owner);
        var other = MemberOf(owner);
        var thread = Guid.NewGuid();

        var stored = HideThreadEndpoint.Put(thread, caller, new FixedClock()).Entity;

        (stored.Id, stored.PersonId, stored.ThreadId, stored.At).ShouldBe((HiddenThread.IdFor(caller.Id, thread), caller.Id, thread, Now));
        // One record per person and chat: another person's, or another chat's, is a different record.
        stored.Id.ShouldNotBe(HideThreadEndpoint.Put(thread, other, new FixedClock()).Entity.Id);
        stored.Id.ShouldNotBe(HideThreadEndpoint.Put(Guid.NewGuid(), caller, new FixedClock()).Entity.Id);
    }

    [Fact]
    public void unhiding_deletes_the_persons_record_for_that_thread()
    {
        var owner = Owner();
        var caller = MemberOf(owner);
        var other = MemberOf(owner);
        var thread = Guid.NewGuid();

        var deleted = UnhideThreadEndpoint.Delete(thread, caller).Entity;

        deleted.Id.ShouldBe(HiddenThread.IdFor(caller.Id, thread));
        deleted.Id.ShouldNotBe(UnhideThreadEndpoint.Delete(thread, other).Entity.Id, "another person's record stays");
        deleted.Id.ShouldNotBe(UnhideThreadEndpoint.Delete(Guid.NewGuid(), caller).Entity.Id, "another chat's record stays");
    }

    [Fact]
    public void a_post_to_an_archived_room_is_refused_before_its_text_is_checked()
    {
        var owner = Owner();
        var live = SharedRoom(owner, owner.Id);
        var archived = SharedRoom(owner, owner.Id);
        archived.ArchivedAt = Now;

        // Whatever the text (empty, missing, too long, or fine), an archived room answers 409 and says nothing of the text.
        foreach (var text in new string?[] { "", null, new string('m', Meshstead.Web.Chat.Messages.MaxLength + 1), "Fine" })
        {
            var refused = PostMessageEndpoint.Validate(new PostMessage(text), archived);
            refused.ShouldBeOfType<ProblemHttpResult>().StatusCode.ShouldBe(409);
            Title(refused).ShouldBe(RoomAccess.ArchivedTitle);
        }

        // In a live room it is the text that is refused, with the 400.
        foreach (var text in new string?[] { "", null, new string('m', Meshstead.Web.Chat.Messages.MaxLength + 1) })
        {
            var refused = PostMessageEndpoint.Validate(new PostMessage(text), live);
            refused.ShouldBeOfType<ProblemHttpResult>().StatusCode.ShouldBe(400);
            Title(refused).ShouldBe(PostMessageEndpoint.TextTitle);
        }
    }

    [Theory]
    [InlineData("a")]
    [InlineData(" ")] // blank is still text: only empty is refused
    [InlineData("hello there")]
    public void a_short_or_blank_message_continues(string text) =>
        (PostMessageEndpoint.Validate(new PostMessage(text), SharedRoom(Owner())) is WolverineContinue).ShouldBeTrue();

    [Fact]
    public void a_message_of_exactly_the_longest_length_continues_and_one_more_is_a_400()
    {
        var room = SharedRoom(Owner());

        (PostMessageEndpoint.Validate(new PostMessage(new string('m', Meshstead.Web.Chat.Messages.MaxLength)), room) is WolverineContinue).ShouldBeTrue();
        PostMessageEndpoint.Validate(new PostMessage(new string('m', Meshstead.Web.Chat.Messages.MaxLength + 1)), room)
            .ShouldBeOfType<ProblemHttpResult>().StatusCode.ShouldBe(400);
    }

    /// <summary>A minute past the erase's retry budget, as the clock reads now.</summary>
    private static readonly DateTimeOffset RequestedPastTheBudget = Now - DeletionAnswer.ResendAfter - TimeSpan.FromMinutes(1);

    private static ThreadDeletion Deletion(Person asker, DateTimeOffset? completedAt, DateTimeOffset? requestedAt = null, DateTimeOffset? resentAt = null) => new()
    {
        Id = Guid.NewGuid(), OrgId = asker.OrgId, RoomId = Guid.NewGuid(), RequestedBy = asker.Id, RequestedAt = requestedAt ?? RequestedPastTheBudget,
        CompletedAt = completedAt, ResentAt = resentAt,
    };

    /// <summary>
    /// The chat delete's asked-again branch decides before it touches the session, the reader or the lock (all null here: reaching one
    /// would throw; what it writes is returned, for Wolverine to execute). Past the retry budget, it answers 202 with the record as it
    /// stands to the person who asked and to an admin of its org, and 404 to anyone else, and sends the erase again, with when, only
    /// to them, and only while it is unfinished.
    /// </summary>
    [Theory]
    [InlineData("the asker", false, 202, true)]
    [InlineData("the asker", true, 202, false)]
    [InlineData("an admin of the org", false, 202, true)]
    [InlineData("an admin of the org", true, 202, false)]
    [InlineData("another member of the org", false, 404, false)]
    [InlineData("another member of the org", true, 404, false)]
    [InlineData("an admin of another org", false, 404, false)]
    [InlineData("an admin of another org", true, 404, false)]
    public async Task a_delete_asked_again_answers_only_who_may_hear(string who, bool finished, int status, bool sendsTheEraseAgain)
    {
        var owner = Owner();
        var asker = MemberOf(owner);
        var asked = Deletion(asker, finished ? Now : null);
        var caller = who switch
        {
            "the asker" => asker,
            "an admin of the org" => Admin(owner),
            "another member of the org" => MemberOf(owner),
            _ => new Person { Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), Role = OrgRole.Admin },
        };

        var (answer, sent, resent) = await DeleteThreadEndpoint.Delete(asked.Id, new ThreadDeleteAsk(caller, asked, null), null!, null!, new FixedClock(), CancellationToken.None);

        if (status == 202)
        {
            var accepted = answer.ShouldBeOfType<Accepted<ThreadDeletionView>>();
            accepted.Value.ShouldBe(new ThreadDeletionView(asked.Id, asked.RequestedAt, asked.CompletedAt), "the record as it stands");
        }
        else answer.ShouldBeOfType<NotFound>();
        if (sendsTheEraseAgain)
        {
            sent.ShouldHaveSingleItem().ShouldBe(new DeleteThread(asked.Id));
            resent.ShouldBe(new ThreadEraseResent(asked.Id, Now), "when it was sent, in the same commit");
        }
        else
        {
            sent.ShouldBeEmpty();
            resent.ShouldBeNull();
        }
    }

    public static TheoryData<string, DateTimeOffset, DateTimeOffset?, bool> ResendTimes() => new()
    {
        { "just asked", Now.AddMinutes(-5), null, false },
        { "asked exactly the budget ago", Now - DeletionAnswer.ResendAfter, null, false },
        { "asked just past the budget ago", Now - DeletionAnswer.ResendAfter - TimeSpan.FromTicks(1), null, true },
        { "asked long ago, sent again just now", Now.AddDays(-5), Now.AddMinutes(-5), false },
        { "asked long ago, sent again exactly the budget ago", Now.AddDays(-5), Now - DeletionAnswer.ResendAfter, false },
        { "asked long ago, sent again past the budget ago", Now.AddDays(-5), Now - DeletionAnswer.ResendAfter - TimeSpan.FromMinutes(1), true },
    };

    /// <summary>
    /// The asker of an unfinished erase is sent nothing again inside the budget, which runs from the last re-send when there was
    /// one and from the first ask when there was not; past it, the erase and when it was sent. The answer is the record either way.
    /// </summary>
    [Theory]
    [MemberData(nameof(ResendTimes))]
    public async Task a_delete_asked_again_sends_the_erase_again_only_past_the_retry_budget(string when, DateTimeOffset requestedAt, DateTimeOffset? resentAt,
        bool sendsTheEraseAgain)
    {
        var asker = MemberOf(Owner());
        var asked = Deletion(asker, null, requestedAt, resentAt);

        var (answer, sent, resent) = await DeleteThreadEndpoint.Delete(asked.Id, new ThreadDeleteAsk(asker, asked, null), null!, null!, new FixedClock(), CancellationToken.None);

        answer.ShouldBeOfType<Accepted<ThreadDeletionView>>().Value.ShouldBe(new ThreadDeletionView(asked.Id, requestedAt, null), when);
        if (sendsTheEraseAgain)
        {
            sent.ShouldHaveSingleItem().ShouldBe(new DeleteThread(asked.Id), when);
            resent.ShouldBe(new ThreadEraseResent(asked.Id, Now), when);
        }
        else
        {
            sent.ShouldBeEmpty(when);
            resent.ShouldBeNull(when);
        }
        asked.ResentAt.ShouldBe(resentAt, "the record read is not changed: only the returned write is");
    }

    [Fact]
    public async Task asking_to_clear_the_workspace_of_a_chat_in_a_shared_room_is_a_400_before_the_lock_is_asked_for()
    {
        var owner = Owner();
        var room = SharedRoom(owner, owner.Id);

        // The session, the reader and the clock are never touched on the way to this refusal (the lock would be the session's).
        var (answer, sent, resent) = await DeleteThreadEndpoint.Delete(Guid.NewGuid(), new ThreadDeleteAsk(owner, null, room), null!, null!, new FixedClock(), CancellationToken.None,
            clearWorkspace: true);

        answer.ShouldBeOfType<ProblemHttpResult>().StatusCode.ShouldBe(400);
        Title(answer).ShouldBe(DeleteThreadEndpoint.WorkspaceGoesWithRoomTitle);
        sent.ShouldBeEmpty();
        resent.ShouldBeNull();
    }
}
