using System.Collections.Concurrent;
using JasperFx;
using Marten;
using Meshstead.Circles;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools;

public enum UndoOutcome { Done, NotFound, NotAllowed, Busy, Gone, Unavailable }

/// <summary>
/// What an undo or redo came to. <see cref="Message"/> is fixed text to show: the sandbox's safe message when it is
/// <see cref="UndoOutcome.Unavailable"/>, or why a redo is refused. <see cref="InTheWay"/> names whose later changes
/// stopped an undo (<see cref="CheckpointAuthority.CanUndo"/>), for the caller to put names to.
/// </summary>
public sealed record UndoAnswer(UndoOutcome Outcome, string? Message = null, IReadOnlyList<Guid>? InTheWay = null)
{
    public static readonly UndoAnswer Done = new(UndoOutcome.Done);
    public static readonly UndoAnswer NotFound = new(UndoOutcome.NotFound);
    public static readonly UndoAnswer Gone = new(UndoOutcome.Gone);
    public static readonly UndoAnswer Busy = new(UndoOutcome.Busy);
}

/// <summary>
/// A checkpoint as one viewer sees it: what an undo would take with it (<see cref="Later"/>, oldest first, before anyone
/// presses anything), whether they may undo it, and whether they may redo it now.
/// </summary>
public sealed record CheckpointInfo(WorkspaceCheckpoint Checkpoint, IReadOnlyList<WorkspaceCheckpoint> Later, UndoRight Undo, bool CanRedo);

