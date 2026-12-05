using Marten;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Auth.Oidc;

public sealed record OidcPublicStatus(bool Enabled, string? DisplayName);

public static class OidcStatusEndpoint
{
    [AllowAnonymous]
    [WolverineGet("/api/auth/oidc/status")]
    public static async Task<OidcPublicStatus> Get(IQuerySession session, CancellationToken ct)
    {
        var (_, config) = await OidcHelpers.LoadOrgConfigAsync(session, ct);
        if (config is null || !config.Enabled || string.IsNullOrWhiteSpace(config.IssuerUrl) || string.IsNullOrWhiteSpace(config.ClientId))
            return new OidcPublicStatus(false, null);

        return new OidcPublicStatus(true, string.IsNullOrWhiteSpace(config.DisplayName) ? "Single sign-on" : config.DisplayName);
    }
}
