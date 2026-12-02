using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record InviteIssued(Guid PersonId, string InviteCode);

public static class ReissueInviteEndpoint
{
    /// <summary>
    /// Refuses with the fixed 404 (<see cref="Refusals.NotFound"/>) for a person who does not exist or belongs to another org (not
    /// told apart).
    /// </summary>
    public static async Task<ProblemDetails> ValidateAsync(Guid id, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var person = await session.LoadAsync<Person>(id, ct);
        return person is not null && person.OrgId == caller.OrgId ? WolverineContinue.NoProblems : Refusals.NotFound();
    }

    /// <summary>
    /// Issues a fresh invite and withdraws any unused ones in the endpoint's one commit, so a lost link stops working.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/people/{id}/invite")]
    public static (InviteIssued, IMartenOp, Insert<Invite>) Post(Guid id, TimeProvider clock)
    {
        var invite = Invite.Issue(id, clock.GetUtcNow());
        return (new InviteIssued(id, invite.Id),
            MartenOps.DeleteWhere<Invite>(i => i.PersonId == id && i.UsedAt == null),
            Storage.Insert(invite));
    }
}
