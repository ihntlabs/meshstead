using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Orgs;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public static class RemoveNetworkDestinationEndpoint
{
    /// <summary>
    /// The entry must be in the caller's org: an id that names nothing and an id that names another org's entry are the same fixed 404
    /// (<see cref="Refusals.NotFound"/>, the same bytes), so the answer never says which ids exist. The entry is the optional load of the
    /// route's id on <see cref="Delete"/> (<c>[Entity(Required = false)]</c>): a required load would answer a miss with its own body, which
    /// another org's entry would not share. The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static ProblemDetails Validate([NotBody] InternalDestination? destination, [NotBody] Person caller) =>
        destination is not null && destination.OrgId == caller.OrgId ? WolverineContinue.NoProblems : Refusals.NotFound();

    /// <summary>
    /// An admin takes one internal destination of the org away. Entry and audit row go in the endpoint's one commit: a
    /// <see cref="DestinationAuditKind.Removed"/> row (who, which host and port, when), so the entry never goes without a record of it.
    /// What this proves is that, once it commits, <see cref="InternalDestinations.FindAsync"/> finds nothing at that host and port: a
    /// reader that asks at each request sees the removal at once. 204, or the fixed 404 (<see cref="Validate"/>). No route adds an entry
    /// here: the connect card does (Milestone H, Task T5).
    /// <para>
    /// Accepted: two removes of one entry that are in flight together each find it, each answer 204 and each leave a Removed row. The
    /// entry is gone once; a duplicate audit row is the only effect, and no secret or other person is involved.
    /// </para>
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/network/{destinationId}"), EmptyResponse]
    public static (Delete<InternalDestination>, Insert<DestinationAudit>) Delete([Entity("destinationId", Required = false)] InternalDestination? destination,
        [NotBody] Person caller, EgressWindows windows, TimeProvider clock)
    {
        // Validate has refused a null, so the load found the caller's own org's entry.
        var entry = destination!;
        windows.CutDestination(new OrgId(entry.OrgId), entry.Host, entry.Port);
        return (Storage.Delete(entry), Storage.Insert(DestinationAudit.Of(entry.OrgId, DestinationAuditKind.Removed, caller.Id, entry.Host, entry.Port, clock.GetUtcNow())));
    }
}
