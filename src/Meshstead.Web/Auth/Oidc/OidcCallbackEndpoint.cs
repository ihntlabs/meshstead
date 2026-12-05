using Marten;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Auth.Oidc;

public static class OidcCallbackEndpoint
{
    public const string InvalidStateTitle = "Sign-in state is missing, invalid, or expired.";
    public const string ProviderErrorTitle = "Single sign-on was cancelled or failed at the provider.";
    public const string TokenValidationFailedTitle = "Could not verify the sign-in token from the provider.";
    public const string DomainNotAllowedTitle = "Your email domain is not allowed to sign in here.";
    public const string NotProvisionedTitle = "No account is linked to this sign-in. Ask an admin for an invite.";
    public const string AlreadyLinkedElsewhereTitle = "This external account is already linked to another person.";

    public static async Task<(OidcFlowState? Flow, OidcProviderConfig? Config)> LoadAsync(
        string? state,
        IQuerySession session,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(state))
            return (null, null);

        var flow = await session.LoadAsync<OidcFlowState>(state, ct);
        if (flow is null)
            return (null, null);

        var config = await session.LoadAsync<OidcProviderConfig>(flow.OrgId, ct);
        return (flow, config);
    }

    public static ProblemDetails Validate(
        string? code,
        string? error,
        [NotBody] OidcFlowState? flow,
        [NotBody] OidcProviderConfig? config,
        TimeProvider clock)
    {
        if (!string.IsNullOrWhiteSpace(error))
            return Refusals.BadRequest(ProviderErrorTitle);

        if (flow is null || flow.ExpiresAt <= clock.GetUtcNow())
            return Refusals.BadRequest(InvalidStateTitle);

        if (string.IsNullOrWhiteSpace(code))
            return Refusals.BadRequest(InvalidStateTitle);

        if (config is null || !config.Enabled || string.IsNullOrWhiteSpace(config.IssuerUrl) || string.IsNullOrWhiteSpace(config.ClientId))
            return new ProblemDetails { Status = StatusCodes.Status404NotFound, Title = OidcStartEndpoint.NotConfiguredTitle };

        return WolverineContinue.NoProblems;
    }

    [AllowAnonymous]
    [WolverineGet("/api/auth/oidc/callback")]
    public static async Task<IResult> Get(
        string? code,
        string? state,
        [NotBody] OidcFlowState? flow,
        [NotBody] OidcProviderConfig? config,
        OidcClient oidcClient,
        ISecretProtector protector,
        PublicUrl publicUrl,
        IDocumentStore store,
        UserManager<MeshsteadUser> users,
        SignInManager<MeshsteadUser> signIn,
        TimeProvider clock,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();

        // Consume flow state immediately so it cannot be replayed.
        await using (var deleteSession = store.LightweightSession())
        {
            deleteSession.Delete(flow!);
            await deleteSession.SaveChangesAsync(ct);
        }

        OidcIdTokenClaims claims;
        try
        {
            var clientSecret = OidcHelpers.UnprotectSecret(config!, protector);
            claims = await oidcClient.ExchangeCodeAndValidateAsync(
                config!.IssuerUrl,
                config.ClientId,
                clientSecret,
                code!,
                OidcHelpers.CallbackUrl(publicUrl),
                flow!.CodeVerifier,
                flow.Nonce,
                ct);
        }
        catch (OidcTokenValidationException)
        {
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: TokenValidationFailedTitle);
        }

        if (!OidcHelpers.IsEmailDomainAllowed(claims.Email, config!.AllowedEmailDomains))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: DomainNotAllowedTitle);

        await using var querySession = store.QuerySession();
        var existingLink = await querySession.Query<ExternalLoginLink>()
            .FirstOrDefaultAsync(l => l.OrgId == config.OrgId && l.Issuer == claims.Issuer && l.Subject == claims.Subject, ct);

        if (flow!.LinkPersonId is { } linkPersonId)
        {
            if (existingLink is not null && existingLink.PersonId != linkPersonId)
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: AlreadyLinkedElsewhereTitle);

            if (existingLink is null)
            {
                await using var writeSession = store.LightweightSession();
                writeSession.Insert(new ExternalLoginLink
                {
                    Id = Guid.NewGuid(),
                    OrgId = config.OrgId,
                    PersonId = linkPersonId,
                    Issuer = claims.Issuer,
                    Subject = claims.Subject,
                    Email = claims.Email,
                    DisplayName = claims.Name ?? claims.Email,
                    LinkedAt = now,
                });
                await writeSession.SaveChangesAsync(ct);
            }

            var returnUrl = OidcHelpers.IsSafeLocalReturnUrl(flow.ReturnUrl) ? flow.ReturnUrl : "/settings/sign-in";
            return Results.Redirect(returnUrl);
        }

        MeshsteadUser? user = null;
        if (existingLink is not null)
        {
            user = await users.FindByIdAsync(existingLink.PersonId.ToString());
        }
        else if (config.AutoProvisionUsers)
        {
            var (_, createdUser, _) = await OidcHelpers.ProvisionUserAsync(store, users, config.OrgId, claims.Issuer, claims, now, ct);
            user = createdUser;
        }
        else
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: NotProvisionedTitle);
        }

        if (user is null)
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: NotProvisionedTitle);

        await OidcHelpers.SignInWithOidcAsync(user, signIn, clock);
        var target = OidcHelpers.IsSafeLocalReturnUrl(flow.ReturnUrl) ? flow.ReturnUrl : "/";
        return Results.Redirect(target);
    }
}
