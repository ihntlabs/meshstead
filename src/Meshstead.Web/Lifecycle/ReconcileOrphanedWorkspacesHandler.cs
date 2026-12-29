using Marten;
using Meshstead.Mcp;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.WorkspaceBindings;
using Wolverine;
using Wolverine.Marten;

namespace Meshstead.Web.Lifecycle;

public sealed record ReconcileOrphanedWorkspacesPlan(
    bool Skipped,
    IReadOnlyList<string> ValidKeys,
    HashSet<Guid> LiveRoomIds,
    HashSet<Guid> LivePersonIds,
    HashSet<string> LiveMcpKeys,
    HashSet<string> BoundWorkspaceKeys,
    IReadOnlyList<OrphanedWorkspaceRecord> ExistingRecords)
{
    public static readonly ReconcileOrphanedWorkspacesPlan SkippedPlan = new(
        Skipped: true,
        ValidKeys: [],
        LiveRoomIds: [],
        LivePersonIds: [],
        LiveMcpKeys: new(StringComparer.Ordinal),
        BoundWorkspaceKeys: new(StringComparer.Ordinal),
        ExistingRecords: []);
}

/// <summary>
/// Daily managed-sandbox workspace reconciler. Compares keys stored in the managed sandbox against live rooms,
/// people (including deactivated-but-not-erased people), stdio MCP servers, and workspace bindings.
/// Unknown workspaces are tracked in <see cref="OrphanedWorkspaceRecord"/> and queued for removal via
/// <see cref="RemoveWorkspace"/> only after persisting past <see cref="GracePeriod"/> (48h, well beyond
/// <see cref="WorkspaceRemoval.Retries"/> of 24h11m), with a <see cref="RemovalRequeueCooldown"/> (25h) between
/// re-queues so an in-flight retry cycle can never overlap a duplicate delete.
/// </summary>
public static class ReconcileOrphanedWorkspacesHandler
{
    public static readonly TimeSpan GracePeriod = TimeSpan.FromHours(48);
    public static readonly TimeSpan RemovalRequeueCooldown = TimeSpan.FromHours(25);

    public static async Task<ReconcileOrphanedWorkspacesPlan> LoadAsync(
        ReconcileOrphanedWorkspaces m,
        ISandboxClient sandbox,
        IQuerySession session,
        ILogger<ReconcileOrphanedWorkspaces> log,
        CancellationToken ct)
    {
        // Bare NoSandboxClient is internal to Meshstead.Tools and returns null from ListWorkspacesAsync immediately.
        if (sandbox is RoutingSandboxClient { HasManagedSandbox: false })
            return ReconcileOrphanedWorkspacesPlan.SkippedPlan;

        IReadOnlyList<string>? listed;
        try
        {
            listed = await sandbox.ListWorkspacesAsync(ct);
        }
        catch (SandboxUnavailableException e)
        {
            log.LogWarning("Skipping orphaned workspace reconciliation because the sandbox is unavailable: {Reason}", e.Message);
            return ReconcileOrphanedWorkspacesPlan.SkippedPlan;
        }

        if (listed is null)
            return ReconcileOrphanedWorkspacesPlan.SkippedPlan;

        var validSet = new HashSet<string>(StringComparer.Ordinal);
        var invalidCount = 0;
        foreach (var raw in listed)
        {
            if (WorkspaceKey.IsValid(raw))
                validSet.Add(raw);
            else
                invalidCount++;
        }

        if (invalidCount > 0)
            log.LogWarning("Ignored {InvalidCount} invalid workspace keys returned by sandbox during reconciliation", invalidCount);

        var validKeys = validSet.Order(StringComparer.Ordinal).ToArray();
        var roomIdSet = new HashSet<Guid>();
        var personIdSet = new HashSet<Guid>();
        var mcpOrgIdSet = new HashSet<Guid>();
        foreach (var key in validKeys)
        {
            if (WorkspaceKey.RoomOf(key) is { } roomId)
                roomIdSet.Add(roomId);
            else if (WorkspaceKey.PersonOf(key) is { } personId)
                personIdSet.Add(personId);
            else if (WorkspaceKey.TryParseMcp(key, out var orgId, out _))
                mcpOrgIdSet.Add(orgId);
        }

        var roomIds = roomIdSet.ToArray();
        var personIds = personIdSet.ToArray();
        var mcpOrgIds = mcpOrgIdSet.ToArray();

        var batch = session.CreateBatchQuery();
        var liveRoomsTask = roomIds.Length > 0
            ? batch.Query<Room>().Where(r => r.Id.IsOneOf(roomIds) && r.DeletingAt == null).Select(r => r.Id).ToList()
            : null;
        // Deactivated-but-not-erased people (DisabledAt != null && ErasedAt == null) and living people whose agent was archived stay live.
        var livePeopleTask = personIds.Length > 0
            ? batch.Query<Person>().Where(p => p.Id.IsOneOf(personIds) && p.ErasedAt == null).Select(p => p.Id).ToList()
            : null;
        var liveMcpTask = mcpOrgIds.Length > 0
            ? batch.Query<McpServer>().Where(s => s.OrgId.IsOneOf(mcpOrgIds) && s.Transport == McpTransportKind.Stdio).ToList()
            : null;
        // Defense-in-depth: never queue removal for a key with a WorkspaceBinding (prevents routing RemoveWorkspace to a personal node or SSH host).
        var boundKeysTask = validKeys.Length > 0
            ? WorkspaceBindingStore.QueryBoundKeys(batch, validKeys)
            : null;
        var trackedTask = batch.Query<OrphanedWorkspaceRecord>().ToList();

        await batch.Execute(ct);

        var liveRoomIds = liveRoomsTask is not null ? (await liveRoomsTask).ToHashSet() : [];
        var livePersonIds = livePeopleTask is not null ? (await livePeopleTask).ToHashSet() : [];
        var liveMcpKeys = new HashSet<string>(StringComparer.Ordinal);
        if (liveMcpTask is not null)
        {
            foreach (var server in await liveMcpTask)
                liveMcpKeys.Add(WorkspaceKey.ForMcp(server.OrgId, server.Slug));
        }
        var boundKeys = boundKeysTask is not null
            ? (await boundKeysTask).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var existing = await trackedTask;

        return new ReconcileOrphanedWorkspacesPlan(
            Skipped: false,
            ValidKeys: validKeys,
            LiveRoomIds: liveRoomIds,
            LivePersonIds: livePersonIds,
            LiveMcpKeys: liveMcpKeys,
            BoundWorkspaceKeys: boundKeys,
            ExistingRecords: existing);
    }

