using Marten;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Auth.Oidc;

public static class UnlinkOidcEndpoint
{
    public const string NotLinkedTitle = "No single sign-on account is linked.";
    public const string LastLoginMethodTitle = "Add a password or passkey before unlinking single sign-on.";

    public static Task<ExternalLoginLink?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.Query<ExternalLoginLink>().FirstOrDefaultAsync(l => l.OrgId == caller.OrgId && l.PersonId == caller.Id, ct);

    public static async Task<ProblemDetails> ValidateAsync(
        [NotBody] Person caller,
        [NotBody] ExternalLoginLink? link,
        UserManager<MeshsteadUser> users)
    {
        if (link is null)
            return new ProblemDetails { Status = StatusCodes.Status404NotFound, Title = NotLinkedTitle };

        if (!await OidcHelpers.HasOtherLoginMethodAsync(users, caller.Id))
            return Refusals.Conflict(LastLoginMethodTitle);

        return WolverineContinue.NoProblems;
    }

    [WolverineDelete("/api/me/oidc/link"), EmptyResponse]
    public static IStorageAction<ExternalLoginLink> Delete([NotBody] ExternalLoginLink? link) =>
        link is null ? Storage.Nothing<ExternalLoginLink>() : Storage.Delete(link);
}
