namespace Meshstead.Tools;

/// <summary>
/// Whether a turn's checkpoint can be restored. Pending: the record was written before the sandbox call, and what became
/// of the checkpoint is not known (the call failed, or its answer could not be recorded); it is treated like None.
/// Ready: the sandbox holds it. None: it could not be made before the turn's first change, so there is nothing to undo
/// to. Stored as numbers: new members go at the end.
/// </summary>
public enum UndoPoint { Pending, Ready, None }

/// <summary>
/// Whether the turn's commands changed the workspace's files, as measured: the fingerprint when its undo point was made
/// (<see cref="WorkspaceCheckpoint.Fingerprint"/>) against the one when the turn ended. Unmeasured: not (yet) known, so
/// the turn ran commands and may have changed files; a record from before fingerprints is this too. Changed: they differ.
/// Unchanged: the same, so the turn left the files as they were; it is shown to nobody and stands in no one's way.
/// Stored as numbers: new members go at the end.
/// </summary>
public enum FileChanges { Unmeasured, Changed, Unchanged }

/// <summary>
/// One turn's changes to one workspace (a turn only ever changes its own, <see cref="Workspaces.For"/>). There is one
/// record per turn that tried to change a workspace, whether or not it got an undo point, written before its first change
/// reaches the sandbox. Read and written only by <see cref="CheckpointStore"/>. It belongs to its workspace's scope.
/// </summary>
public sealed class WorkspaceCheckpoint
{
    /// <summary>The checkpoint's id in the sandbox, <c>CheckpointId.ForTurn</c> of the turn.</summary>
    public string Id { get; set; } = "";
    public Guid OrgId { get; set; }
    /// <summary>The workspace's key (<see cref="Workspace.Key"/>).</summary>
    public string Workspace { get; set; } = "";
    /// <summary>The workspace's scope, as text: who it belongs to.</summary>
    public string Scope { get; set; } = "";
    public Guid ThreadId { get; set; }
    public Guid RoomId { get; set; }
    public Guid TurnId { get; set; }
    /// <summary>The person whose message the turn answered: who asked for the change.</summary>
    public Guid Speaker { get; set; }
    public string Agent { get; set; } = "";
    /// <summary>When the turn first tried to change the workspace: what its undo point is from.</summary>
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>
    /// When the turn last tried to change the workspace. A turn that began before another and goes on changing files is in
    /// the way of undoing that other one, and a change since an undo stops its redo, however early its turn began.
    /// </summary>
    public DateTimeOffset LastChangedAt { get; set; }
    public UndoPoint UndoPoint { get; set; }
    /// <summary>
    /// The workspace's fingerprint as the turn's undo point was made, from the call that made it; null when there was none
    /// (no undo point made by the turn's first change, a sandbox from before fingerprints, or it could not be taken).
    /// </summary>
    public string? Fingerprint { get; set; }
    /// <summary>What the turn did to the files, as far as was measured (<see cref="FileChanges"/>).</summary>
    public FileChanges Changes { get; set; }
    /// <summary>
    /// The turn's files as a diff of the manifest before its first change against the one after its last
    /// (<see cref="ManifestDiff.Between"/>): null until a complete diff is stored (a fingerprint-era record, or one whose
    /// manifests could not be taken, never has one). The card's names and counts come from here.
    /// </summary>
    public TurnChanges? TurnChanges { get; set; }
    /// <summary>
    /// The ids of the turn's changing calls under way: added before a call reaches the sandbox, removed when it is done with
    /// it, whatever came of it. The files are not measured while any is there. One that never ends (the process stopped
    /// mid-call) leaves the turn unmeasured, which is what it was before measuring existed.
    /// </summary>
    public List<string> Running { get; set; } = [];
    /// <summary>
    /// When the turn's end was seen (<see cref="CheckpointStore.SettleAsync"/>). From then on the turn may start no changing
    /// call, and the last of its calls still under way, when it ends, asks for the files to be measured again.
    /// </summary>
    public DateTimeOffset? EndedAt { get; set; }
    public DateTimeOffset? UndoneAt { get; set; }
    public Guid? UndoneBy { get; set; }
    /// <summary>The id of the checkpoint whose undo took this one with it; null when this one was undone itself.</summary>
    public string? UndoneWith { get; set; }
    /// <summary>
    /// Set just before an undo of this checkpoint asks the sandbox to restore, cleared when what came of it is recorded.
    /// Still set when a new undo begins: an earlier one may have left the files half restored without that being
    /// recorded, and the sandbox's "before undo" copy is then the way back, which the new undo must keep.
    /// </summary>
    public DateTimeOffset? UndoStartedAt { get; set; }
    /// <summary>
    /// Set when a redo of this checkpoint was given up on (the sandbox may still have finished it, and then dropped the
    /// copy it used); cleared once a redo's outcome is known. Only with it set does a redo that finds the copy gone count
    /// as done.
    /// </summary>
    public DateTimeOffset? RedoTimedOutAt { get; set; }
    /// <summary>
    /// Set when a redo found the "before undo" copy gone with no redo given up on before it (pruned, or removed by hand):
    /// the way back from this undo is lost, and Redo is not offered again.
    /// </summary>
    public DateTimeOffset? WayBackLostAt { get; set; }
}
