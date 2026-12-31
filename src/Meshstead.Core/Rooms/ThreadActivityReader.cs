using Marten;
using Meshstead.Subagents;

namespace Meshstead.Rooms;

public sealed record ThreadActivitySnapshot(
    IReadOnlyList<SubagentRun> SubagentRuns,
    IReadOnlyDictionary<Guid, IReadOnlyList<SubagentStepRecord>> SubagentSteps,
    IReadOnlyList<BackgroundProcessWatch> Processes);

/// <summary>
/// Single read path for a thread's active and recent <see cref="SubagentRun"/>s and
/// <see cref="BackgroundProcessWatch"/>es, always scoped by org, room, and thread.
/// </summary>
public sealed class ThreadActivityReader(IQuerySession session)
{
    public const int DefaultRecentLimit = 20;

    public async Task<ThreadActivitySnapshot> ReadAsync(
        Guid orgId,
        Guid roomId,
        Guid threadId,
        int limit = DefaultRecentLimit,
        CancellationToken ct = default)
    {
        var cap = Math.Clamp(limit, 1, 100);

        var allRuns = await session.Query<SubagentRun>()
            .Where(r => r.OrgId == orgId && r.RoomId == roomId && r.ParentThreadId == threadId)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync(ct);

        var activeRuns = allRuns
            .Where(r => r.Status is SubagentStatus.Queued or SubagentStatus.Running or SubagentStatus.WaitingOnChild)
            .ToList();
        var activeRunIds = activeRuns.Select(r => r.Id).ToHashSet();
        var recentRuns = allRuns
            .Where(r => !activeRunIds.Contains(r.Id))
            .Take(Math.Max(0, cap - activeRuns.Count));

        var selectedRuns = activeRuns
            .Concat(recentRuns)
            .OrderBy(r => r.CreatedAt)
            .ToList();

        var selectedRunIds = selectedRuns.Select(r => r.Id).ToArray();
        IReadOnlyDictionary<Guid, IReadOnlyList<SubagentStepRecord>> stepsByRun =
            new Dictionary<Guid, IReadOnlyList<SubagentStepRecord>>();
        if (selectedRunIds.Length > 0)
        {
            var allSteps = await session.Query<SubagentStepRecord>()
                .Where(s => s.RunId.IsOneOf(selectedRunIds))
                .OrderBy(s => s.Step)
                .ToListAsync(ct);
            stepsByRun = allSteps
                .GroupBy(s => s.RunId)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<SubagentStepRecord>)[.. g]);
        }

        var allProcesses = await session.Query<BackgroundProcessWatch>()
            .Where(w => w.OrgId == orgId && w.RoomId == roomId && w.ThreadId == threadId)
            .OrderByDescending(w => w.StartedAt)
            .ToListAsync(ct);

        var activeProcesses = allProcesses
            .Where(w => w.Status == BackgroundProcessWatchStatus.Watching)
            .ToList();
        var activeProcessIds = activeProcesses.Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
        var recentProcesses = allProcesses
            .Where(w => !activeProcessIds.Contains(w.Id))
            .Take(Math.Max(0, cap - activeProcesses.Count));

        var selectedProcesses = activeProcesses
            .Concat(recentProcesses)
            .OrderBy(w => w.StartedAt)
            .ToList();

        return new ThreadActivitySnapshot(selectedRuns, stepsByRun, selectedProcesses);
    }

    /// <summary>Queues a batched load of all <see cref="SubagentStepRecord"/> rows for <paramref name="runId"/>, ordered by step.</summary>
    public static Task<IReadOnlyList<SubagentStepRecord>> QueueStepsOfRun(Marten.Services.BatchQuerying.IBatchedQuery batch, Guid runId) =>
        batch.Query<SubagentStepRecord>()
            .Where(s => s.RunId == runId)
            .OrderBy(s => s.Step)
            .ToList();

    /// <summary>Loads all <see cref="SubagentStepRecord"/> rows for <paramref name="runId"/>, ordered by step.</summary>
    public static Task<IReadOnlyList<SubagentStepRecord>> StepsOfRunAsync(
        IQuerySession session,
        Guid runId,
        CancellationToken ct = default) =>
        session.Query<SubagentStepRecord>()
            .Where(s => s.RunId == runId)
            .OrderBy(s => s.Step)
            .ToListAsync(ct);

    public Task<int> CountActiveForCardAsync(Guid cardId, CancellationToken ct = default) =>
        session.Query<SubagentRun>()
            .CountAsync(r => r.BoardCardId == cardId
                && (r.Status == SubagentStatus.Queued
                    || r.Status == SubagentStatus.Running
                    || r.Status == SubagentStatus.WaitingOnChild), ct);

    public Task<BackgroundProcessWatch?> FindProcessWatchAsync(
        Guid orgId,
        Guid threadId,
        string processId,
        CancellationToken ct = default) =>
        session.Query<BackgroundProcessWatch>()
            .FirstOrDefaultAsync(w => w.OrgId == orgId && w.ThreadId == threadId && w.ProcessId == processId, ct);

    /// <summary>Ids of every <see cref="SubagentRun"/> belonging to <paramref name="threadId"/>, for thread erasure.</summary>
    public static Task<IReadOnlyList<Guid>> RunIdsOfThreadAsync(
        IQuerySession session,
        Guid threadId,
        CancellationToken ct = default) =>
        session.Query<SubagentRun>()
            .Where(r => r.ParentThreadId == threadId)
            .Select(r => r.Id)
            .ToListAsync(ct);

    public Task<IReadOnlyList<BackgroundProcessWatch>> ListWatchingForWorkspaceAsync(
        Guid orgId,
        string workspaceKey,
        CancellationToken ct = default) =>
        session.Query<BackgroundProcessWatch>()
            .Where(w => w.OrgId == orgId && w.WorkspaceKey == workspaceKey && w.Status == BackgroundProcessWatchStatus.Watching)
            .ToListAsync(ct);

    /// <summary>
    /// True when <paramref name="threadId"/> has any non-terminal <see cref="SubagentRun"/>
    /// (including <see cref="SubagentStatus.Paused"/>) or any active <see cref="BackgroundProcessWatch"/>.
    /// </summary>
    public static async Task<bool> HasActiveWorkAsync(
        IQuerySession session,
        Guid threadId,
        CancellationToken ct = default)
    {
        var hasActiveSubagent = await session.Query<SubagentRun>()
            .AnyAsync(r => r.ParentThreadId == threadId
                && (r.Status == SubagentStatus.Queued
                    || r.Status == SubagentStatus.Running
                    || r.Status == SubagentStatus.WaitingOnChild
                    || r.Status == SubagentStatus.Paused), ct);
        if (hasActiveSubagent) return true;

        return await session.Query<BackgroundProcessWatch>()
            .AnyAsync(w => w.ThreadId == threadId && w.Status == BackgroundProcessWatchStatus.Watching, ct);
    }

    /// <summary>
    /// Distinct <see cref="SubagentRun.ParentTurnId"/> values for non-terminal subagent runs
    /// (including <see cref="SubagentStatus.Paused"/>) on <paramref name="threadId"/>.
    /// </summary>
    public static async Task<IReadOnlyList<Guid>> ActiveSubagentParentTurnIdsAsync(
        IQuerySession session,
        Guid threadId,
        CancellationToken ct = default)
    {
        var parentTurnIds = await session.Query<SubagentRun>()
            .Where(r => r.ParentThreadId == threadId
                && (r.Status == SubagentStatus.Queued
                    || r.Status == SubagentStatus.Running
                    || r.Status == SubagentStatus.WaitingOnChild
                    || r.Status == SubagentStatus.Paused))
            .Select(r => r.ParentTurnId)
            .ToListAsync(ct);
        return [.. parentTurnIds.Where(id => id != Guid.Empty).Distinct()];
    }

    /// <summary>
    /// Ids of terminal <see cref="SubagentRun"/>s on <paramref name="threadId"/> whose
    /// <see cref="SubagentRun.ParentTurnId"/> is in <paramref name="turnIds"/>.
    /// </summary>
    public static async Task<IReadOnlyList<Guid>> TerminalSubagentRunIdsForTurnsAsync(
        IQuerySession session,
        Guid threadId,
        IReadOnlyCollection<Guid> turnIds,
        CancellationToken ct = default)
    {
        if (turnIds.Count == 0) return [];
        var ids = turnIds is Guid[] arr ? arr : turnIds.ToArray();
        return await session.Query<SubagentRun>()
            .Where(r => r.ParentThreadId == threadId
                && r.ParentTurnId.IsOneOf(ids)
                && (r.Status == SubagentStatus.Completed
                    || r.Status == SubagentStatus.Failed
                    || r.Status == SubagentStatus.Cancelled))
            .Select(r => r.Id)
            .ToListAsync(ct);
    }
}
