using Meshstead.Orgs;
using Meshstead.Tools;

namespace Meshstead.Core.Tests;

/// <summary>
/// Who may undo and redo a turn's changes to a workspace (<see cref="CheckpointAuthority"/>). Jeff is an admin, Amanda a
/// member, Gus a member; the family room holds all three, Jeff's private room only Jeff. Each test is written to fail when
/// its rule is loosened.
/// </summary>
public class CheckpointAuthorityTests
{
    private static readonly PersonId Jeff = new(Guid.NewGuid());
    private static readonly PersonId Amanda = new(Guid.NewGuid());
    private static readonly PersonId Gus = new(Guid.NewGuid());
    private static readonly RoomId Family = new(Guid.NewGuid());
    private static readonly RoomId Study = new(Guid.NewGuid());
    private static readonly RoomId JeffsRoom = new(Guid.NewGuid());
    private static readonly RoomId AmandasRoom = new(Guid.NewGuid());
    private static readonly DateTimeOffset T0 = new(2026, 11, 12, 9, 0, 0, TimeSpan.Zero);

    private static OrgSnapshot Org(Dictionary<RoomId, PersonId[]>? rooms = null) => new(
        new OrgId(Guid.NewGuid()),
        new Dictionary<PersonId, OrgRole> { [Jeff] = OrgRole.Admin, [Amanda] = OrgRole.Member, [Gus] = OrgRole.Member },
        (rooms ?? new Dictionary<RoomId, PersonId[]>
        {
            [Family] = [Jeff, Amanda, Gus],
            [Study] = [Jeff, Amanda],
            [JeffsRoom] = [Jeff],
            [AmandasRoom] = [Amanda],
        }).ToDictionary(r => r.Key, r => (IReadOnlySet<PersonId>)r.Value.ToHashSet()),
        []);

    private static WorkspaceCheckpoint RoomTurn(PersonId speaker, int minute = 0, RoomId? room = null, Guid? thread = null)
    {
        var r = room ?? Family;
        var turn = Guid.NewGuid();
        return new WorkspaceCheckpoint
        {
            Id = turn.ToString("N"), Workspace = "r-" + r.Value.ToString("N"), Scope = Scope.Room(r).ToString(),
            RoomId = r.Value, ThreadId = thread ?? Guid.NewGuid(), TurnId = turn, Speaker = speaker.Value, Agent = "jules",
            CreatedAt = T0.AddMinutes(minute), UndoPoint = UndoPoint.Ready,
        };
    }

    private static WorkspaceCheckpoint PersonTurn(PersonId person, RoomId room, int minute = 0)
    {
        var turn = Guid.NewGuid();
        return new WorkspaceCheckpoint
        {
            Id = turn.ToString("N"), Workspace = "p-" + person.Value.ToString("N"), Scope = Scope.Person(person).ToString(),
            RoomId = room.Value, ThreadId = Guid.NewGuid(), TurnId = turn, Speaker = person.Value, Agent = "jules",
            CreatedAt = T0.AddMinutes(minute), UndoPoint = UndoPoint.Ready,
        };
    }

    private static WorkspaceCheckpoint Undone(WorkspaceCheckpoint c, PersonId by)
    {
        c.UndoneAt = T0.AddHours(1);
        c.UndoneBy = by.Value;
        return c;
    }

    private static WorkspaceCheckpoint Point(WorkspaceCheckpoint c, UndoPoint point)
    {
        c.UndoPoint = point;
        return c;
    }

    [Fact]
    public void only_its_person_undoes_a_private_workspace()
    {
        var mine = PersonTurn(Jeff, JeffsRoom);
        CheckpointAuthority.CanUndo(Jeff, mine, [], Org()).Allowed.ShouldBeTrue();

        // An admin cannot undo someone else's own workspace, even from a room both are in.
        var hers = PersonTurn(Amanda, Study);
        var refused = CheckpointAuthority.CanUndo(Jeff, hers, [], Org());
        refused.Allowed.ShouldBeFalse();
        refused.InTheWay.ShouldBeEmpty();
        CheckpointAuthority.CanUndo(Amanda, hers, [], Org()).Allowed.ShouldBeTrue();
    }

