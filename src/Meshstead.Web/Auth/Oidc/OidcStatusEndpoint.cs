using Marten;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Auth.Oidc;

public sealed record OidcPublicStatus(bool Enabled, string? DisplayName, bool SsoOnly = false);

public static class OidcStatusEndpoint
{
    [AllowAnonymous]
    [WolverineGet("/api/auth/oidc/status")]
    public static async Task<OidcPublicStatus> Get(IQuerySession session, CancellationToken ct)
    {
        var (_, config) = await OidcHelpers.LoadOrgConfigAsync(session, ct);
        if (config is null || !config.IsEffectiveEnabled)
            return new OidcPublicStatus(false, null, SsoOnly: false);

        return new OidcPublicStatus(
            true,
            string.IsNullOrWhiteSpace(config.DisplayName) ? "Single sign-on" : config.DisplayName,
            config.IsEffectiveSsoOnly);
    }
}
