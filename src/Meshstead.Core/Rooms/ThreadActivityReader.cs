using Marten;
using Meshstead.Subagents;

namespace Meshstead.Rooms;

public sealed record ThreadActivitySnapshot(
    IReadOnlyList<SubagentRun> SubagentRuns,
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

        return new ThreadActivitySnapshot(selectedRuns, selectedProcesses);
    }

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
}
