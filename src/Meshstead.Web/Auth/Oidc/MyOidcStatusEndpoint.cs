using Marten;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Identity;
using Wolverine.Http;

namespace Meshstead.Web.Auth.Oidc;

public sealed record MyOidcStatus(
    bool ProviderEnabled,
    string? ProviderDisplayName,
    bool Linked,
    string? Email,
    string? DisplayName,
    DateTimeOffset? LinkedAt,
    bool CanUnlink);

public static class MyOidcStatusEndpoint
{
    [WolverineGet("/api/me/oidc")]
    public static async Task<MyOidcStatus> Get(
        [NotBody] Person caller,
        IQuerySession session,
        UserManager<MeshsteadUser> users,
        CancellationToken ct)
    {
        var config = await session.LoadAsync<OidcProviderConfig>(caller.OrgId, ct);
        var enabled = config is not null && config.IsEffectiveEnabled;
        var providerName = enabled
            ? (string.IsNullOrWhiteSpace(config!.DisplayName) ? "Single sign-on" : config.DisplayName)
            : null;

        var link = await session.Query<ExternalLoginLink>()
            .FirstOrDefaultAsync(l => l.OrgId == caller.OrgId && l.PersonId == caller.Id, ct);

        if (link is null)
            return new MyOidcStatus(enabled, providerName, false, null, null, null, false);

        var login = await users.FindByIdAsync(caller.Id.ToString());
        var passkeyCount = login is null ? 0 : (await users.GetPasskeysAsync(login)).Count;
        var canUnlink = SignInMethods.CanUnlinkOidc(login, passkeyCount, link, config);
        return new MyOidcStatus(enabled, providerName, true, link.Email, link.DisplayName, link.LinkedAt, canUnlink);
    }
}
