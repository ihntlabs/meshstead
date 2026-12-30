using Marten;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Identity;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

/// <summary>
/// How the caller signs in, for Settings → Sign-in: their chosen sign-in name (null while they have none), whether their login has a
/// passkey and a password, a name to offer from their display name ("" when nothing valid is left), whether the current sign-in
/// is within <see cref="SignIns.RecentWindow"/>, and whether password removal / SSO-only applies.
/// </summary>
public sealed record MySignInInfo(
    string? Name,
    bool Passkey,
    bool Password,
    string Suggested,
    bool RecentSignIn = false,
    int PasskeyCount = 0,
    bool CanRemovePassword = false,
    bool SsoOnly = false,
    bool TotpEnabled = false,
    int TotpRecoveryCodesRemaining = 0,
    DateTimeOffset? TotpEnabledAt = null);

public static class MySignInEndpoint
{
    /// <summary>How the caller signs in (<see cref="MySignInInfo"/>). Only the caller's own login, from the principal.</summary>
    [WolverineGet("/api/me/sign-in")]
    public static async Task<MySignInInfo> Get(
        [NotBody] Person caller,
        UserManager<MeshsteadUser> users,
        IQuerySession session,
        HttpContext context,
        TimeProvider clock,
        CancellationToken ct)
    {
        var login = await users.FindByIdAsync(caller.Id.ToString());
        var passkeyCount = login is not null ? (await users.GetPasskeysAsync(login)).Count : 0;
        var passkey = passkeyCount > 0;
        var password = login?.PasswordHash is not null;
        var recent = SignIns.SignedInRecently(context, clock);

        var batch = session.CreateBatchQuery();
        var configRead = batch.Load<OidcProviderConfig>(caller.OrgId);
        var linkRead = batch.Query<ExternalLoginLink>()
            .FirstOrDefault(l => l.OrgId == caller.OrgId && l.PersonId == caller.Id);
        var totpRead = batch.Load<UserTotp>(caller.Id);
        await batch.Execute(ct);

        var config = await configRead;
        var link = await linkRead;
        var totp = await totpRead;
        var canRemovePassword = SignInMethods.CanRemovePassword(login, passkeyCount, link, config);
        var ssoOnly = config?.IsEffectiveSsoOnly == true;
        var totpEnabled = totp is { Enabled: true };
        var recoveryRemaining = totpEnabled ? totp!.RecoveryCodes.Count : 0;
        var totpEnabledAt = totpEnabled ? totp!.EnabledAt : null;

        if (login is not null && SignInRules.HasChosenName(login))
            return new MySignInInfo(login.UserName, passkey, password, "", recent, passkeyCount, canRemovePassword, ssoOnly, totpEnabled, recoveryRemaining, totpEnabledAt);

        var suggested = SignInRules.Suggest(caller.DisplayName);
        var validSuggested = SignInRules.NameProblem(suggested) is null ? suggested : "";
        return new MySignInInfo(null, passkey, password, validSuggested, recent, passkeyCount, canRemovePassword, ssoOnly, totpEnabled, recoveryRemaining, totpEnabledAt);
    }
}
