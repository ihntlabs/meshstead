using Marten;
using Wolverine.Marten;

namespace Meshstead.Agents;

/// <summary>
/// Sole reader and write-op builder for <see cref="ExternalAgentSession"/> documents (enforced by <c>ReadPathTests</c>),
/// scoping lookups by organization, owner, thread, agent, and device.
/// </summary>
public sealed class ExternalAgentSessionStore(IQuerySession session)
{
    public const string UniqueIndex = "uidx_external_agent_session_thread_agent_device";

    public Task<ExternalAgentSession?> GetAsync(
        Guid orgId,
        Guid threadId,
        string agentId,
        Guid deviceId,
        CancellationToken ct) =>
        session.Query<ExternalAgentSession>()
            .FirstOrDefaultAsync(
                s => s.OrgId == orgId && s.ThreadId == threadId && s.AgentId == agentId && s.DeviceId == deviceId,
                ct);

    public async Task<IReadOnlyList<ExternalAgentSession>> ListByDeviceAsync(
        Guid orgId,
        Guid deviceId,
        CancellationToken ct)
    {
        var list = await session.Query<ExternalAgentSession>()
            .Where(s => s.OrgId == orgId && s.DeviceId == deviceId)
            .OrderByDescending(s => s.UpdatedAt)
            .ToListAsync(ct);
        return list;
    }

    public async Task<IReadOnlyList<ExternalAgentSession>> ListByOwnerAsync(
        Guid orgId,
        Guid ownerPersonId,
        CancellationToken ct)
    {
        var list = await session.Query<ExternalAgentSession>()
            .Where(s => s.OrgId == orgId && s.OwnerPersonId == ownerPersonId)
            .OrderByDescending(s => s.UpdatedAt)
            .ToListAsync(ct);
        return list;
    }

    public async Task<IReadOnlyList<ExternalAgentSession>> ListByOrgAsync(
        Guid orgId,
        CancellationToken ct)
    {
        var list = await session.Query<ExternalAgentSession>()
            .Where(s => s.OrgId == orgId)
            .OrderByDescending(s => s.UpdatedAt)
            .ToListAsync(ct);
        return list;
    }

    /// <summary>
    /// Builds an insert-or-update <see cref="IMartenOp"/> preserving <see cref="ExternalAgentSession.Id"/>,
    /// <see cref="ExternalAgentSession.Version"/>, and <see cref="ExternalAgentSession.CreatedAt"/> when a session
    /// already exists for <c>(OrgId, ThreadId, AgentId, DeviceId)</c>.
    /// </summary>
    public static async Task<IMartenOp> SaveOpAsync(
        IQuerySession query,
        ExternalAgentSession incoming,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        var earlier = await query.Query<ExternalAgentSession>()
            .FirstOrDefaultAsync(
                s => s.OrgId == incoming.OrgId
                    && s.ThreadId == incoming.ThreadId
                    && s.AgentId == incoming.AgentId
                    && s.DeviceId == incoming.DeviceId,
                ct);

        if (earlier is not null)
        {
            incoming.Id = earlier.Id;
            incoming.Version = earlier.Version;
            incoming.CreatedAt = earlier.CreatedAt;
            return MartenOps.Update(incoming);
        }

        if (incoming.Id == Guid.Empty)
            incoming.Id = Guid.NewGuid();

        return MartenOps.Insert(incoming);
    }

    public static IReadOnlyList<IMartenOp> DeleteOps(IEnumerable<ExternalAgentSession> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        return [.. sessions.Select(s => MartenOps.Delete<ExternalAgentSession>(s.Id))];
    }

    /// <summary>Deletes all persisted external agent sessions scoped to <paramref name="threadId"/>.</summary>
    public static void EraseThread(IDocumentSession session, Guid threadId) =>
        session.DeleteWhere<ExternalAgentSession>(s => s.ThreadId == threadId);
}

/// <summary>Marten-backed <see cref="IExternalAgentSessionAccess"/> delegating all queries and writes to <see cref="ExternalAgentSessionStore"/>.</summary>
public sealed class StoreExternalAgentSessionAccess(IDocumentStore store) : IExternalAgentSessionAccess
{
    public async Task<ExternalAgentSession?> GetAsync(
        Guid orgId,
        Guid threadId,
        string agentId,
        Guid deviceId,
        CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await new ExternalAgentSessionStore(q).GetAsync(orgId, threadId, agentId, deviceId, ct);
    }

    public async Task SaveAsync(ExternalAgentSession incoming, CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        var op = await ExternalAgentSessionStore.SaveOpAsync(session, incoming, ct);
        op.Execute(session);
        await session.SaveChangesAsync(ct);
    }
}
