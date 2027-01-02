using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Meshstead.Auth;
using Meshstead.Identity;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public sealed record AskInvite(string InviteCode);

/// <summary>
/// What the register page needs to know about an invite: whom it is for, whether their login already has a chosen sign-in name (then
/// the page asks only for a password, and shows that name as <see cref="Name"/>, so a person who forgot it as well as the password
/// learns it here; null when they have none), and, when it has none, a name to offer from their display name ("" when nothing valid is
/// left). The name goes only to someone holding a usable invite for that person, who is about to sign in with it.
/// </summary>
public sealed record InviteInfo(
    string DisplayName,
    bool HasName,
    string Suggested,
    string? Name = null,
    bool SsoOnly = false,
    bool IsRecovery = false,
    bool HasEmail = false,
    bool TotpEnabled = false);

public static class InviteInfoEndpoint
{
    /// <summary>The invite the code names, if it can still be used; otherwise the 403 <see cref="Invites.InvalidInvite"/>.</summary>
    public static Task<(ProblemDetails, UsableInvite?)> LoadAsync(AskInvite cmd, IQuerySession session, TimeProvider clock, CancellationToken ct) =>
        Invites.GateAsync(session, cmd.InviteCode, clock.GetUtcNow(), ct);

    /// <summary>The invited person's display name, their sign-in name when they have one, and a suggested one when they do not. Anonymous: the code says who.</summary>
    [AllowAnonymous]
    [EnableRateLimiting(PasswordRateLimit.InvitePolicy)]
    [WolverinePost("/api/auth/invite")]
    public static async Task<InviteInfo> Post(AskInvite cmd, [NotBody] UsableInvite invite, UserManager<MeshsteadUser> users, IQuerySession session, CancellationToken ct)
    {
        var person = invite.Person;
        var batch = session.CreateBatchQuery();
        var configRead = batch.Load<OidcProviderConfig>(person.OrgId);
        var totpRead = batch.Load<UserTotp>(person.Id);
        await batch.Execute(ct);

        var config = await configRead;
        var totp = await totpRead;
        var ssoOnly = config?.IsEffectiveSsoOnly == true;
        var isRecovery = invite.Invite.IsRecovery;
        var hasEmail = !string.IsNullOrWhiteSpace(person.Email);
        var totpEnabled = totp is { Enabled: true };

        var login = await users.FindByIdAsync(person.Id.ToString());
        if (login is not null && SignInRules.HasChosenName(login))
            return new InviteInfo(person.DisplayName, true, "", login.UserName, ssoOnly, isRecovery, hasEmail, totpEnabled);

        var suggested = SignInRules.Suggest(person.DisplayName);
        return new InviteInfo(person.DisplayName, false, SignInRules.NameProblem(suggested) is null ? suggested : "", SsoOnly: ssoOnly, IsRecovery: isRecovery, HasEmail: hasEmail, TotpEnabled: totpEnabled);
    }
}
