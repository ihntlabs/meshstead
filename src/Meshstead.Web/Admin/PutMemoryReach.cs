using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

/// <summary>
/// The org's memory reach: <paramref name="Everyone"/> true is "Everyone here", false "Where it was said". Nullable so that a body that
/// does not say is told apart from false (<see cref="PutMemoryReachEndpoint.Validate"/>).
/// </summary>
public sealed record MemoryReach(bool? Everyone);

/// <summary>The memory reach as stored, for the admin page.</summary>
public sealed record MemoryReachView(bool Everyone);

public static class PutMemoryReachEndpoint
{
    public static async Task<Organization> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        await session.LoadAsync<Organization>(caller.OrgId, ct)
        ?? throw new InvalidOperationException("The caller's org does not exist.");

    public static ProblemDetails Validate(MemoryReach? setting) =>
        setting?.Everyone is null ? Refusals.BadRequest("Say whether memory reaches everyone here.") : WolverineContinue.NoProblems;

    /// <summary>
    /// Sets the org's memory reach, in the endpoint's one commit. A change leaves one <see cref="OrgAudit"/> row (who and when, ids only);
    /// setting it to what it is changes nothing. The next step of every turn reads it fresh (the org snapshot). Admin only. 204.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/memory-reach"), EmptyResponse]
    public static (Store<Organization>, IStorageAction<OrgAudit>) Put(MemoryReach setting, [NotBody] Organization org, [NotBody] Person caller,
        TimeProvider clock)
    {
        var everyone = setting.Everyone!.Value;
        var changed = org.MemoryReachEveryone != everyone;
        org.MemoryReachEveryone = everyone;
        return (Storage.Store(org), changed
            ? Storage.Insert(OrgAudit.Of(org.Id, everyone ? OrgAuditKind.MemoryReachEveryone : OrgAuditKind.MemoryReachSaid, caller.Id, clock.GetUtcNow()))
            : Storage.Nothing<OrgAudit>());
    }
}

public static class GetMemoryReachEndpoint
{
    /// <summary>The org's memory reach. Admin only.</summary>
    [Authorize(Policy = Policies.Admin)]
    [NonTransactional]
    [WolverineGet("/api/admin/memory-reach")]
    public static async Task<MemoryReachView> Get([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        new((await session.LoadAsync<Organization>(caller.OrgId, ct))?.MemoryReachEveryone == true);
}
