using Marten;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Auth.Oidc;

public static class OidcCallbackEndpoint
{
    public const string InvalidStateTitle = "Sign-in state is missing, invalid, or expired.";
    public const string ProviderErrorTitle = "Single sign-on was cancelled or failed at the provider.";
    public const string TokenValidationFailedTitle = "Could not verify the sign-in token from the provider.";
    public const string DomainNotAllowedTitle = "Your email domain is not allowed to sign in here.";
    public const string EmailNotVerifiedTitle = "Your email address must be verified by your identity provider.";
    public const string NotProvisionedTitle = "No account is linked to this sign-in. Ask an admin for an invite.";
    public const string AlreadyLinkedElsewhereTitle = "This external account is already linked to another person.";
    public const string AlreadyLinkedToAnotherIdentityTitle = "Your account is already linked to another external identity.";
    public const string LinkSessionMismatchTitle = "Sign in to your account before linking single sign-on.";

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
        HttpContext httpContext,
        TimeProvider clock)
    {
        if (!string.IsNullOrWhiteSpace(error))
        {
            OidcHelpers.VerifyAndClearCorrelationCookie(httpContext, "");
            return Refusals.BadRequest(ProviderErrorTitle);
        }

        if (flow is null || flow.ExpiresAt <= clock.GetUtcNow())
        {
            OidcHelpers.VerifyAndClearCorrelationCookie(httpContext, "");
            return Refusals.BadRequest(InvalidStateTitle);
        }

        if (!OidcHelpers.VerifyAndClearCorrelationCookie(httpContext, flow.CorrelationToken))
            return Refusals.BadRequest(InvalidStateTitle);

        if (flow.LinkPersonId is { } linkPersonId)
        {
            var currentPerson = httpContext.User.GetPersonId();
            if (currentPerson is null)
                return new ProblemDetails { Status = StatusCodes.Status401Unauthorized, Title = LinkSessionMismatchTitle };
            if (currentPerson.Value.Value != linkPersonId)
                return new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = LinkSessionMismatchTitle };
        }

        if (string.IsNullOrWhiteSpace(code))
            return Refusals.BadRequest(InvalidStateTitle);

        if (config is null || !config.Enabled || string.IsNullOrWhiteSpace(config.IssuerUrl) || string.IsNullOrWhiteSpace(config.ClientId))
            return new ProblemDetails { Status = StatusCodes.Status404NotFound, Title = OidcStartEndpoint.NotConfiguredTitle };

        return WolverineContinue.NoProblems;
    }

    [AllowAnonymous]
    [WolverineGet("/api/auth/oidc/callback")]
    public static async Task<(IResult, IEnumerable<IMartenOp>, OutgoingMessages)> Get(
        string? code,
        [NotBody] OidcFlowState? flow,
        [NotBody] OidcProviderConfig? config,
        OidcClient oidcClient,
        ISecretProtector protector,
        PublicUrl publicUrl,
        IDocumentStore store,
        IQuerySession querySession,
        UserManager<MeshsteadUser> users,
        SignInManager<MeshsteadUser> signIn,
        TimeProvider clock,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var emptyOps = Array.Empty<IMartenOp>();
        var emptyCascade = new OutgoingMessages();

        // Atomically consume flow state before exchanging the code so concurrent replays fail.
        if (!await OidcHelpers.ConsumeFlowStateAsync(store, flow!.Id, now, ct))
            return (Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: InvalidStateTitle), emptyOps, emptyCascade);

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
                flow.CodeVerifier,
                flow.Nonce,
                ct);
        }
        catch (OidcTokenValidationException)
        {
            return (Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: TokenValidationFailedTitle), emptyOps, emptyCascade);
        }

        if (config!.AllowedEmailDomains.Count > 0)
        {
            if (claims.EmailVerified == false)
                return (Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: EmailNotVerifiedTitle), emptyOps, emptyCascade);

            if (!OidcHelpers.IsEmailDomainAllowed(claims.Email, config.AllowedEmailDomains))
                return (Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: DomainNotAllowedTitle), emptyOps, emptyCascade);
        }

        var existingLink = await querySession.Query<ExternalLoginLink>()
            .FirstOrDefaultAsync(l => l.OrgId == config.OrgId && l.Issuer == claims.Issuer && l.Subject == claims.Subject, ct);

        if (flow.LinkPersonId is { } linkPersonId)
        {
            if (existingLink is not null && existingLink.PersonId != linkPersonId)
                return (Results.Problem(statusCode: StatusCodes.Status409Conflict, title: AlreadyLinkedElsewhereTitle), emptyOps, emptyCascade);

            var existingPersonLink = await querySession.Query<ExternalLoginLink>()
                .FirstOrDefaultAsync(l => l.OrgId == config.OrgId && l.PersonId == linkPersonId, ct);
            if (existingPersonLink is not null && (existingPersonLink.Issuer != claims.Issuer || existingPersonLink.Subject != claims.Subject))
                return (Results.Problem(statusCode: StatusCodes.Status409Conflict, title: AlreadyLinkedToAnotherIdentityTitle), emptyOps, emptyCascade);

            List<IMartenOp> linkOps = [];
            if (existingLink is null)
            {
                linkOps.Add(MartenOps.Insert(new ExternalLoginLink
                {
                    Id = Guid.NewGuid(),
                    OrgId = config.OrgId,
                    PersonId = linkPersonId,
                    Issuer = claims.Issuer,
                    Subject = claims.Subject,
                    Email = claims.Email,
                    DisplayName = claims.Name ?? claims.Email,
                    LinkedAt = now,
                }));
            }

            var returnUrl = OidcHelpers.IsSafeLocalReturnUrl(flow.ReturnUrl) ? flow.ReturnUrl : "/settings/sign-in";
            return (Results.Redirect(returnUrl), linkOps, emptyCascade);
        }

        MeshsteadUser? user = null;
        List<IMartenOp> ops = [];
        var cascade = emptyCascade;

        if (existingLink is not null)
        {
            var personExists = await querySession.Query<Person>()
                .AnyAsync(p => p.Id == existingLink.PersonId && p.OrgId == config.OrgId && p.DisabledAt == null, ct);
            if (!personExists)
                return (Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: NotProvisionedTitle), emptyOps, emptyCascade);

            user = await users.FindByIdAsync(existingLink.PersonId.ToString());
            if (user is null || !await signIn.CanSignInAsync(user))
                return (Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: NotProvisionedTitle), emptyOps, emptyCascade);
        }
        else if (config.AutoProvisionUsers)
        {
            (user, ops, cascade) = await OidcHelpers.PrepareProvisionUserAsync(
                querySession, users, config.OrgId, claims.Issuer, claims, now, ct);
        }
        else
        {
            return (Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: NotProvisionedTitle), emptyOps, emptyCascade);
        }

        await OidcHelpers.SyncGroupsAsync(querySession, config.OrgId, user.PersonId, claims.Groups, now, ops, cascade, ct);

        await OidcHelpers.SignInWithOidcAsync(user, signIn, clock);
        var target = OidcHelpers.IsSafeLocalReturnUrl(flow.ReturnUrl) ? flow.ReturnUrl : "/";
        return (Results.Redirect(target), ops, cascade);
    }
}