    [Fact]
    public void the_asker_or_an_admin_in_the_room_undoes_a_room_workspace()
    {
        var amandas = RoomTurn(Amanda);
        CheckpointAuthority.CanUndo(Amanda, amandas, [], Org()).Allowed.ShouldBeTrue();
        CheckpointAuthority.CanUndo(Jeff, amandas, [], Org()).Allowed.ShouldBeTrue();
    }

    [Fact]
    public void a_member_who_did_not_ask_cannot()
    {
        var jeffs = RoomTurn(Jeff);
        var right = CheckpointAuthority.CanUndo(Amanda, jeffs, [], Org());
        right.Allowed.ShouldBeFalse();
        right.InTheWay.ShouldBeEmpty();
    }

    [Fact]
    public void someone_no_longer_in_the_room_cannot()
    {
        var withoutAmanda = Org(new() { [Family] = [Jeff, Gus], [JeffsRoom] = [Jeff], [AmandasRoom] = [Amanda] });
        var withoutJeff = Org(new() { [Family] = [Amanda, Gus], [JeffsRoom] = [Jeff], [AmandasRoom] = [Amanda] });
        CheckpointAuthority.CanUndo(Amanda, RoomTurn(Amanda), [], withoutAmanda).Allowed.ShouldBeFalse();
        // An admin's role does not reach into a room they are not in.
        CheckpointAuthority.CanUndo(Jeff, RoomTurn(Amanda), [], withoutJeff).Allowed.ShouldBeFalse();
        // Nor does a person's own workspace answer to them from a room they have left.
        CheckpointAuthority.CanUndo(Jeff, PersonTurn(Jeff, Study), [], Org(new() { [Study] = [Amanda], [JeffsRoom] = [Jeff] }))
            .Allowed.ShouldBeFalse();
        // Control: in the room, both may.
        CheckpointAuthority.CanUndo(Amanda, RoomTurn(Amanda), [], Org()).Allowed.ShouldBeTrue();
        CheckpointAuthority.CanUndo(Jeff, PersonTurn(Jeff, Study), [], Org()).Allowed.ShouldBeTrue();
    }

    [Fact]
    public void someone_not_in_the_org_cannot_undo()
    {
        // Gus asked for the turn and is still listed in the room, but is not in the org now (removed, or with a stored role this
        // build does not know): not their own turn's change, and not a redo of what they undid.
        var org = Org();
        var gone = org with { People = org.People.Where(p => p.Key != Gus).ToDictionary() };
        CheckpointAuthority.CanUndo(Gus, RoomTurn(Gus), [], gone).Allowed.ShouldBeFalse();
        CheckpointAuthority.CanRedo(Gus, Undone(RoomTurn(Gus), Gus), gone).ShouldBeFalse();

        // Control: in the org, the turn's asker may undo it and redo what they undid.
        CheckpointAuthority.CanUndo(Gus, RoomTurn(Gus), [], org).Allowed.ShouldBeTrue();
        CheckpointAuthority.CanRedo(Gus, Undone(RoomTurn(Gus), Gus), org).ShouldBeTrue();
    }

    [Fact]
    public void a_member_cannot_undo_past_someone_elses_later_turn()
    {
        var mine = RoomTurn(Amanda, 0);
        var jeffsLater = RoomTurn(Jeff, 5);

        var right = CheckpointAuthority.CanUndo(Amanda, mine, [jeffsLater], Org());

        right.Allowed.ShouldBeFalse();
        right.InTheWay.ShouldBe([Jeff.Value]);
    }

    [Fact]
    public void an_admin_in_the_room_can()
    {
        var amandas = RoomTurn(Amanda, 0);
        var amandasLater = RoomTurn(Amanda, 5);

        var right = CheckpointAuthority.CanUndo(Jeff, amandas, [amandasLater], Org());

        right.Allowed.ShouldBeTrue();
        right.InTheWay.ShouldBeEmpty();
    }

    [Fact]
    public void a_member_can_undo_past_their_own_later_turns()
    {
        var mine = RoomTurn(Amanda, 0);
        CheckpointAuthority.CanUndo(Amanda, mine, [RoomTurn(Amanda, 5), RoomTurn(Amanda, 9)], Org()).Allowed.ShouldBeTrue();
    }

