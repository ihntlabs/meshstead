using Marten;
using Meshstead.Auth;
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
    DateTimeOffset? UpdatedAt);

public static class GetAdminOidcEndpoint
{
    public static Task<OidcProviderConfig?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<OidcProviderConfig>(caller.OrgId, ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/oidc")]
    public static OidcAdminView Get([NotBody] OidcProviderConfig? config, PublicUrl publicUrl) =>
        config is null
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
                UpdatedAt: null)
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
                UpdatedAt: config.UpdatedAt);
}
