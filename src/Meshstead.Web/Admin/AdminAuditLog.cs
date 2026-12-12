using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// Unified admin audit log row spanning organization, room, agent, and network destination events.
/// Carries IDs, enum kinds, and configuration metadata (agent ID, host, port) only — never user content.
/// </summary>
public sealed record AuditLogRow(
    Guid Id,
    string Category,
    string Kind,
    Guid Actor,
    Guid? Subject,
    Guid? RoomId,
    Guid? JobId,
    string? AgentId,
    string? Host,
    int? Port,
    DateTimeOffset At);

public static class AdminAuditLogEndpoint
{
    public const int DefaultLimit = 200;
    public const int MaxLimit = 500;

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/audit-log")]
    public static async Task<IReadOnlyList<AuditLogRow>> Get(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct,
        string? category = "all",
        int limit = DefaultLimit)
    {
        limit = Math.Clamp(limit, 1, MaxLimit);
        var normalized = (category ?? "all").Trim().ToLowerInvariant();
        var includeAll = normalized is "" or "all";
        var includeOrg = includeAll || normalized == "org";
        var includeRoom = includeAll || normalized == "room";
        var includeAgent = includeAll || normalized == "agent";
        var includeNetwork = includeAll || normalized == "network";

        var batch = session.CreateBatchQuery();
        var orgTask = includeOrg
            ? batch.Query<OrgAudit>().Where(a => a.OrgId == caller.OrgId).OrderByDescending(a => a.At).Take(limit).ToList()
            : null;
        var roomTask = includeRoom
            ? batch.Query<RoomAudit>().Where(a => a.OrgId == caller.OrgId).OrderByDescending(a => a.At).Take(limit).ToList()
            : null;
        var agentTask = includeAgent
            ? batch.Query<AgentAudit>().Where(a => a.OrgId == caller.OrgId).OrderByDescending(a => a.At).Take(limit).ToList()
            : null;
        var networkTask = includeNetwork
            ? batch.Query<DestinationAudit>().Where(a => a.OrgId == caller.OrgId).OrderByDescending(a => a.At).Take(limit).ToList()
            : null;
        await batch.Execute(ct);

        var rows = new List<AuditLogRow>();
        if (orgTask is not null)
        {
            foreach (var a in await orgTask)
                rows.Add(new AuditLogRow(a.Id, "org", a.Kind.ToString(), a.Actor, a.Subject, null, a.JobId, null, null, null, a.At));
        }
        if (roomTask is not null)
        {
            foreach (var a in await roomTask)
                rows.Add(new AuditLogRow(a.Id, "room", a.Kind.ToString(), a.Actor, a.Subject, a.RoomId, null, null, null, null, a.At));
        }
        if (agentTask is not null)
        {
            foreach (var a in await agentTask)
                rows.Add(new AuditLogRow(a.Id, "agent", a.Kind.ToString(), a.Actor, null, null, null, a.AgentId, null, null, a.At));
        }
        if (networkTask is not null)
        {
            foreach (var a in await networkTask)
                rows.Add(new AuditLogRow(a.Id, "network", a.Kind.ToString(), a.Actor, null, null, null, null, a.Host, a.Port, a.At));
        }

        return [.. rows.OrderByDescending(r => r.At).Take(limit)];
    }
}