/// <summary>
/// The one place checkpoint records are read and written: the record a changing call leaves before the sandbox is
/// called, what became of its undo point, and the undo and redo of a turn's changes. Who may do what is
/// <see cref="CheckpointAuthority"/>'s, judged against the circle as it is now; people and rooms reach it only as a
/// <see cref="CircleSnapshot"/>. Turn records are not its to read: whether a turn is still going comes from the caller.
/// <para>
/// An undo restores the workspace to before the turn's first change, so it takes every later change with it; a redo
/// restores the state the sandbox kept just before the undo. Both run one at a time per workspace, and a changing call's
/// record is written between them (<see cref="CheckpointLocks"/>). They restore first and stamp after, so a restore
/// that fails stamps nothing; a restore that was made is stamped even if the caller gave up waiting. Times in a
/// workspace only go up, whatever the clock does.
/// </para>
/// </summary>
public sealed class CheckpointStore(IDocumentStore store, ISandboxClient sandbox, ICircleSnapshotSource snapshots, CheckpointLocks locks,
    TimeProvider clock, ILogger<CheckpointStore> logger)
{
    public const int MaxListed = 10;
    public const string ChangedSince = "The files have changed since. Redoing would overwrite that.";
    public const string NotLatest = "Something else was undone after this. Redo that first.";
    public const string UndoneWithAnother = "This was undone along with an earlier change. Redo that one instead.";

    /// <summary>How many times a write is tried against another writer of the same records.</summary>
    public const int WriteAttempts = 10;

    /// <summary>
    /// Records that the turn is about to change its workspace: inserts its record, waiting for its undo point. A turn
    /// that already has one keeps it. Any other failure throws, and the change must not be made.
    /// </summary>
    public async Task NoteChangeAsync(TurnContext ctx, Workspace workspace, CancellationToken ct)
    {
        var id = CheckpointId.ForTurn(ctx.Turn.Value);
        // Under the workspace's lock, so the record's time places it after every undo that finished before it.
        await using var held = await locks.EnterAsync(workspace.Key, ct);
        var records = await WorkspaceAsync(workspace.Key, ct);
        if (records.Any(c => c.Id == id)) return;

        await using var session = store.LightweightSession();
        session.Insert(new WorkspaceCheckpoint
        {
            Id = id,
            CircleId = ctx.Circle.Value,
            Workspace = workspace.Key,
            Scope = workspace.Scope.ToString(),
            ThreadId = ctx.Thread.Value,
            RoomId = ctx.Room.Value,
            TurnId = ctx.Turn.Value,
            Speaker = ctx.Speaker.Value,
            Agent = ctx.Agent.Value,
            CreatedAt = Next(records),
            UndoPoint = UndoPoint.Pending,
        });
        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (DocumentAlreadyExistsException)
        {
            // An earlier call of this turn wrote it.
        }
    }

    /// <summary>
    /// Records what the sandbox said of the turn's checkpoint. Made (now or by an earlier call) is Ready; failed is None.
    /// Ready is never taken back, and None is never made Ready: a checkpoint made by a later call of the turn comes after
    /// its first change, and restoring it would leave that change in place.
    /// </summary>
    public async Task NoteUndoPointAsync(Guid turn, CheckpointState state, CancellationToken ct)
    {
        var point = state switch
        {
            CheckpointState.Created or CheckpointState.CreatedWhileBusy or CheckpointState.Existing => UndoPoint.Ready,
            _ => UndoPoint.None,
        };
        for (var attempt = 1; ; attempt++)
        {
            await using var session = store.LightweightSession();
            var record = await session.LoadAsync<WorkspaceCheckpoint>(CheckpointId.ForTurn(turn), ct);
            if (record is null || record.UndoPoint == point || record.UndoPoint != UndoPoint.Pending) return;
            record.UndoPoint = point;
            session.Update(record);
            try
            {
                await session.SaveChangesAsync(ct);
                return;
            }
            catch (Exception e) when (attempt < WriteAttempts && IsConflict(e))
            {
                // An undo stamped it between our read and our write: read it again.
            }
        }
    }

    /// <summary>
    /// The thread's checkpoints that <paramref name="viewer"/> may see, newest first, at most <see cref="MaxListed"/>.
    /// </summary>
    public async Task<IReadOnlyList<CheckpointInfo>> ListForThreadAsync(Guid threadId, PersonId viewer, CancellationToken ct)
    {
        await using var query = store.QuerySession();
        var inThread = await query.Query<WorkspaceCheckpoint>().Where(c => c.ThreadId == threadId).ToListAsync(ct);
        if (inThread.Count == 0) return [];

        var circle = await snapshots.GetAsync(new CircleId(inThread[0].CircleId), ct);
        var shown = inThread
            .Where(c => CheckpointAuthority.CanSee(viewer, c, circle))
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
            var undo = c.UndoneAt is null ? CheckpointAuthority.CanUndo(viewer, c, later, circle) : UndoRight.No;
            return new CheckpointInfo(c, later, undo, RedoRefusal(viewer, c, workspace, circle) is null);
        }).ToList();
    }

    /// <summary>
    /// The turns whose changes an undo or redo of this checkpoint touches: its own, and every later one in its workspace,
    /// undone or not. Empty when the thread has no such checkpoint. The caller says which of them are still going.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> TurnsAtOrAfterAsync(Guid threadId, Guid turnId, CancellationToken ct)
    {
        await using var query = store.QuerySession();
        var target = await query.LoadAsync<WorkspaceCheckpoint>(CheckpointId.ForTurn(turnId), ct);
        if (target is null || target.ThreadId != threadId) return [];
        // Compared here, not in SQL, as every other order of these records is: to the tick.
        return (await WorkspaceAsync(target.Workspace, ct)).Where(c => c.CreatedAt >= target.CreatedAt).Select(c => c.TurnId).ToList();
    }

    /// <summary>
    /// Undoes the turn's changes, and every later change to its workspace with them. NotFound: no such checkpoint in the
    /// thread, one <paramref name="by"/> may not see, or one already undone. NotAllowed: not theirs to undo (with whose
    /// later changes are in the way, when that is why). Busy: its turn, or a later one, is in
    /// <paramref name="runningTurns"/>. Gone: it has no undo point, or the sandbox no longer keeps it. Unavailable: the
    /// restore failed, with the sandbox's own words for what became of the files.
    /// </summary>
    public async Task<UndoAnswer> UndoAsync(Guid threadId, Guid turnId, PersonId by, IReadOnlySet<Guid> runningTurns, CancellationToken ct)
    {
        if (await FindAsync(threadId, turnId, by, ct) is not var (found, circle)) return UndoAnswer.NotFound;

        await using var held = await locks.EnterAsync(found.Workspace, ct);
        var workspace = await WorkspaceAsync(found.Workspace, ct);
        var target = workspace.FirstOrDefault(c => c.Id == found.Id);
        if (target is null || target.UndoneAt is not null) return UndoAnswer.NotFound;

        var later = Later(target, workspace);
        var right = CheckpointAuthority.CanUndo(by, target, later, circle);
        if (!right.Allowed) return new UndoAnswer(UndoOutcome.NotAllowed, InTheWay: right.InTheWay);
        if (runningTurns.Contains(target.TurnId) || later.Any(l => runningTurns.Contains(l.TurnId))) return UndoAnswer.Busy;
        if (target.UndoPoint != UndoPoint.Ready) return UndoAnswer.Gone;

        if (await RestoreAsync(target.Workspace, target.Id) is { } failed) return failed;

        var now = Next(workspace);
        var stamps = later.ToDictionary(l => l.Id, _ => (string?)target.Id);
        stamps[target.Id] = null;
        await StampAsync(stamps.Keys, c =>
        {
            c.UndoneAt = now;
            c.UndoneBy = by.Value;
            c.UndoneWith = stamps[c.Id];
        });
        logger.LogInformation("Turn {TurnId}'s changes were undone, with {Later} later turns'", target.TurnId, later.Count);
        return UndoAnswer.Done;
    }

    /// <summary>
    /// Puts back what the undo of the turn's changes removed, and clears the undo of everything undone with it. Allowed
    /// (<see cref="CheckpointAuthority.CanRedo"/>) only for the workspace's latest undo, and only while nothing has
    /// changed the workspace since; otherwise NotAllowed with the reason. NotFound, Busy, Gone and Unavailable as for
    /// <see cref="UndoAsync"/>.
    /// </summary>
    public async Task<UndoAnswer> RedoAsync(Guid threadId, Guid turnId, PersonId by, IReadOnlySet<Guid> runningTurns, CancellationToken ct)
    {
        if (await FindAsync(threadId, turnId, by, ct) is not var (found, circle)) return UndoAnswer.NotFound;

        await using var held = await locks.EnterAsync(found.Workspace, ct);
        var workspace = await WorkspaceAsync(found.Workspace, ct);
        var target = workspace.FirstOrDefault(c => c.Id == found.Id);
        if (target?.UndoneAt is null) return UndoAnswer.NotFound;

        if (RedoRefusal(by, target, workspace, circle) is { } refusal) return refusal;
        if (workspace.Any(c => runningTurns.Contains(c.TurnId))) return UndoAnswer.Busy;

        if (await RestoreAsync(target.Workspace, CheckpointId.BeforeUndoOf(target.Id)) is { } failed) return failed;

        var with = workspace.Where(c => c.Id == target.Id || c.UndoneWith == target.Id).Select(c => c.Id).ToList();
        await StampAsync(with, c =>
        {
            c.UndoneAt = null;
            c.UndoneBy = null;
            c.UndoneWith = null;
        });
        logger.LogInformation("Turn {TurnId}'s changes were redone", target.TurnId);
        return UndoAnswer.Done;
    }

    /// <summary>
    /// Why <paramref name="by"/> may not redo <paramref name="target"/> as the workspace stands, or null when they may.
    /// Not undone, or undone only as part of another's undo: not theirs to redo here.
    /// </summary>
    private static UndoAnswer? RedoRefusal(PersonId by, WorkspaceCheckpoint target, IReadOnlyList<WorkspaceCheckpoint> workspace,
        CircleSnapshot circle)
    {
        if (target.UndoneAt is not { } undoneAt) return new UndoAnswer(UndoOutcome.NotAllowed);
        if (!CheckpointAuthority.CanRedo(by, target, circle)) return new UndoAnswer(UndoOutcome.NotAllowed);
        if (target.UndoneWith is not null) return new UndoAnswer(UndoOutcome.NotAllowed, UndoneWithAnother);
        // After undoing X and then the earlier W, redoing X would bring W's changes back while W still reads "undone".
        if (workspace.Any(c => c.UndoneAt > undoneAt)) return new UndoAnswer(UndoOutcome.NotAllowed, NotLatest);
        if (workspace.Any(c => c.CreatedAt > undoneAt)) return new UndoAnswer(UndoOutcome.NotAllowed, ChangedSince);
        return null;
    }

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
        var latest = workspace.Select(c => c.UndoneAt is { } undone && undone > c.CreatedAt ? undone : c.CreatedAt)
            .DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        // A microsecond, not a tick: a time is also compared after Postgres has read it, to the microsecond.
        return now > latest ? now : latest.AddMicroseconds(1);
    }

    /// <summary>Every record of the workspace made after <paramref name="checkpoint"/> and not undone, oldest first.</summary>
    private static IReadOnlyList<WorkspaceCheckpoint> Later(WorkspaceCheckpoint checkpoint, IEnumerable<WorkspaceCheckpoint> workspace) =>
        workspace
            .Where(c => c.Id != checkpoint.Id && c.UndoneAt is null && c.CreatedAt > checkpoint.CreatedAt)
            .OrderBy(c => c.CreatedAt)
            .ToList();

    /// <summary>The thread's checkpoint for the turn, when <paramref name="by"/> may see it; null otherwise.</summary>
    private async Task<(WorkspaceCheckpoint Checkpoint, CircleSnapshot Circle)?> FindAsync(Guid threadId, Guid turnId, PersonId by,
        CancellationToken ct)
    {
        await using var query = store.QuerySession();
        var found = await query.LoadAsync<WorkspaceCheckpoint>(CheckpointId.ForTurn(turnId), ct);
        if (found is null || found.ThreadId != threadId) return null;
        var circle = await snapshots.GetAsync(new CircleId(found.CircleId), ct);
        return CheckpointAuthority.CanSee(by, found, circle) ? (found, circle) : null;
    }

    private async Task<IReadOnlyList<WorkspaceCheckpoint>> WorkspaceAsync(string key, CancellationToken ct)
    {
        await using var query = store.QuerySession();
        return await query.Query<WorkspaceCheckpoint>().Where(c => c.Workspace == key).ToListAsync(ct);
    }

    /// <summary>
    /// Asks the sandbox to restore <paramref name="checkpoint"/>. Null when it did; Gone when the sandbox has no such
    /// checkpoint; Unavailable with the sandbox's safe message otherwise. Not cancelled with the request: a restore that
    /// is under way is waited for (to the client's own deadline), so that one that was made is also recorded.
    /// </summary>
    private async Task<UndoAnswer?> RestoreAsync(string workspace, string checkpoint)
    {
        try
        {
            return await sandbox.RestoreAsync(workspace, checkpoint, CancellationToken.None) ? null : UndoAnswer.Gone;
        }
        catch (SandboxUnavailableException e)
        {
            logger.LogWarning("A restore in workspace {Workspace} failed", workspace);
            return new UndoAnswer(UndoOutcome.Unavailable, e.Message);
        }
    }

    /// <summary>
    /// Applies <paramref name="stamp"/> to these records and saves them, from a fresh read each time another writer (a
    /// changing call recording its undo point) got there first. The files have already been restored, so this is not
    /// given up on with the request.
    /// </summary>
    private async Task StampAsync(IReadOnlyCollection<string> ids, Action<WorkspaceCheckpoint> stamp)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var session = store.LightweightSession();
            var records = await session.LoadManyAsync<WorkspaceCheckpoint>(CancellationToken.None, ids);
            foreach (var record in records)
            {
                stamp(record);
                session.Update(record);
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

    public async Task<IAsyncDisposable> EnterAsync(string workspace, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(workspace, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new Held(gate);
    }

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
