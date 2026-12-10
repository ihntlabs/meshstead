using Marten;
using Meshstead.Auth;
using Meshstead.Web.Auth.Oidc;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

/// <summary>
/// Enforces SSO-only mode across local authentication routes (password and passkey sign-in, non-recovery registration,
/// and adding/changing/reverifying local credentials). Returns 403 when the org's OIDC config has <see cref="OidcProviderConfig.IsEffectiveSsoOnly"/>.
/// </summary>
public static class LocalAuthGate
{
    public static async Task<ProblemDetails> CheckAsync(IQuerySession session, Guid? orgId, CancellationToken ct)
    {
        OidcProviderConfig? config;
        if (orgId is { } id)
            config = await session.LoadAsync<OidcProviderConfig>(id, ct);
        else
            (_, config) = await OidcHelpers.LoadOrgConfigAsync(session, ct);

        return config is { IsEffectiveSsoOnly: true }
            ? new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = SignInRules.SsoOnlyTitle }
            : WolverineContinue.NoProblems;
    }
}
