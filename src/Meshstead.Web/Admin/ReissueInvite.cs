using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record InviteIssued(Guid PersonId, string InviteCode);

public static class ReissueInviteEndpoint
{
    /// <summary>
    /// Issues a fresh invite and withdraws any unused ones, so a lost link stops working. An empty 404 (a null answer) for a person
    /// who does not exist or is another org's (not told apart). The caller is the caller middleware's (<c>[NotBody] Person caller</c>);
    /// the person is still loaded here and its 404 still empty (plan 2026-11-16: this file gets only the caller in Task 1.3; Task 2.4
    /// moves the load to <c>[Entity]</c>).
    /// </summary>
    // Idiom deviation: the person is still loaded by hand, refused with an empty 404 (a null answer), and the invites written through
    // the session (plan 2026-11-16, Task 1.3: this file gets only the caller here); Task 2.4 moves the load to [Entity] with a Validate
    // for the other org and returns the writes as storage actions.
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/people/{id}/invite")]
    public static async Task<InviteIssued?> Post(Guid id, [NotBody] Person caller, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var person = await session.LoadAsync<Person>(id, ct);
        if (person is null || person.OrgId != caller.OrgId) return null;

        session.DeleteWhere<Invite>(i => i.PersonId == id && i.UsedAt == null);
        var invite = Invite.Issue(id, clock.GetUtcNow());
        session.Insert(invite);
        return new InviteIssued(id, invite.Id);
    }
}
