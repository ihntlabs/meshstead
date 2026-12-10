using Meshstead.Auth;
using Meshstead.Identity;

namespace Meshstead.Web.Auth;

/// <summary>
/// Single source of truth for which sign-in methods remain usable for a person, shared across Settings read models
/// and all credential-removal guards so passkey, password, and OIDC unlink cannot leave an account locked out.
/// </summary>
public static class SignInMethods
{
    public static bool HasUsableOidc(ExternalLoginLink? link, OidcProviderConfig? config) =>
        config is { IsEffectiveEnabled: true }
        && link is not null
        && string.Equals(link.Issuer, config.IssuerUrl, StringComparison.Ordinal);

    public static bool HasUsableMethod(bool hasPassword, int passkeyCount, bool hasUsableOidc, bool ssoOnly) =>
        hasUsableOidc || (!ssoOnly && (hasPassword || passkeyCount > 0));

    public static bool CanRemovePasskey(MeshsteadUser? login, int passkeyCount, ExternalLoginLink? link, OidcProviderConfig? config) =>
        HasUsableMethod(
            hasPassword: login?.PasswordHash is not null,
            passkeyCount: Math.Max(0, passkeyCount - 1),
            hasUsableOidc: HasUsableOidc(link, config),
            ssoOnly: config?.IsEffectiveSsoOnly == true);

    public static bool CanRemovePassword(MeshsteadUser? login, int passkeyCount, ExternalLoginLink? link, OidcProviderConfig? config) =>
        login?.PasswordHash is not null
        && HasUsableMethod(
            hasPassword: false,
            passkeyCount: passkeyCount,
            hasUsableOidc: HasUsableOidc(link, config),
            ssoOnly: config?.IsEffectiveSsoOnly == true);

    public static bool CanUnlinkOidc(MeshsteadUser? login, int passkeyCount, ExternalLoginLink? link, OidcProviderConfig? config) =>
        link is not null
        && HasUsableMethod(
            hasPassword: login?.PasswordHash is not null,
            passkeyCount: passkeyCount,
            hasUsableOidc: false,
            ssoOnly: config?.IsEffectiveSsoOnly == true);
}