    public static (IEnumerable<IMartenOp>, OutgoingMessages) Handle(
        ReconcileOrphanedWorkspaces m,
        ReconcileOrphanedWorkspacesPlan plan,
        TimeProvider clock,
        ILogger<ReconcileOrphanedWorkspaces> log)
    {
        if (plan.Skipped)
            return ([], []);

        // Use wall-clock observation time so a late-delivered tick never backdates FirstSeenUnknownAt or shortens GracePeriod.
        var now = clock.GetUtcNow();
        var ops = new List<IMartenOp>();
        var outgoing = new OutgoingMessages();

        var existingById = plan.ExistingRecords.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var unknownKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var key in plan.ValidKeys)
        {
            if (!IsLive(key, plan))
                unknownKeys.Add(key);
        }

        var prunedCount = 0;
        foreach (var record in plan.ExistingRecords)
        {
            if (!unknownKeys.Contains(record.Id))
            {
                ops.Add(MartenOps.Delete<OrphanedWorkspaceRecord>(record.Id));
                prunedCount++;
            }
        }

        var insertedCount = 0;
        var queuedCount = 0;
        foreach (var key in unknownKeys.Order(StringComparer.Ordinal))
        {
            if (!existingById.TryGetValue(key, out var existing))
            {
                ops.Add(MartenOps.Insert(new OrphanedWorkspaceRecord
                {
                    Id = key,
                    FirstSeenUnknownAt = now,
                    LastSeenUnknownAt = now,
                }));
                insertedCount++;
                continue;
            }

            existing.LastSeenUnknownAt = now;
            if (now - existing.FirstSeenUnknownAt >= GracePeriod
                && (existing.RemovalQueuedAt is null || now - existing.RemovalQueuedAt.Value >= RemovalRequeueCooldown))
            {
                existing.RemovalQueuedAt = now;
                outgoing.Add(new RemoveWorkspace(key));
                queuedCount++;
            }
            ops.Add(MartenOps.Store(existing));
        }

        if (unknownKeys.Count > 0 || prunedCount > 0)
        {
            log.LogInformation(
                "Orphaned workspace reconciliation complete: {ListedCount} listed, {UnknownCount} unknown, {NewCount} newly tracked, {QueuedCount} queued for removal, {PrunedCount} pruned",
                plan.ValidKeys.Count,
                unknownKeys.Count,
                insertedCount,
                queuedCount,
                prunedCount);
        }

        return (ops, outgoing);
    }

    private static bool IsLive(string key, ReconcileOrphanedWorkspacesPlan plan) =>
        plan.BoundWorkspaceKeys.Contains(key)
        || (WorkspaceKey.RoomOf(key) is { } roomId && plan.LiveRoomIds.Contains(roomId))
        || (WorkspaceKey.PersonOf(key) is { } personId && plan.LivePersonIds.Contains(personId))
        || (WorkspaceKey.IsMcp(key) && plan.LiveMcpKeys.Contains(key));
}
