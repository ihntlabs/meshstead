using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Web.Admin;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Meshstead.Web.Setup;
using Wolverine;
using Wolverine.Http;
using static Meshstead.Web.Tests.Rooms.DecisionTestData;

namespace Meshstead.Web.Tests.Rooms;

/// <summary>
/// The decisions of a room endpoint, called as plain functions: no host and no database. What Wolverine does with them (the
/// order, the stop, the commit) is pinned through the host in <c>RoomManageTests</c> and <c>WireSurfaceTests</c>.
/// </summary>
public class RoomEndpointDecisionTests
{
    [Fact]
    public void the_name_cap_is_the_one_the_prompt_roster_cuts_at()
    {
        // The 400 titles say "100 characters"; Core's constant is what the roster is cut at.
        Names.MaxLength.ShouldBe(AgentDefinition.MaxNameLength);
        Names.MaxLength.ShouldBe(100);
    }

    public static TheoryData<string> TooLong() => [new string('n', Names.MaxLength + 1)];

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [MemberData(nameof(TooLong))]
    public void a_blank_or_long_name_is_a_400(string name)
    {
        var problem = RenameRoomEndpoint.Validate(new RenameRoom(name));

        problem.ShouldNotBeSameAs(WolverineContinue.NoProblems);
        problem.Status.ShouldBe(400);
        problem.Title.ShouldBe(RenameRoomEndpoint.NameTitle);
    }

    public static TheoryData<string> GoodNames() =>
        ["Family", new string('n', Names.MaxLength), "  " + new string('n', Names.MaxLength) + "  "];

    /// <summary>Includes a name of exactly the longest length, and one that is only that long once trimmed.</summary>
    [Theory]
    [MemberData(nameof(GoodNames))]
    public void a_good_name_continues(string name) =>
        RenameRoomEndpoint.Validate(new RenameRoom(name)).ShouldBeSameAs(WolverineContinue.NoProblems);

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
        var admin = AdminOf(owner);
        var room = SharedRoom(owner, member);
        room.Agents = ["jules"];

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
        var told = messages[1].ShouldBeOfType<LifecycleNotice>();
        (told.Event, told.RoomId, told.ThreadId).ShouldBe(("roomChanged", room.Id, null));
        told.People.ShouldBe(HubRoomNotifier.Audience(room, room.People));
        told.People.ShouldBe([member, owner.Id], ignoreOrder: true);
        messages[2].ShouldBe(new StopWorkspace(WorkspaceKey.ForRoom(room.Id)));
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
        var admin = AdminOf(owner);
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
        var admin = AdminOf(owner);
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
        var unknown = Guid.NewGuid();
        var outsider = Guid.NewGuid();
        var room = SharedRoom(owner, owner.Id, member, unknown);

        void Refused(Guid person, TransferTarget target) =>
            TransferRoomEndpoint.Validate(new TransferRoom(person), room, target)
                .ShouldSatisfyAllConditions(p => p.ShouldNotBeSameAs(WolverineContinue.NoProblems), p => p.Status.ShouldBe(400),
                    p => p.Title.ShouldBe(TransferRoomEndpoint.CannotOwnTitle));

        Refused(unknown, Roles((unknown, (OrgRole)2)));          // in the room, but stored with a role this build does not know
        Refused(outsider, Roles((outsider, OrgRole.Member)));    // an owner-grade role, but not in the room
        Refused(member, Roles());                                // in the room, but no role was found (missing, or in another org)

