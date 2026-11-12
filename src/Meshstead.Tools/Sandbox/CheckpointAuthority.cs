using Meshstead.Circles;

namespace Meshstead.Tools;

/// <summary>Whether a person may undo a checkpoint, and when it is someone else's later changes that stop them, whose.</summary>
public sealed record UndoRight(bool Allowed, IReadOnlyList<Guid> InTheWay)
{
    public static readonly UndoRight Yes = new(true, []);
    public static readonly UndoRight No = new(false, []);
}

/// <summary>
/// Who may see, undo and redo a turn's changes to a workspace: the one place it is decided. Authority follows the
/// workspace (§3a), as approvals do. A person's own workspace answers only to that person; a room's to the turn's asker
/// or an admin, and in both cases only while they are in the room the turn was in. Guests can't use a workspace, so they
/// can't put one back either. Every answer is judged against the circle as it is now, and fails closed: a scope that can't
/// be read, or is neither a person's nor a room's, is undone by nobody.
/// </summary>
public static class CheckpointAuthority
{
    /// <summary>
    /// Whether <paramref name="viewer"/> may see that the checkpoint exists: a member or admin who may see its workspace's
    /// scope (<see cref="VisibilityPolicy"/>). A person's workspace is seen only by that person.
    /// </summary>
    public static bool CanSee(PersonId viewer, WorkspaceCheckpoint checkpoint, CircleSnapshot circle) =>
        MayUseWorkspaces(viewer, circle, out _)
        && WorkspaceScope(checkpoint) is { } scope
        && VisibilityPolicy.CanSee(viewer, Visibility.Of(scope), circle);

    /// <summary>
    /// Whether <paramref name="viewer"/> may undo <paramref name="checkpoint"/>, which would also undo
    /// <paramref name="later"/> (every record of the workspace made after it and not undone, whatever its undo point).
    /// In a room's workspace, when any of those was asked for by someone else, only an admin in the room may: anyone else
    /// is refused with those people in <see cref="UndoRight.InTheWay"/>, each once, in the order of their first change.
    /// </summary>
    public static UndoRight CanUndo(PersonId viewer, WorkspaceCheckpoint checkpoint, IReadOnlyList<WorkspaceCheckpoint> later,
        CircleSnapshot circle)
    {
        if (!MayUseWorkspaces(viewer, circle, out var role) || !InRoom(viewer, checkpoint.RoomId, circle)) return UndoRight.No;
        switch (WorkspaceScope(checkpoint))
        {
            case { Kind: ScopeKind.Person } own:
                return own == Scope.Person(viewer) ? UndoRight.Yes : UndoRight.No;

            case { Kind: ScopeKind.Room } room:
                var admin = role == CircleRole.Admin;
                if (!InScopeRoom(viewer, room, circle)) return UndoRight.No;
                if (checkpoint.Speaker != viewer.Value && !admin) return UndoRight.No;
                if (admin) return UndoRight.Yes;
                var others = later.OrderBy(l => l.CreatedAt).Select(l => l.Speaker).Where(p => p != viewer.Value).Distinct().ToList();
                return others.Count == 0 ? UndoRight.Yes : new UndoRight(false, others);

            default:
                return UndoRight.No;
        }
    }

    /// <summary>
    /// Whether <paramref name="viewer"/> may redo an undone checkpoint, as far as who they are goes (the store checks
    /// whether the workspace still allows it). A person's own workspace: only that person. A room's: the person who undid
    /// it, or an admin; in both cases only while they are in the room.
    /// </summary>
    public static bool CanRedo(PersonId viewer, WorkspaceCheckpoint checkpoint, CircleSnapshot circle)
    {
        if (checkpoint.UndoneAt is null) return false;
        if (!MayUseWorkspaces(viewer, circle, out var role) || !InRoom(viewer, checkpoint.RoomId, circle)) return false;
        return WorkspaceScope(checkpoint) switch
        {
            { Kind: ScopeKind.Person } own => own == Scope.Person(viewer),
            { Kind: ScopeKind.Room } room => InScopeRoom(viewer, room, circle)
                && (checkpoint.UndoneBy == viewer.Value || role == CircleRole.Admin),
            _ => false,
        };
    }

    /// <summary>
    /// Whether <paramref name="viewer"/> may be told about another turn's changes (whose, which agent, when): only when they
    /// are in the room it was in now, and so may read its thread. Otherwise it is only counted.
    /// </summary>
    public static bool CanSeeTurn(PersonId viewer, WorkspaceCheckpoint checkpoint, CircleSnapshot circle) =>
        InRoom(viewer, checkpoint.RoomId, circle);

    /// <summary>In the circle now, and not a guest.</summary>
    private static bool MayUseWorkspaces(PersonId viewer, CircleSnapshot circle, out CircleRole role) =>
        circle.People.TryGetValue(viewer, out role) && role != CircleRole.Guest;

    /// <summary>The workspace's scope when it is a person's or a room's with a readable id; otherwise null.</summary>
    private static Scope? WorkspaceScope(WorkspaceCheckpoint checkpoint) =>
        Scope.TryParse(checkpoint.Scope, out var scope)
        && scope.Kind is ScopeKind.Person or ScopeKind.Room
        && Guid.TryParse(scope.Id, out _)
            ? scope
            : null;

    private static bool InRoom(PersonId viewer, Guid room, CircleSnapshot circle) =>
        circle.RoomMembers.TryGetValue(new RoomId(room), out var members) && members.Contains(viewer);

    private static bool InScopeRoom(PersonId viewer, Scope room, CircleSnapshot circle) =>
        Guid.TryParse(room.Id, out var id) && InRoom(viewer, id, circle);
}