    [Fact]
    public void later_turns_in_another_thread_of_the_room_count()
    {
        var thread = Guid.NewGuid();
        var mine = RoomTurn(Amanda, 0, thread: thread);
        var elsewhere = RoomTurn(Jeff, 5, thread: Guid.NewGuid());

        var right = CheckpointAuthority.CanUndo(Amanda, mine, [elsewhere], Org());

        right.Allowed.ShouldBeFalse();
        right.InTheWay.ShouldBe([Jeff.Value]);
    }

    [Fact]
    public void a_later_turn_with_no_undo_point_is_still_in_the_way()
    {
        var mine = RoomTurn(Amanda, 0);
        var failed = Point(RoomTurn(Jeff, 5), UndoPoint.None);
        var pending = Point(RoomTurn(Jeff, 6), UndoPoint.Pending);

        CheckpointAuthority.CanUndo(Amanda, mine, [failed], Org()).InTheWay.ShouldBe([Jeff.Value]);
        CheckpointAuthority.CanUndo(Amanda, mine, [pending], Org()).InTheWay.ShouldBe([Jeff.Value]);
    }

    [Fact]
    public void each_person_in_the_way_is_named_once()
    {
        var mine = RoomTurn(Amanda, 0);
        var right = CheckpointAuthority.CanUndo(Amanda, mine, [RoomTurn(Jeff, 1), RoomTurn(Amanda, 2), RoomTurn(Jeff, 3)], Org());
        right.InTheWay.ShouldBe([Jeff.Value]);
    }

    [Fact]
    public void only_its_person_redoes_a_private_workspace()
    {
        var mine = Undone(PersonTurn(Jeff, Study), Jeff);
        CheckpointAuthority.CanRedo(Jeff, mine, Org()).ShouldBeTrue();

        // An admin cannot redo in someone else's own workspace.
        var hers = Undone(PersonTurn(Amanda, Study), Amanda);
        CheckpointAuthority.CanRedo(Jeff, hers, Org()).ShouldBeFalse();
        CheckpointAuthority.CanRedo(Amanda, hers, Org()).ShouldBeTrue();
    }

    [Fact]
    public void in_a_room_the_person_who_undid_or_an_admin_in_the_room_redoes()
    {
        var undoneByAmanda = Undone(RoomTurn(Amanda), Amanda);
        var undoneByJeff = Undone(RoomTurn(Amanda), Jeff);

        CheckpointAuthority.CanRedo(Amanda, undoneByAmanda, Org()).ShouldBeTrue();
        CheckpointAuthority.CanRedo(Jeff, undoneByAmanda, Org()).ShouldBeTrue();
        // Amanda asked for the turn, but Jeff undid it: the redo is his (or another admin's).
        CheckpointAuthority.CanRedo(Amanda, undoneByJeff, Org()).ShouldBeFalse();
        // The admin must be in the room.
        CheckpointAuthority.CanRedo(Jeff, undoneByAmanda, Org(new() { [Family] = [Amanda] })).ShouldBeFalse();
    }

    [Fact]
    public void an_unreadable_scope_is_undone_by_nobody()
    {
        foreach (var scope in new[] { "", "room:", "room:not-a-guid", "nonsense", $"agent:jules", $"org:{Guid.NewGuid()}" })
        {
            var turn = RoomTurn(Jeff);
            turn.Scope = scope;
            CheckpointAuthority.CanUndo(Jeff, turn, [], Org()).Allowed.ShouldBeFalse(scope);
            CheckpointAuthority.CanRedo(Jeff, Undone(turn, Jeff), Org()).ShouldBeFalse(scope);
            CheckpointAuthority.CanSee(Jeff, turn, Org()).ShouldBeFalse(scope);
        }
    }

    [Fact]
    public void a_private_checkpoint_is_seen_only_by_its_person()
    {
        var hers = PersonTurn(Amanda, Study);
        CheckpointAuthority.CanSee(Amanda, hers, Org()).ShouldBeTrue();
        CheckpointAuthority.CanSee(Jeff, hers, Org()).ShouldBeFalse();

        var room = RoomTurn(Amanda, room: Study);
        CheckpointAuthority.CanSee(Jeff, room, Org()).ShouldBeTrue();
        CheckpointAuthority.CanSee(Gus, room, Org()).ShouldBeFalse("a member who is not in the room");
    }
}