        // Control: in the room and known to the org.
        TransferRoomEndpoint.Validate(new TransferRoom(member), room, Roles((member, OrgRole.Member))).ShouldBeSameAs(WolverineContinue.NoProblems);
        TransferRoomEndpoint.Validate(new TransferRoom(member), room, Roles((member, OrgRole.Admin))).ShouldBeSameAs(WolverineContinue.NoProblems);
    }

    [Fact]
    public void the_agents_are_stored_distinct()
    {
        var owner = Owner();
        var member = Guid.NewGuid();
        var admin = AdminOf(owner);
        var room = SharedRoom(owner, member);
        room.Agents = ["old"];

        var emptyContainers = new RoomAgentContainers(new HashSet<string>(StringComparer.Ordinal));
        var (change, notice, stops) = SetRoomAgentsEndpoint.Put(new RoomAgents { "b", "a", "b", "a" }, room, emptyContainers, admin, new FixedClock());
        stops.ShouldBeEmpty();
        room.FormerAgents.ShouldBe(["old"]);

        room.Agents.ShouldBe(["b", "a"]);
        change.Room.ShouldBeSameAs(room);
        var audit = change.Audits.ShouldHaveSingleItem();
        (audit.Kind, audit.Actor, audit.Subject, audit.At).ShouldBe((RoomEventKind.AgentsChanged, admin.Id, null, Now));
        change.Notices.ShouldBeEmpty();
        notice.Event.ShouldBe("roomChanged");
        notice.People.ShouldBe(HubRoomNotifier.Audience(room, room.People));
        notice.People.ShouldBe([member, owner.Id], ignoreOrder: true);
    }

    /// <summary>
    /// Removing an agent from a shared room records it in <see cref="Room.FormerAgents"/> (re-adding it moves it back out),
    /// and stops the room's shared workspace only when the room becomes empty or when removing an agent drops its effective
    /// <c>MachineContainers</c> flag from true to false.
    /// </summary>
    [Fact]
    public void removing_agents_stops_shared_room_only_when_empty_or_containers_drop()
    {
        var owner = Owner();
        var admin = AdminOf(owner);
        (Room Room, OutgoingMessages Stops) Run(string[] before, string[] former, string[] withContainers, params string[] after)
        {
            var room = SharedRoom(owner);
            room.Agents = [.. before];
            room.FormerAgents = [.. former];
            var containers = new RoomAgentContainers(new HashSet<string>(withContainers, StringComparer.Ordinal));
            var (_, _, stops) = SetRoomAgentsEndpoint.Put([.. after], room, containers, admin, new FixedClock());
            return (room, stops);
        }

        var (dropped, dropStops) = Run(["jules", "sage"], [], [], "sage");
        dropStops.ShouldBeEmpty();
        dropped.FormerAgents.ShouldBe(["jules"]);

        var (droppedContainer, dropContainerStops) = Run(["boxy", "sage"], [], ["boxy"], "sage");
        dropContainerStops.ShouldBe(new List<object> { new StopWorkspace(WorkspaceKey.ForRoom(droppedContainer.Id)) });
        droppedContainer.FormerAgents.ShouldBe(["boxy"]);

        var (_, keptContainerStops) = Run(["boxy1", "boxy2"], [], ["boxy1", "boxy2"], "boxy2");
        keptContainerStops.ShouldBeEmpty("another agent with containers remains");

        var (emptied, emptyStops) = Run(["jules", "sage"], [], [], []);
        emptyStops.ShouldBe(new List<object> { new StopWorkspace(WorkspaceKey.ForRoom(emptied.Id)) });
        emptied.FormerAgents.ShouldBe(["jules", "sage"]);

        var (readded, readdStops) = Run(["sage"], ["jules"], [], "sage", "jules");
        readdStops.ShouldBeEmpty();
        readded.FormerAgents.ShouldBeEmpty();

        Run(["jules"], [], [], "jules", "sage").Stops.ShouldBeEmpty("adding an agent stops nothing");
        Run(["jules"], [], [], "jules").Stops.ShouldBeEmpty("unchanged stops nothing");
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
        // Stored with a role this build does not know (2, the removed role): not in the org, so never an owner.
        var unknown = Someone((OrgRole)2, owner.OrgId);
        var caller = Someone(OrgRole.Admin, owner.OrgId, Now.AddDays(-1));
        var fallback = Someone(OrgRole.Admin, owner.OrgId, Now.AddDays(-30)); // the earlier admin: neither the caller nor the owner
        var room = SharedRoom(owner, owner.Id, unknown.Id);
        room.JoinedAt = new() { [owner.Id] = Now.AddDays(-9), [unknown.Id] = Now.AddDays(-8) };

        // Only that person is left: they never take a room over, so it falls to the earliest admin, who does not join it.
        var (change, messages) = SetRoomPeopleEndpoint.Put([unknown.Id], room, caller, Everyone(owner, unknown, caller, fallback), new FixedClock());

        room.Owner.ShouldBe(fallback.Id);
        room.People.ShouldBe([unknown.Id]);
        room.JoinedAt.Keys.ShouldBe([unknown.Id]);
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
        told.People.ShouldBe([owner.Id, unknown.Id, fallback.Id], ignoreOrder: true); // the owner who went, the person who stays, the new owner
    }

    [Fact]
    public void removing_the_owner_hands_on_to_the_longest_standing_member()
    {
        var owner = Owner();
        var later = Someone(OrgRole.Member, owner.OrgId);
        var earlier = Someone(OrgRole.Member, owner.OrgId);
        var caller = Someone(OrgRole.Admin, owner.OrgId, Now.AddDays(-1));
        var room = SharedRoom(owner, owner.Id, later.Id, earlier.Id);
        room.JoinedAt = new() { [owner.Id] = Now.AddDays(-9), [later.Id] = Now.AddDays(-2), [earlier.Id] = Now.AddDays(-4) };

        var (change, _) = SetRoomPeopleEndpoint.Put([later.Id, earlier.Id], room, caller,
            Everyone(owner, later, earlier, caller), new FixedClock());

        room.Owner.ShouldBe(earlier.Id);
        change.Audits.First().Subject.ShouldBe(earlier.Id);
        change.Audits.First().Actor.ShouldBe(caller.Id);
    }

    [Fact]
    public void an_admin_adding_themselves_is_announced()
    {
        var owner = Owner();
        var member = Guid.NewGuid();
        var admin = AdminOf(owner);
        var other = AdminOf(owner);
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

    [Fact]
    public void someone_outside_the_org_in_the_list_is_a_400()
    {
        var owner = Owner();
        var member = Guid.NewGuid();
        var room = SharedRoom(owner, owner.Id, member);

        var refused = SetRoomPeopleEndpoint.Validate([owner.Id, member, Guid.NewGuid()], room, owner, IdsOnly(owner.Id, member));

        (refused.Status, refused.Title).ShouldBe((400, "Every person must be in this organization."));
        // Control: everyone known.
        SetRoomPeopleEndpoint.Validate([owner.Id, member], room, owner, IdsOnly(owner.Id, member)).ShouldBeSameAs(WolverineContinue.NoProblems);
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

        (refused.Status, refused.Title).ShouldBe((409, RoomAccess.ArchivedTitle));
        SetRoomPeopleEndpoint.Validate([owner.Id], room, owner, org).ShouldBeSameAs(WolverineContinue.NoProblems, "control: removing from an archived room");
    }

    [Fact]
    public void the_owner_cannot_leave_themselves_out_but_an_owner_outside_the_room_can()
    {
        var owner = Owner();
        var member = Guid.NewGuid();
        var room = SharedRoom(owner, owner.Id, member);
        var org = IdsOnly(owner.Id, member);

        var refused = SetRoomPeopleEndpoint.Validate([member], room, owner, org);

        (refused.Status, refused.Title).ShouldBe((409, SetRoomPeopleEndpoint.HandOnFirstTitle));
        SetRoomPeopleEndpoint.Validate([owner.Id, member], room, owner, org).ShouldBeSameAs(WolverineContinue.NoProblems, "control: staying in");

        // An owner who is an admin outside the room has not left by leaving themselves out of the list.
        var outside = AdminOf(owner);
        room.Owner = outside.Id;
        SetRoomPeopleEndpoint.Validate([member], room, outside, org).ShouldBeSameAs(WolverineContinue.NoProblems);
    }

    [Fact]
    public void a_people_change_with_two_faults_answers_the_400_first()
    {
        var owner = Owner();
        var member = Guid.NewGuid();
        var room = SharedRoom(owner, owner.Id, member);
        var stranger = Guid.NewGuid();

        // Someone outside the org AND the owner leaving themselves out: the 400, not the hand-on 409.
        SetRoomPeopleEndpoint.Validate([member, stranger], room, owner, IdsOnly(owner.Id, member)).Title.ShouldBe("Every person must be in this organization.");

        // Someone outside the org AND an addition to an archived room: the 400, not the archived 409.
        room.ArchivedAt = Now.AddDays(-1);
        SetRoomPeopleEndpoint.Validate([owner.Id, member, stranger], room, owner, IdsOnly(owner.Id, member)).Title.ShouldBe("Every person must be in this organization.");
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
        SetRoomPeopleEndpoint.Validate([member, newcomer], room, owner, org).Title.ShouldBe(RoomAccess.ArchivedTitle);
        // Control: on a live room the same list is the hand-on 409.
        room.ArchivedAt = null;
        SetRoomPeopleEndpoint.Validate([member, newcomer], room, owner, org).Title.ShouldBe(SetRoomPeopleEndpoint.HandOnFirstTitle);
    }

    [Fact]
    public void leaving_notes_the_leaver_and_tells_who_was_there()
    {
        var owner = Owner();
        var staying = Guid.NewGuid();
        var leaver = AdminOf(owner); // an org admin who is in the room but does not own it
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
        var notFound = LeaveRoomEndpoint.Validate(privateRoom, owner);
        notFound.Status.ShouldBe(404, "a private room is not left, even by its only person");
        notFound.Title.ShouldBeNull("the fixed RFC body (the writer fills in the default): nothing about the room");

        var alone = SharedRoom(owner, owner.Id);
        var last = LeaveRoomEndpoint.Validate(alone, owner);
        last.Status.ShouldBe(409);
        last.Title.ShouldBe(LeaveRoomEndpoint.LastPersonTitle);

        var shared = SharedRoom(owner, owner.Id, member.Id);
        var handOn = LeaveRoomEndpoint.Validate(shared, owner);
        handOn.Status.ShouldBe(409);
        handOn.Title.ShouldBe(SetRoomPeopleEndpoint.HandOnFirstTitle);

        LeaveRoomEndpoint.Validate(shared, member).ShouldBeSameAs(WolverineContinue.NoProblems, "control: a member who is neither");
    }

    private static CreateSharedRoom Create(string name = "Room", List<Guid>? people = null, List<string>? agents = null) => new(name, people, agents);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [MemberData(nameof(TooLong))]
    public async Task a_blank_or_long_room_name_is_a_400_before_anything_is_read(string name)
    {
        var caller = Someone(OrgRole.Member, Guid.NewGuid());

        var refused = await CreateSharedRoomEndpoint.ValidateAsync(Create(name, [Guid.NewGuid()]), caller, null!, CancellationToken.None);

        (refused.Status, refused.Title).ShouldBe((400, CreateSharedRoomEndpoint.NameTitle));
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

        response.ShouldBe(new SharedRoomCreated(room.Id));
        response.Url.ShouldBe($"/api/rooms/{room.Id}", "the location Wolverine writes as the Location header");
    }
}
