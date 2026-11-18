using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

/// <summary>
/// The org's switch for workspace network: <paramref name="On"/> lets commands an agent runs in a private chat or a shared room reach
/// the internet (and turns it back on), false closes it. Nullable so that a body that does not say is told apart from "off"
/// (<see cref="PutWorkspaceNetworkEndpoint.Validate"/>).
/// </summary>
public sealed record NetworkSwitch(bool? On);

public static class PutWorkspaceNetworkEndpoint
{
    /// <summary>
    /// The caller's org, which the switch belongs to (the caller is the caller middleware's, <c>[NotBody] Person caller</c>). It always
    /// exists for a signed-in caller; were it gone, the request fails (a 500), as the jobs switch's does.
    /// </summary>
    public static async Task<Organization> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        await session.LoadAsync<Organization>(caller.OrgId, ct)
        ?? throw new InvalidOperationException("The caller's org does not exist.");

    /// <summary>
    /// A body that does not say which way is a 400 problem with a plain sentence: a missing value must never read as "off", which would
    /// cut every open connection (skill wolverine-http-fundamentals, "ProblemDetails as validation guards").
    /// </summary>
    public static ProblemDetails Validate(NetworkSwitch? setting) =>
        setting?.On is null ? Refusals.BadRequest("Say whether workspace network is on.") : WolverineContinue.NoProblems;

    /// <summary>
    /// Turns the org's workspace network on or off, stored in the endpoint's one commit (<see cref="Storage.Store{T}"/>). The stored
    /// field is the inverse, <see cref="Organization.WorkspaceNetworkOff"/>, so an org stored before it existed has network on. When the
    /// value changes it also leaves one <see cref="OrgAudit"/> row (who and when, ids only), and turning it off sends
    /// <see cref="WorkspaceNetworkTurnedOff"/> in the same commit, which cuts every open relay of the org. A request that sets it to what
    /// it already is changes nothing: no row, no cut. Admin only. 204.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/workspace-network"), EmptyResponse]
    public static (Store<Organization>, IStorageAction<OrgAudit>, OutgoingMessages) Put(
        NetworkSwitch setting, [NotBody] Organization org, [NotBody] Person caller, TimeProvider clock)
    {
        var off = !setting.On!.Value;
        var changed = org.WorkspaceNetworkOff != off;
        org.WorkspaceNetworkOff = off;
        OutgoingMessages cut = changed && off ? [new WorkspaceNetworkTurnedOff(org.Id)] : [];
        return (Storage.Store(org), changed
            ? Storage.Insert(OrgAudit.Of(org.Id, off ? OrgAuditKind.WorkspaceNetworkOff : OrgAuditKind.WorkspaceNetworkOn, caller.Id, clock.GetUtcNow()))
            : Storage.Nothing<OrgAudit>(), cut);
    }
}
