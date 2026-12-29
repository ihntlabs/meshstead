using System.Collections.Concurrent;
using JasperFx;
using Marten;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools;

public enum UndoOutcome { Done, NotFound, NotAllowed, Busy, Gone, Unavailable }

/// <summary>
/// What an undo or redo came to. <see cref="Message"/> is fixed text to show: what became of the files when it is
/// <see cref="UndoOutcome.Unavailable"/>, or why a redo is refused. <see cref="InTheWay"/> names whose later changes
/// stopped an undo (<see cref="CheckpointAuthority.CanUndo"/>), for the caller to put names to.
/// </summary>
/// <see cref="Blocker"/>, when it is Busy, is the running turn's record when the caller may be told of it
/// (<see cref="CheckpointAuthority.CanSeeTurn"/>); null when every running turn is one they can't see.
public sealed record UndoAnswer(UndoOutcome Outcome, string? Message = null, IReadOnlyList<Guid>? InTheWay = null,
    WorkspaceCheckpoint? Blocker = null)
{
    public static readonly UndoAnswer Done = new(UndoOutcome.Done);
    public static readonly UndoAnswer NotFound = new(UndoOutcome.NotFound);
    public static readonly UndoAnswer Gone = new(UndoOutcome.Gone);
}

/// <summary>
/// A checkpoint as one viewer sees it. <see cref="Later"/> is everything an undo would take with it (oldest first, before
/// anyone presses anything); of those, <see cref="Shown"/> are the turns from threads the viewer can see now, and
/// <see cref="Hidden"/> counts the rest, which are described to nobody. Then whether they may undo it, and redo it now.
/// </summary>
public sealed record CheckpointInfo(WorkspaceCheckpoint Checkpoint, IReadOnlyList<WorkspaceCheckpoint> Later, IReadOnlyList<WorkspaceCheckpoint> Shown,
    int Hidden, UndoRight Undo, bool CanRedo);

/// <summary>One checkpoint in the sandbox: its workspace's key and its id there (<c>CheckpointId.ForTurn</c> of its turn).</summary>
public sealed record CheckpointFile(string Workspace, string CheckpointId);

/// <summary>A changing call of a turn whose end was already seen: it must not be made.</summary>
public sealed class TurnEndedException() : Exception("The turn has ended.");

/// <summary>Which of these turns are still going (started, or waiting for an approval): the caller's to say.</summary>
public delegate Task<IReadOnlySet<Guid>> RunningTurns(IReadOnlyCollection<Guid> turns, CancellationToken ct);

