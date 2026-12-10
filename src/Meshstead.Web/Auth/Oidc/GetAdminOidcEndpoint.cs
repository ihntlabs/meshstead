using Marten;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Auth.Oidc;

/// <summary>
/// Admin view of the org's OIDC SSO configuration. Never returns the raw or encrypted client secret.
/// </summary>
public sealed record OidcAdminView(
    bool Configured,
    bool Enabled,
    string ProviderDisplay,
    string IssuerUrl,
    string ClientId,
    bool ClientSecretSet,
    string? ClientSecretLast4,
    IReadOnlyList<string> Scopes,
    IReadOnlyList<string> AllowedEmailDomains,
    bool AutoProvisionUsers,
    string CallbackUrl,
    DateTimeOffset? UpdatedAt,
    bool SsoOnly = false,
    int UnlinkedActiveMemberCount = 0,
    int OidcOnlyMemberCount = 0);

public static class GetAdminOidcEndpoint
{
    public static Task<OidcProviderConfig?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<OidcProviderConfig>(caller.OrgId, ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/oidc")]
    public static async Task<OidcAdminView> Get(
        [NotBody] Person caller,
        [NotBody] OidcProviderConfig? config,
        IQuerySession session,
        IdentityDb db,
        PublicUrl publicUrl,
        CancellationToken ct)
    {
        var unlinkedActiveMemberCount = 0;
        var oidcOnlyMemberCount = 0;

        if (config is not null && !string.IsNullOrWhiteSpace(config.IssuerUrl))
        {
            var batch = session.CreateBatchQuery();
            var activePeopleTask = batch.Query<Person>()
                .Where(p => p.OrgId == caller.OrgId && p.DisabledAt == null)
                .Select(p => p.Id)
                .ToList();
            var linkedPeopleTask = batch.Query<ExternalLoginLink>()
                .Where(l => l.OrgId == caller.OrgId && l.Issuer == config.IssuerUrl)
                .Select(l => l.PersonId)
                .ToList();
            await batch.Execute(ct);

            var activeIds = (await activePeopleTask).ToHashSet();
            var linkedIds = (await linkedPeopleTask).ToHashSet();
            unlinkedActiveMemberCount = activeIds.Count(id => !linkedIds.Contains(id));

            var linkedActiveIds = activeIds.Where(linkedIds.Contains).ToArray();
            if (linkedActiveIds.Length > 0)
            {
                var withLocalAuth = (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
                        db.Users
                            .Where(u => linkedActiveIds.Contains(u.Id) && (u.PasswordHash != null || db.UserPasskeys.Any(k => k.UserId == u.Id)))
                            .Select(u => u.Id),
                        ct))
                    .ToHashSet();
                oidcOnlyMemberCount = linkedActiveIds.Count(id => !withLocalAuth.Contains(id));
            }
        }

        return config is null
            ? new OidcAdminView(
                Configured: false,
                Enabled: false,
                ProviderDisplay: "Single sign-on",
                IssuerUrl: "",
                ClientId: "",
                ClientSecretSet: false,
                ClientSecretLast4: null,
                Scopes: ["openid", "profile", "email"],
                AllowedEmailDomains: [],
                AutoProvisionUsers: false,
                CallbackUrl: OidcHelpers.CallbackUrl(publicUrl),
                UpdatedAt: null,
                SsoOnly: false,
                UnlinkedActiveMemberCount: 0,
                OidcOnlyMemberCount: 0)
            : new OidcAdminView(
                Configured: true,
                Enabled: config.Enabled,
                ProviderDisplay: string.IsNullOrWhiteSpace(config.DisplayName) ? "Single sign-on" : config.DisplayName,
                IssuerUrl: config.IssuerUrl,
                ClientId: config.ClientId,
                ClientSecretSet: !string.IsNullOrEmpty(config.EncryptedClientSecret),
                ClientSecretLast4: config.ClientSecretLast4,
                Scopes: config.Scopes,
                AllowedEmailDomains: config.AllowedEmailDomains,
                AutoProvisionUsers: config.AutoProvisionUsers,
                CallbackUrl: OidcHelpers.CallbackUrl(publicUrl),
                UpdatedAt: config.UpdatedAt,
                SsoOnly: config.IsEffectiveSsoOnly,
                UnlinkedActiveMemberCount: unlinkedActiveMemberCount,
                OidcOnlyMemberCount: oidcOnlyMemberCount);
    }
}
