using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// One admin act on the org's jobs as the audit list answers it: ids, the kind and the time, never a name. A copy of
/// <see cref="OrgAudit"/> that is the wire's own, so a field added to the stored document reaches no client until it is added here.
/// </summary>
public sealed record OrgAuditRow(Guid Id, OrgAuditKind Kind, Guid Actor, Guid? Subject, Guid? JobId, DateTimeOffset At)
{
    public static OrgAuditRow Of(OrgAudit a) => new(a.Id, a.Kind, a.Actor, a.Subject, a.JobId, a.At);
}

public static class AdminOrgAuditEndpoint
{
    /// <summary>
    /// The org's admin acts on its jobs, newest first, at most 200: ids only, never a name. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>).
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/org-audit")]
    public static async Task<IReadOnlyList<OrgAuditRow>> Get([NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var audits = await session.Query<OrgAudit>()
            .Where(a => a.OrgId == caller.OrgId)
            .OrderByDescending(a => a.At)
            .Take(200)
            .ToListAsync(ct);
        return [.. audits.Select(OrgAuditRow.Of)];
    }
}
