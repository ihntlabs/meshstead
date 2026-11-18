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
    /// Nothing else is kept of it, and nothing waits: the connector reads the list at each request (no connection is reused), so a
    /// connection that used it is refused at its very next one. 204, or the fixed 404 (<see cref="Validate"/>). No route adds an entry
    /// here: the connect card does (Milestone H, Task T5).
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/network/{destinationId}"), EmptyResponse]
    public static (Delete<InternalDestination>, Insert<DestinationAudit>) Delete([Entity("destinationId", Required = false)] InternalDestination destination,
        [NotBody] Person caller, TimeProvider clock) =>
        (Storage.Delete(destination), Storage.Insert(DestinationAudit.Of(destination.OrgId, DestinationAuditKind.Removed, caller.Id, destination.Host, destination.Port, clock.GetUtcNow())));
}
