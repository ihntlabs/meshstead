using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Porchlight.Circles;
using Porchlight.Web.Auth;
using Wolverine.Http;

namespace Porchlight.Web.Admin;

public sealed record InviteIssued(Guid PersonId, string InviteCode);

public static class ReissueInviteEndpoint
{
    /// <summary>Issues a fresh invite and withdraws any unused ones, so a lost link stops working.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/people/{id}/invite")]
    public static async Task<InviteIssued?> Post(Guid id, ClaimsPrincipal user, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var person = await session.LoadAsync<Person>(id, ct);
        if (person is null || person.CircleId != caller.CircleId) return null;

        session.DeleteWhere<Invite>(i => i.PersonId == id && i.UsedAt == null);
        var invite = Invite.Issue(id, clock.GetUtcNow());
        session.Insert(invite);
        return new InviteIssued(id, invite.Id);
    }
}