/// <summary>
/// The one place checkpoint records are read and written: the record a changing call leaves before the sandbox is
/// called (and moves on at each later change), what became of its undo point, and the undo and redo of a turn's changes.
/// Who may do what is <see cref="CheckpointAuthority"/>'s, judged against the org as it is when the workspace is held;
/// people and rooms reach it only as an <see cref="OrgSnapshot"/>. Turn records are not its to read: whether a turn is
/// still going is asked of the caller (<see cref="RunningTurns"/>), while the workspace is held.
/// <para>
/// An undo restores the workspace to before the turn's first change, so it takes every change made after that with it,
/// including the later changes of a turn that began earlier; a redo restores the state the sandbox kept just before the
/// undo. Undo, redo and the record of each change run one at a time per workspace (<see cref="CheckpointLocks"/>), and
/// nothing is restored while any turn that changed the workspace is still going. They restore first and stamp after: a
/// restore that changed nothing stamps nothing, while one that changed the files (finished, half done, or given up on
/// and perhaps still running) is stamped, so Redo is there to go back. Times in a workspace only go up, whatever the
/// clock does.
/// </para>
/// </summary>
public sealed class CheckpointStore(IDocumentStore store, ISandboxClient sandbox, IOrgSnapshotSource snapshots, CheckpointLocks locks,
    TimeProvider clock, ILogger<CheckpointStore> logger)
{
    public const int MaxListed = 10;
    public const string ChangedSince = "The files have changed since. Redoing would overwrite that.";
    public const string NotLatest = "Something else was undone after this. Redo that first.";
    public const string UndoneWithAnother = "This was undone along with an earlier change. Redo that one instead.";
    public const string UndoHalfDone = "The undo stopped partway, so the files are half put back. Use Redo to go back to how they were before the undo.";
    public const string UndoTookTooLong = "The undo is taking longer than expected and may still finish. Check the files; Redo goes back to how they were before the undo.";
    public const string RedoHalfDone = "The redo stopped partway, so the files are half put back. Use Redo again to finish it.";
    public const string WayBackLost = "The way back from this undo is no longer available.";

    /// <summary>How many times a write is tried against another writer of the same records.</summary>
    public const int WriteAttempts = 10;

    /// <summary>
    /// Records that the turn is about to change its workspace with call <paramref name="callId"/>: the first time, inserts
    /// its record, waiting for its undo point, and asks the sandbox for the manifest as the turn's files are - both in one
    /// save, so a baseline never outlives a change that was not made; every time, moves its last change on to now and counts
    /// the call as under way (<see cref="WorkspaceCheckpoint.Running"/>) until <see cref="NoteCallEndedAsync"/>. True when this
    /// call wrote the turn's first record. A turn whose end was seen may change nothing more: <see cref="TurnEndedException"/>.
    /// Any failure throws, and the change must not be made.
    /// <para>
    /// A manifest that cannot be taken (a sandbox from before the route, one that cannot be reached, one over its caps) leaves
    /// the turn without a baseline: the checkpoint alone is inserted and the change goes ahead, to be left unmeasured. The
    /// manifest is fetched while the workspace is held, before anything is written,
    /// and the two records commit together or not at all: there is no post-commit baseline save.
    /// </para>
    /// </summary>
    public async Task<bool> NoteChangeAsync(TurnContext ctx, Workspace workspace, string callId, CancellationToken ct)
    {
        var id = CheckpointId.ForTurn(ctx.Turn.Value);
        // Under the workspace's lock, so the change's time places it after every undo that finished before it.
        await using var held = await locks.EnterAsync(workspace.Key, ct);
        for (var attempt = 1; ; attempt++)
        {
            var records = await WorkspaceAsync(workspace.Key, ct);
            var now = Next(records);
            await using var session = store.LightweightSession();
            // Loaded in the session that writes it, so the write is checked against the version it read.
            var existing = records.Any(c => c.Id == id) ? await session.LoadAsync<WorkspaceCheckpoint>(id, ct) : null;
            var first = existing is null;
            if (existing is null)
            {
                var before = await FirstManifestAsync(workspace.Key, ctx.Turn.Value, ct);
                session.Insert(new WorkspaceCheckpoint
                {
                    Id = id,
                    OrgId = ctx.Org.Value,
                    Workspace = workspace.Key,
                    Scope = workspace.Scope.ToString(),
                    ThreadId = ctx.Thread.Value,
                    RoomId = ctx.Room.Value,
                    TurnId = ctx.Turn.Value,
                    Speaker = ctx.Speaker.Value,
                    Agent = ctx.Agent.Value,
                    CreatedAt = now,
                    LastChangedAt = now,
                    UndoPoint = UndoPoint.Pending,
                    Running = [callId],
                });
                if (before is not null) session.Insert(TurnBaseline.For(ctx.Turn.Value, before, now));
            }
            else
            {
                // Its files may have been measured, and someone may since have undone past it as though it changed nothing.
                if (existing.EndedAt is not null) throw new TurnEndedException();
                existing.LastChangedAt = now;
                existing.Running.Add(callId);
                session.Update(existing);
            }
            try
            {
                await session.SaveChangesAsync(ct);
                return first;
            }
            catch (Exception e) when (attempt < WriteAttempts && (IsConflict(e) || e is DocumentAlreadyExistsException))
            {
                // A call recording its undo point wrote the record between our read and our write: read it again.
            }
        }
    }

    /// <summary>
    /// The manifest a turn's first change is measured against. Null - logged - when the sandbox cannot answer or is over its
    /// caps: the change goes ahead, unmeasured by this path. Never throws for the sandbox's own failures.
    /// </summary>
    private async Task<WorkspaceManifest?> FirstManifestAsync(string workspace, Guid turn, CancellationToken ct)
    {
        WorkspaceManifest? manifest;
        try
        {
            manifest = await sandbox.ManifestAsync(workspace, ct);
        }
        catch (SandboxUnavailableException e)
        {
            logger.LogWarning("Turn {TurnId}'s before-manifest could not be taken: {Message}", turn, e.Message);
            return null;
        }
        if (manifest is { TooMany: true })
        {
            logger.LogInformation("Turn {TurnId} has no baseline: the workspace is over the manifest cap", turn);
            return null;
        }
        return manifest;
    }

    /// <summary>
    /// Records that call <paramref name="callId"/> of the turn is done with the sandbox, and what the sandbox said of the
    /// turn's checkpoint (<paramref name="state"/>; null when no answer came back, which leaves a Pending point as it is).
    /// Only a record still Pending takes an undo point. Found already made is Ready. Made by this call is Ready only when
    /// this call was the turn's first change (<paramref name="firstChange"/>): one made by a later call comes after an
    /// earlier change whose own answer never came back, and restoring it would leave that change in place. Anything else is
    /// None. True when this was the last call under way of a turn whose end was already seen: its files are to be measured now.
    /// </summary>
    public async Task<bool> NoteCallEndedAsync(
        Guid turn,
        string callId,
        CheckpointState? state,
        bool firstChange,
        CancellationToken ct,
        Func<IDocumentSession, Task<IAsyncDisposable?>>? beforeSaveWhenSettling = null)
    {
        var made = state is CheckpointState.Created or CheckpointState.CreatedWhileBusy && firstChange;
        var point = state switch
        {
            CheckpointState.Existing => UndoPoint.Ready,
            _ when made => UndoPoint.Ready,
            _ => UndoPoint.None,
        };
        for (var attempt = 1; ; attempt++)
        {
            await using var session = store.LightweightSession();
            var record = await session.LoadAsync<WorkspaceCheckpoint>(CheckpointId.ForTurn(turn), ct);
            if (record is null) return false;
            if (state is not null && record.UndoPoint == UndoPoint.Pending)
                record.UndoPoint = point;
            record.Running.Remove(callId);
            session.Update(record);
            var shouldSettle = record.Running.Count == 0 && record.EndedAt is not null && record.Changes == FileChanges.Unmeasured;
            await using var settleScope = shouldSettle && beforeSaveWhenSettling is not null
                ? await beforeSaveWhenSettling(session)
                : null;
            try
            {
                await session.SaveChangesAsync(ct);
                return shouldSettle;
            }
            catch (Exception e) when (attempt < WriteAttempts && IsConflict(e))
            {
                // Another write landed between our read and our write: read it again.
            }
        }
    }

    /// <summary>
    /// Measures, once its turn has ended, whether the turn changed the workspace's files. With a baseline (the manifest its
    /// first change was recorded with): the manifest now against it, stored as the record's <see cref="WorkspaceCheckpoint.TurnChanges"/>
    /// - the same is <see cref="FileChanges.Unchanged"/>, anything else <see cref="FileChanges.Changed"/> - and the baseline
    /// is deleted in the same save. First it records that the turn's end was seen (<see cref="WorkspaceCheckpoint.EndedAt"/>), so
    /// the turn starts no changing call after it. While any of the turn's calls is still under way (a turn closed as
    /// interrupted while its command ran) nothing is measured: the last of them asks again when it ends
    /// (<see cref="NoteCallEndedAsync"/>). Left unmeasured (the card then says only that commands ran) when there is nothing
    /// to compare with (a record from before baselines never has anything), the sandbox gives no manifest or can't be reached,
    /// or the record was undone first.
    /// <para>
    /// The workspace is not held while the sandbox measures, so no one's change waits on it. Every attempt that can write a
    /// measurement reloads the record, re-checks it, and takes a fresh after-manifest: a conflicting write discards that
    /// manifest and the next attempt asks again - an after-manifest is never reused, so a measurement never reads the files as
    /// they were before another writer's commit. The record is saved only if no other write touched it meanwhile (its version):
    /// an undo that took it with it, or a call of its turn starting or ending, makes it read again and decide afresh.
    /// </para>
    /// Returns the record when this measured it.
    /// </summary>
    public async Task<WorkspaceCheckpoint?> SettleAsync(Guid turn, CancellationToken ct)
    {
        var id = CheckpointId.ForTurn(turn);
        TurnBaseline? baseline = null;
        var baselineRead = false;
        for (var attempt = 1; ; attempt++)
        {
            await using var session = store.LightweightSession();
            var record = await session.LoadAsync<WorkspaceCheckpoint>(id, ct);
            if (record is null || record.Changes != FileChanges.Unmeasured || record.UndoneAt is not null) return null;
            var firstSeen = record.EndedAt is null;
            record.EndedAt ??= clock.GetUtcNow();
            WorkspaceCheckpoint? measured = null;
            if (record.Running.Count == 0)
            {
                // The baseline's bytes are immutable: read once, reused across a conflict's retries. The after-manifest is
                // not: each attempt that reaches this point takes a fresh one.
                if (!baselineRead)
                {
                    baseline = await session.LoadAsync<TurnBaseline>(turn, ct);
                    baselineRead = true;
                }
                if (baseline is { } before)
                {
                    var after = await ManifestForMeasureAsync(record.Workspace, turn, ct);
                    if (after is { TooMany: false } valid)
                    {
                        record.TurnChanges = ManifestDiff.Between(before.Manifest(), valid);
                        record.Changes = record.TurnChanges.Total == 0 ? FileChanges.Unchanged : FileChanges.Changed;
                        session.Delete(before);
                        measured = record;
                    }
                }
            }
            if (measured is null && !firstSeen) return null;
            session.Update(record);
            try
            {
                await session.SaveChangesAsync(ct);
                if (measured is not null) logger.LogInformation("Turn {TurnId}'s files: {Changes}", turn, record.Changes);
                return measured;
            }
            catch (Exception e) when (attempt < WriteAttempts && IsConflict(e))
            {
                // Something wrote the record meanwhile (an undo, a call of the turn): the after-manifest is no longer to be
                // trusted against the new state; read the record again and take a fresh one.
            }
        }
    }

    /// <summary>
    /// The after-manifest a settle measures against, or null when there is none this attempt can use (unreachable, over its
    /// caps): the record stays unmeasured and keeps its baseline for the sweep. Never throws for the sandbox's own failures.
    /// </summary>
    private async Task<WorkspaceManifest?> ManifestForMeasureAsync(string workspace, Guid turn, CancellationToken ct)
    {
        WorkspaceManifest? manifest;
        try
        {
            manifest = await sandbox.ManifestAsync(workspace, ct);
        }
        catch (SandboxUnavailableException e)
        {
            logger.LogWarning("Turn {TurnId}'s files could not be measured: {Message}", turn, e.Message);
            return null;
        }
        if (manifest is { TooMany: true })
        {
            logger.LogInformation("Turn {TurnId}'s files were not measured: the workspace is over the manifest cap", turn);
            return null;
        }
        return manifest;
    }

    /// <summary>A record whose turn left the files as they were: no undo is offered for it, and it is in no other's way.</summary>
    private static bool Unchanged(WorkspaceCheckpoint c) => c.Changes == FileChanges.Unchanged;

    /// <summary>
    /// Stages, in <paramref name="session"/>'s unit of work, the deletion of every checkpoint record of the thread and of
    /// every baseline those turns held, as ONE statement: a CTE delete with RETURNING reads the turn ids from the rows the
    /// delete itself removes, so a change that commits its checkpoint and baseline after this was staged but before it
    /// executed cannot leave a baseline whose record is gone. (Reads and deletes in two steps had exactly that window.)
    /// </summary>
    public void DeleteCheckpointsOfThread(IDocumentSession session, Guid threadId) =>
        DeleteCheckpointsWithBaselines(session, $"coalesce(data ->> 'ThreadId', data ->> 'threadId') = ?", threadId.ToString());

    /// <summary>As <see cref="DeleteCheckpointsOfThread"/>, for every checkpoint of one workspace (its chat, room, or the workspace itself going).</summary>
    public void DeleteCheckpointsOfWorkspace(IDocumentSession session, string workspace) =>
        DeleteCheckpointsWithBaselines(session, $"coalesce(data ->> 'Workspace', data ->> 'workspace') = ?", workspace);

    /// <summary>As <see cref="DeleteCheckpointsOfThread"/>, for every checkpoint of a room across all of its agents' workspaces.</summary>
    public void DeleteCheckpointsOfRoom(IDocumentSession session, Guid roomId) =>
        DeleteCheckpointsWithBaselines(session, $"coalesce(data ->> 'RoomId', data ->> 'roomId') = ?", roomId.ToString());

    /// <summary>As <see cref="DeleteCheckpointsOfThread"/>, for every checkpoint in a person's personal scope.</summary>
    public void DeleteCheckpointsOfScope(IDocumentSession session, string scope) =>
        DeleteCheckpointsWithBaselines(session, $"coalesce(data ->> 'Scope', data ->> 'scope') = ?", scope);

    /// <summary>Lists distinct workspace keys recorded on checkpoints in <paramref name="scope"/> within <paramref name="orgId"/> for account erasure.</summary>
    public async Task<IReadOnlyList<string>> WorkspacesOfScopeAsync(Guid orgId, string scope, CancellationToken ct)
    {
        await using var query = store.QuerySession();
        return await query.Query<WorkspaceCheckpoint>()
            .Where(c => c.OrgId == orgId && c.Scope == scope)
            .Select(c => c.Workspace)
            .Distinct()
            .ToListAsync(ct);
    }

    /// <summary>
    /// The atomic delete. Table names are Marten's defaults for these two documents (Marten makes both tables); the JSON
    /// keys are hedged across casings as the suite's other raw-SQL rows do. The baseline's id is its turn's id.
    /// </summary>
    private void DeleteCheckpointsWithBaselines(IDocumentSession session, string where, string value) =>
        session.QueueSqlCommand($"""
            WITH gone AS (
                DELETE FROM {store.Options.DatabaseSchemaName}.mt_doc_workspacecheckpoint
                WHERE {where}
                RETURNING coalesce(data ->> 'TurnId', data ->> 'turnId') AS turn_id
            )
            DELETE FROM {store.Options.DatabaseSchemaName}.mt_doc_turnbaseline WHERE id IN (SELECT turn_id::uuid FROM gone)
            """, value);

    /// <summary>The workspace and sandbox id of every checkpoint the thread's turns made, for deleting their files with the chat. Ids
    /// only; nothing here decides who may see them.
    /// </summary>
    public async Task<IReadOnlyList<CheckpointFile>> FilesOfThreadAsync(Guid threadId, CancellationToken ct)
    {
        await using var query = store.QuerySession();
        var records = await query.Query<WorkspaceCheckpoint>().Where(c => c.ThreadId == threadId).ToListAsync(ct);
        return records.Select(c => new CheckpointFile(c.Workspace, c.Id)).ToList();
    }

    /// <summary>
    /// Deletes every baseline created at or before <paramref name="now"/> - <see cref="TurnBaseline.Retention"/>: a turn whose
    /// settle never landed keeps nothing past a week. Deleting what is not there is no change, so a duplicate or early delivery
    /// (a sweep with a clock behind a baseline's creation) deletes nothing it should not.
    /// </summary>
    public async Task SweepExpiredBaselinesAsync(DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now - TurnBaseline.Retention;
        await using var session = store.LightweightSession();
        session.DeleteWhere<TurnBaseline>(b => b.CreatedAt <= cutoff);
        await session.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Recent checkpoints across <paramref name="roomIds"/> in <paramref name="orgId"/> that <paramref name="viewer"/>
    /// may see, newest last change first.
    /// </summary>
    public async Task<IReadOnlyList<WorkspaceCheckpoint>> VisibleRoomWorkspacesAsync(
        Guid orgId,
        IReadOnlyCollection<Guid> roomIds,
        PersonId viewer,
        CancellationToken ct,
        int limit = 200)
    {
        if (roomIds.Count == 0) return [];
        var roomIdArray = roomIds as Guid[] ?? roomIds.ToArray();
        await using var query = store.QuerySession();
        var recent = await query.Query<WorkspaceCheckpoint>()
            .Where(c => c.OrgId == orgId && c.RoomId.IsOneOf(roomIdArray))
            .OrderByDescending(c => c.LastChangedAt)
            .ThenByDescending(c => c.CreatedAt)
            .Take(limit)
            .ToListAsync(ct);
        if (recent.Count == 0) return [];

        var org = await snapshots.GetAsync(new OrgId(orgId), ct);
        return recent
            .Where(c => CheckpointAuthority.CanSee(viewer, c, org))
            .ToList();
    }

    /// <summary>
    /// The thread's workspaces that <paramref name="viewer"/> may see, as the latest record of each, newest last change first.
    /// Every record counts, <see cref="FileChanges.Unchanged"/> included: the panel lists a workspace its turns touched whether
    /// or not the files moved. A turn that only read or listed created no record, so it lists no workspace.
    /// </summary>
    public async Task<IReadOnlyList<WorkspaceCheckpoint>> VisibleThreadWorkspacesAsync(Guid threadId, PersonId viewer, CancellationToken ct)
    {
        await using var query = store.QuerySession();
        var inThread = await query.Query<WorkspaceCheckpoint>().Where(c => c.ThreadId == threadId).ToListAsync(ct);
        if (inThread.Count == 0) return [];

        var org = await snapshots.GetAsync(new OrgId(inThread[0].OrgId), ct);
        return inThread
            .Where(c => CheckpointAuthority.CanSee(viewer, c, org))
            .GroupBy(c => c.Workspace)
            .Select(g => g.OrderByDescending(c => c.LastChangedAt).ThenByDescending(c => c.CreatedAt).First())
            .OrderByDescending(c => c.LastChangedAt)
            .ToList();
    }

    /// <summary>
    /// The checkpoint the panel's reference names, when <paramref name="viewer"/> may see it: the reference must be a turn of
    /// this thread whose record is there, and the viewer must pass <see cref="CheckpointAuthority.CanSee"/> against the org as
    /// it is now. Null for anything else: a reference from another thread, another person's own workspace, or a scope that no
    /// longer reads, is not there.
    /// </summary>
    public async Task<WorkspaceCheckpoint?> VisibleWorkspaceAsync(Guid threadId, Guid reference, PersonId viewer, CancellationToken ct)
    {
        await using var query = store.QuerySession();
        var found = await query.LoadAsync<WorkspaceCheckpoint>(CheckpointId.ForTurn(reference), ct);
        if (found is null || found.ThreadId != threadId || found.TurnId != reference) return null;
        var org = await snapshots.GetAsync(new OrgId(found.OrgId), ct);
        return CheckpointAuthority.CanSee(viewer, found, org) ? found : null;
    }

    /// <summary>
    /// The diff of the thread's latest measured turn of the workspace (by last change): what the panel's folder listing
    /// marks "changed" from. Null when no turn of this thread's workspace was measured: nothing is marked. Authority needs no
    /// re-check here: every record of one workspace carries one scope, and the caller already passed that scope's gate.
    /// </summary>
    public async Task<TurnChanges?> LatestMeasuredChangesAsync(Guid threadId, string workspace, CancellationToken ct)
    {
        await using var query = store.QuerySession();
        var inThread = await query.Query<WorkspaceCheckpoint>().Where(c => c.ThreadId == threadId && c.Workspace == workspace).ToListAsync(ct);
        return inThread.Where(c => c.TurnChanges is not null)
            .OrderByDescending(c => c.LastChangedAt).ThenByDescending(c => c.CreatedAt).FirstOrDefault()?.TurnChanges;
    }

    /// <summary>
    /// The thread's checkpoints that <paramref name="viewer"/> may see, newest first, at most <see cref="MaxListed"/>. A
    /// turn that left the files as they were is not one of them.
    /// </summary>
    public async Task<IReadOnlyList<CheckpointInfo>> ListForThreadAsync(Guid threadId, PersonId viewer, CancellationToken ct, string? group = null)
    {
        await using var query = store.QuerySession();
        var inThread = await query.Query<WorkspaceCheckpoint>().Where(c => c.ThreadId == threadId).ToListAsync(ct);
        if (inThread.Count == 0) return [];

        var org = await snapshots.GetAsync(new OrgId(inThread[0].OrgId), ct);
        var shown = inThread
            .Where(c => !Unchanged(c) && CheckpointAuthority.CanSee(viewer, c, org))
            // One workspace's points when asked (the files panel's history list): before the cut, so another workspace's newer
            // points cannot hide this one's.
            .Where(c => group is null || WorkspaceGroup.Of(c.Workspace) == group)
            .OrderByDescending(c => c.CreatedAt)
            .Take(MaxListed)
            .ToList();
        if (shown.Count == 0) return [];

        var keys = shown.Select(c => c.Workspace).Distinct().ToArray();
        var all = (await query.Query<WorkspaceCheckpoint>().Where(c => c.Workspace.IsOneOf(keys)).ToListAsync(ct))
            .GroupBy(c => c.Workspace)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<WorkspaceCheckpoint>)g.ToList());

        return shown.Select(c =>
        {
            var workspace = all.GetValueOrDefault(c.Workspace) ?? [c];
            var later = Later(c, workspace);
            var named = later.Where(l => CheckpointAuthority.CanSeeTurn(viewer, l, org)).ToList();
            var undo = c.UndoneAt is null ? CheckpointAuthority.CanUndo(viewer, c, later, org) : UndoRight.No;
            return new CheckpointInfo(c, later, named, later.Count - named.Count, undo, RedoRefusal(viewer, c, workspace, org) is null);
        }).ToList();
    }

    /// <summary>
    /// Undoes the turn's changes, and every later change to its workspace with them. NotFound: no such checkpoint in the
    /// thread, one <paramref name="by"/> may not see, or one already undone. NotAllowed: not theirs to undo (with whose
    /// later changes are in the way, when that is why). Busy: a turn that changed the workspace is still going. Gone: it
    /// has no undo point, or the sandbox no longer keeps it. Unavailable: the restore failed; when the files were changed
    /// all the same (half done, or given up on), it is stamped like a finished one so Redo can go back.
    /// </summary>
    public async Task<UndoAnswer> UndoAsync(Guid threadId, Guid turnId, PersonId by, RunningTurns running, CancellationToken ct)
    {
        if (await FindAsync(threadId, turnId, by, ct) is not { } found) return UndoAnswer.NotFound;

        await using var held = await locks.EnterAsync(found.Workspace, ct);
        if (await HeldAsync(found, by, ct) is not var (target, workspace, org) || target.UndoneAt is not null) return UndoAnswer.NotFound;

        var later = Later(target, workspace);
        var right = CheckpointAuthority.CanUndo(by, target, later, org);
        if (!right.Allowed) return new UndoAnswer(UndoOutcome.NotAllowed, InTheWay: right.InTheWay);
        if (await BusyAsync(by, workspace, org, running, ct) is { } busy) return busy;
        if (target.UndoPoint != UndoPoint.Ready) return UndoAnswer.Gone;

        // An earlier undo whose outcome was never recorded may have left the files half restored, with the way back in
        // the sandbox's "before undo" copy: keep that copy. Unless someone has changed the files since that undo began:
        // they built on the state it left, and that is the state to keep. Otherwise any copy there is a leftover, and is
        // not trusted.
        var replaceCopy = target.UndoStartedAt is not { } interrupted || workspace.Any(c => !Unchanged(c) && LastChange(c) > interrupted);
        var started = Next(workspace);
        // A copy made afresh supersedes the interrupted one: this undo's start is what later changes are measured from.
        await StampAsync([target.Id], c => c.UndoStartedAt = replaceCopy ? started : c.UndoStartedAt ?? started);
        var restored = await RestoreAsync(target.Workspace, target.Id, replaceCopy);
        if (restored.Kind is Restore.Gone or Restore.Failed)
        {
            // Nothing was restored: no undo is outstanding.
            await StampAsync([target.Id], c => c.UndoStartedAt = null);
            return restored.Kind is Restore.Gone ? UndoAnswer.Gone : new UndoAnswer(UndoOutcome.Unavailable, restored.Message);
        }

        var now = Next(workspace);
        var stamps = later.ToDictionary(l => l.Id, _ => (string?)target.Id);
        stamps[target.Id] = null;
        await StampAsync(stamps.Keys, c =>
        {
            c.UndoneAt = now;
            c.UndoneBy = by.Value;
            c.UndoneWith = stamps[c.Id];
            c.UndoStartedAt = null;
        }, deleteBaselines: true);
        logger.LogInformation("Turn {TurnId}'s changes were undone ({Restore}), with {Later} later turns'", target.TurnId, restored.Kind, later.Count);
        return restored.Kind switch
        {
            Restore.HalfDone => new UndoAnswer(UndoOutcome.Unavailable, UndoHalfDone),
            Restore.GaveUp => new UndoAnswer(UndoOutcome.Unavailable, UndoTookTooLong),
            _ => UndoAnswer.Done,
        };
    }

    /// <summary>
    /// Puts back what the undo of the turn's changes removed, and clears the undo of everything undone with it. Allowed
    /// (<see cref="CheckpointAuthority.CanRedo"/>) only for the workspace's latest undo, and only while nothing has
    /// changed the workspace since; otherwise NotAllowed with the reason. NotFound and Busy as for <see cref="UndoAsync"/>.
    /// A redo that fails leaves the checkpoint undone, to be redone again. One given up on is recorded
    /// (<see cref="WorkspaceCheckpoint.RedoTimedOutAt"/>), and then a redo that finds the copy gone counts as done: a redo
    /// that worked dropped it. Without that, a copy gone means the way back is lost: Gone, and Redo is not offered again.
    /// </summary>
    public async Task<UndoAnswer> RedoAsync(Guid threadId, Guid turnId, PersonId by, RunningTurns running, CancellationToken ct)
    {
        if (await FindAsync(threadId, turnId, by, ct) is not { } found) return UndoAnswer.NotFound;

        await using var held = await locks.EnterAsync(found.Workspace, ct);
        if (await HeldAsync(found, by, ct) is not var (target, workspace, org) || target.UndoneAt is null) return UndoAnswer.NotFound;

        if (RedoRefusal(by, target, workspace, org) is { } refusal) return refusal;
        if (await BusyAsync(by, workspace, org, running, ct) is { } busy) return busy;

        var restored = await RestoreAsync(target.Workspace, CheckpointId.BeforeUndoOf(target.Id), replaceCopy: false);
        var now = clock.GetUtcNow();
        switch (restored.Kind)
        {
            // The copy is gone after a redo was given up on: that redo used it (the sandbox drops it after a redo that
            // worked) and finished after the core stopped waiting. It is recorded now, as if it had answered in time.
            case Restore.Gone when target.RedoTimedOutAt is not null:
                logger.LogInformation("Turn {TurnId}'s redo had finished already", target.TurnId);
                break;
            // Gone with no redo before it: pruned, or removed by hand. The files stay undone, and so do the records.
            case Restore.Gone:
                logger.LogWarning("Turn {TurnId}'s way back from its undo is gone", target.TurnId);
                await StampAsync([target.Id], c => c.WayBackLostAt ??= now);
                return new UndoAnswer(UndoOutcome.Gone, WayBackLost);
            case Restore.GaveUp:
                // It may still finish, and then drop its copy: the next redo must know that is why the copy is gone.
                await StampAsync([target.Id], c => c.RedoTimedOutAt ??= now);
                return new UndoAnswer(UndoOutcome.Unavailable, restored.Message);
            case Restore.Failed:
                return new UndoAnswer(UndoOutcome.Unavailable, restored.Message);
            case Restore.HalfDone:
                // The copy was there for this redo, and the sandbox keeps it: an earlier given-up redo did not use it.
                await StampAsync([target.Id], c => c.RedoTimedOutAt = null);
                return new UndoAnswer(UndoOutcome.Unavailable, RedoHalfDone);
        }

        var with = workspace.Where(c => c.Id == target.Id || c.UndoneWith == target.Id).Select(c => c.Id).ToList();
        await StampAsync(with, c =>
        {
            c.UndoneAt = null;
            c.UndoneBy = null;
            c.UndoneWith = null;
            c.RedoTimedOutAt = null;
        });
        logger.LogInformation("Turn {TurnId}'s changes were redone", target.TurnId);
        return UndoAnswer.Done;
    }

    /// <summary>
    /// Why <paramref name="by"/> may not redo <paramref name="target"/> as the workspace stands, or null when they may.
    /// Not undone, or undone only as part of another's undo: not theirs to redo here.
    /// </summary>
    private static UndoAnswer? RedoRefusal(PersonId by, WorkspaceCheckpoint target, IReadOnlyList<WorkspaceCheckpoint> workspace,
        OrgSnapshot org)
    {
        if (target.UndoneAt is not { } undoneAt) return new UndoAnswer(UndoOutcome.NotAllowed);
        if (!CheckpointAuthority.CanRedo(by, target, org)) return new UndoAnswer(UndoOutcome.NotAllowed);
        if (target.UndoneWith is not null) return new UndoAnswer(UndoOutcome.NotAllowed, UndoneWithAnother);
        if (target.WayBackLostAt is not null) return new UndoAnswer(UndoOutcome.Gone, WayBackLost);
        // After undoing X and then the earlier W, redoing X would bring W's changes back while W still reads "undone".
        if (workspace.Any(c => c.UndoneAt > undoneAt)) return new UndoAnswer(UndoOutcome.NotAllowed, NotLatest);
        // Any change since, by any turn, even one that began before the undo; a turn that left the files as they were is none.
        if (workspace.Any(c => !Unchanged(c) && LastChange(c) > undoneAt)) return new UndoAnswer(UndoOutcome.NotAllowed, ChangedSince);
        return null;
    }

    /// <summary>When a record's turn last changed the workspace (a record from before this was kept: its first change).</summary>
    private static DateTimeOffset LastChange(WorkspaceCheckpoint c) => c.LastChangedAt > c.CreatedAt ? c.LastChangedAt : c.CreatedAt;

    /// <summary>
    /// The time for the next thing to happen in a workspace: now, or just after the latest time already in it when the
    /// clock reads earlier than that. A host's clock can step backwards (an NTP correction; WSL resyncs by a second or
    /// more), and what is later, what was undone last and what changed since are all read from these times: a change made
    /// after an undo must never read as made before it. Called under the workspace's lock, so the times it gives a
    /// workspace only ever go up.
    /// </summary>
    private DateTimeOffset Next(IEnumerable<WorkspaceCheckpoint> workspace)
    {
        var now = clock.GetUtcNow();
        var latest = workspace.SelectMany(c => new[] { LastChange(c), c.UndoneAt ?? DateTimeOffset.MinValue, c.UndoStartedAt ?? DateTimeOffset.MinValue })
            .DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        // A microsecond, not a tick: a time is also compared after Postgres has read it, to the microsecond.
        return now > latest ? now : latest.AddMicroseconds(1);
    }

    /// <summary>
    /// What an undo of <paramref name="checkpoint"/> takes with it: every other record of the workspace, not undone, whose
    /// turn changed the files after the checkpoint was taken (however early it began), oldest first. A turn measured as
    /// leaving the files as they were changed nothing, so an undo takes nothing of it.
    /// </summary>
    private static IReadOnlyList<WorkspaceCheckpoint> Later(WorkspaceCheckpoint checkpoint, IEnumerable<WorkspaceCheckpoint> workspace) =>
        workspace
            .Where(c => c.Id != checkpoint.Id && c.UndoneAt is null && !Unchanged(c) && LastChange(c) > checkpoint.CreatedAt)
            .OrderBy(c => c.CreatedAt)
            .ToList();

    /// <summary>
    /// The thread's checkpoint for the turn, when <paramref name="by"/> may see it; null otherwise, and for a turn that left
    /// the files as they were, which is not listed either.
    /// </summary>
    private async Task<WorkspaceCheckpoint?> FindAsync(Guid threadId, Guid turnId, PersonId by, CancellationToken ct)
    {
        await using var query = store.QuerySession();
        var found = await query.LoadAsync<WorkspaceCheckpoint>(CheckpointId.ForTurn(turnId), ct);
        if (found is null || found.ThreadId != threadId || Unchanged(found)) return null;
        var org = await snapshots.GetAsync(new OrgId(found.OrgId), ct);
        return CheckpointAuthority.CanSee(by, found, org) ? found : null;
    }

    /// <summary>
    /// Once the workspace is held: its records and the org read again, since either may have changed while the caller
    /// waited (another undo, someone leaving the room). Null when <paramref name="by"/> may no longer see the checkpoint.
    /// </summary>
    private async Task<(WorkspaceCheckpoint Target, IReadOnlyList<WorkspaceCheckpoint> Workspace, OrgSnapshot Org)?> HeldAsync(
        WorkspaceCheckpoint found, PersonId by, CancellationToken ct)
    {
        var workspace = await WorkspaceAsync(found.Workspace, ct);
        var org = await snapshots.GetAsync(new OrgId(found.OrgId), ct);
        var target = workspace.FirstOrDefault(c => c.Id == found.Id);
        return target is not null && !Unchanged(target) && CheckpointAuthority.CanSee(by, target, org) ? (target, workspace, org) : null;
    }

    /// <summary>
    /// Busy when any turn that changed the workspace is still going: asked once the workspace is held, so a turn can't start
    /// changing it between the question and the restore (its next change waits for the lock), and a command it is running
    /// is never killed by the restore. Null when none is. Busy names the running turn that changed the files last among
    /// those <paramref name="by"/> may be told of.
    /// </summary>
    private static async Task<UndoAnswer?> BusyAsync(PersonId by, IReadOnlyList<WorkspaceCheckpoint> workspace, OrgSnapshot org,
        RunningTurns running, CancellationToken ct)
    {
        var going = await running(workspace.Select(c => c.TurnId).ToList(), ct);
        if (going.Count == 0) return null;
        var named = workspace.Where(c => going.Contains(c.TurnId) && CheckpointAuthority.CanSeeTurn(by, c, org))
            .OrderByDescending(LastChange).FirstOrDefault();
        return new UndoAnswer(UndoOutcome.Busy, Blocker: named);
    }

    private async Task<IReadOnlyList<WorkspaceCheckpoint>> WorkspaceAsync(string key, CancellationToken ct)
    {
        await using var query = store.QuerySession();
        return await query.Query<WorkspaceCheckpoint>().Where(c => c.Workspace == key).ToListAsync(ct);
    }

    private enum Restore { Done, Gone, Failed, HalfDone, GaveUp }

    /// <summary>
    /// Asks the sandbox to restore <paramref name="checkpoint"/>. Gone: it has no such checkpoint. Failed: nothing was
    /// restored, with the sandbox's safe message. HalfDone: the files were changed and not finished. GaveUp: the client
    /// stopped waiting, and the restore may still finish. Not cancelled with the request: a restore under way is waited
    /// for (to the client's own deadline), so that one that was made is also recorded.
    /// </summary>
    private async Task<(Restore Kind, string? Message)> RestoreAsync(string workspace, string checkpoint, bool replaceCopy)
    {
        try
        {
            return (await sandbox.RestoreAsync(workspace, checkpoint, replaceCopy, CancellationToken.None) ? Restore.Done : Restore.Gone, null);
        }
        catch (RestoreIncompleteException e)
        {
            logger.LogError("A restore in workspace {Workspace} stopped partway", workspace);
            return (Restore.HalfDone, e.Message);
        }
        catch (RestoreTimedOutException e)
        {
            logger.LogWarning("A restore in workspace {Workspace} was not answered in time", workspace);
            return (Restore.GaveUp, e.Message);
        }
        catch (SandboxUnavailableException e)
        {
            logger.LogWarning("A restore in workspace {Workspace} failed", workspace);
            return (Restore.Failed, e.Message);
        }
    }

    /// <summary>
    /// Applies <paramref name="stamp"/> to these records and saves them, from a fresh read each time another writer (a
    /// changing call recording its undo point) got there first. The files have already been restored, so this is not
    /// given up on with the request. <paramref name="deleteBaselines"/>: also delete the baselines of the stamped turns in
    /// the same save - an undo takes the turns' way of being measured with it.
    /// </summary>
    private async Task StampAsync(IReadOnlyCollection<string> ids, Action<WorkspaceCheckpoint> stamp, bool deleteBaselines = false)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var session = store.LightweightSession();
            var records = await session.LoadManyAsync<WorkspaceCheckpoint>(CancellationToken.None, ids);
            foreach (var record in records)
            {
                stamp(record);
                session.Update(record);
                if (deleteBaselines) session.Delete<TurnBaseline>(record.TurnId);
            }
            try
            {
                await session.SaveChangesAsync(CancellationToken.None);
                return;
            }
            catch (Exception e) when (attempt < WriteAttempts && IsConflict(e))
            {
                // Another write landed between our read and our write: read again and stamp that.
            }
        }
    }

    private static bool IsConflict(Exception e) => e switch
    {
        ConcurrencyException => true,
        AggregateException a => a.InnerExceptions.All(IsConflict),
        _ => false,
    };
}

/// <summary>
/// One step at a time per workspace, in this process: an undo or redo reads the workspace's records, decides, restores
/// and stamps as one step, so two can't both decide from the same records; and a changing call's record is written
/// between them, never during one, so its time places it before or after each undo (<see cref="CheckpointStore"/>'s
/// times only go up per workspace). The sandbox also runs one restore at a time per workspace. Registered as a singleton.
/// </summary>
public sealed class CheckpointLocks
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _waiting = new(StringComparer.Ordinal);

    public async Task<IAsyncDisposable> EnterAsync(string workspace, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(workspace, _ => new SemaphoreSlim(1, 1));
        _waiting.AddOrUpdate(workspace, 1, (_, n) => n + 1);
        try
        {
            await gate.WaitAsync(ct);
        }
        finally
        {
            _waiting.AddOrUpdate(workspace, 0, (_, n) => n - 1);
        }
        return new Held(gate);
    }

    /// <summary>How many are waiting for the workspace's lock now (not the one holding it). For tests that race it.</summary>
    public int Waiting(string workspace) => _waiting.GetValueOrDefault(workspace);

    private sealed class Held(SemaphoreSlim gate) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) gate.Release();
            return ValueTask.CompletedTask;
        }
    }
}
