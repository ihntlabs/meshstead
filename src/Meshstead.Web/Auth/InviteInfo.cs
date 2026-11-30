using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Identity;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public sealed record AskInvite(string InviteCode);

/// <summary>
/// What the register page needs to know about an invite: whom it is for, whether their login already has a chosen sign-in name (then
/// the page asks only for a password), and, when it has none, a name to offer from their display name ("" when nothing valid is left).
/// </summary>
public sealed record InviteInfo(string DisplayName, bool HasName, string Suggested);

public static class InviteInfoEndpoint
{
    /// <summary>The invite the code names, if it can still be used; otherwise the 403 <see cref="Invites.InvalidInvite"/>.</summary>
    public static Task<(ProblemDetails, UsableInvite?)> LoadAsync(AskInvite cmd, IQuerySession session, TimeProvider clock, CancellationToken ct) =>
        Invites.GateAsync(session, cmd.InviteCode, clock.GetUtcNow(), ct);

    /// <summary>The invited person's display name, whether they have a sign-in name, and a suggested one when they do not. Anonymous: the code says who.</summary>
    [AllowAnonymous]
    [WolverinePost("/api/auth/invite")]
    public static async Task<InviteInfo> Post(AskInvite cmd, [NotBody] UsableInvite invite, UserManager<MeshsteadUser> users)
    {
        var person = invite.Person;
        var login = await users.FindByIdAsync(person.Id.ToString());
        if (login is not null && SignInRules.HasChosenName(login))
            return new InviteInfo(person.DisplayName, true, "");

        var suggested = SignInRules.Suggest(person.DisplayName);
        return new InviteInfo(person.DisplayName, false, SignInRules.NameProblem(suggested) is null ? suggested : "");
    }
}
