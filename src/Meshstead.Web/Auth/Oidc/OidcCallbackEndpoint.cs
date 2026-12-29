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

    public static IResult Validate(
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
            return Results.Redirect(OidcHelpers.ErrorRedirectUrl(httpContext, flow, OidcErrorCodes.ProviderError));
        }

        if (flow is null || flow.ExpiresAt <= clock.GetUtcNow())
        {
            OidcHelpers.VerifyAndClearCorrelationCookie(httpContext, "");
            return Results.Redirect(OidcHelpers.ErrorRedirectUrl(httpContext, flow, OidcErrorCodes.InvalidState));
        }

        if (!OidcHelpers.VerifyAndClearCorrelationCookie(httpContext, flow.CorrelationToken))
            return Results.Redirect(OidcHelpers.ErrorRedirectUrl(httpContext, flow, OidcErrorCodes.InvalidState));

        if (flow.LinkPersonId is { } linkPersonId)
        {
            var currentPerson = httpContext.User.GetPersonId();
            if (currentPerson is null || currentPerson.Value.Value != linkPersonId)
                return Results.Redirect(OidcHelpers.ErrorRedirectUrl(httpContext, flow, OidcErrorCodes.LinkSessionMismatch));
        }

        if (flow.ReauthPersonId is { } reauthPersonId)
        {
            var currentPerson = httpContext.User.GetPersonId();
            if (currentPerson is null || currentPerson.Value.Value != reauthPersonId)
                return Results.Redirect(OidcHelpers.ErrorRedirectUrl(httpContext, flow, OidcErrorCodes.LinkSessionMismatch));
        }

        if (string.IsNullOrWhiteSpace(code))
            return Results.Redirect(OidcHelpers.ErrorRedirectUrl(httpContext, flow, OidcErrorCodes.InvalidState));

        if (config is null || !config.IsEffectiveEnabled)
            return Results.Redirect(OidcHelpers.ErrorRedirectUrl(httpContext, flow, OidcErrorCodes.NotConfigured));

        return WolverineContinue.Result();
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
        HttpContext httpContext,
        ILogger<OidcFlowState> logger,
        TimeProvider clock,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var emptyOps = Array.Empty<IMartenOp>();
        var emptyCascade = new OutgoingMessages();

        IResult RedirectError(string errorCode) =>
            Results.Redirect(OidcHelpers.ErrorRedirectUrl(httpContext, flow, errorCode));

        // Atomically consume flow state before exchanging the code so concurrent replays fail.
        if (!await OidcHelpers.ConsumeFlowStateAsync(store, flow!.Id, now, ct))
            return (RedirectError(OidcErrorCodes.InvalidState), emptyOps, emptyCascade);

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
            return (RedirectError(OidcErrorCodes.TokenInvalid), emptyOps, emptyCascade);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return (RedirectError(OidcErrorCodes.ProviderUnreachable), emptyOps, emptyCascade);
        }

        if (config!.AllowedEmailDomains.Count > 0)
        {
            if (claims.EmailVerified != true)
                return (RedirectError(OidcErrorCodes.EmailNotVerified), emptyOps, emptyCascade);

            if (!OidcHelpers.IsEmailDomainAllowed(claims.Email, config.AllowedEmailDomains))
                return (RedirectError(OidcErrorCodes.DomainNotAllowed), emptyOps, emptyCascade);
        }

        var existingLink = await querySession.Query<ExternalLoginLink>()
            .FirstOrDefaultAsync(l => l.OrgId == config.OrgId && l.Issuer == claims.Issuer && l.Subject == claims.Subject, ct);

        if (flow.LinkPersonId is { } linkPersonId)
        {
            var linkPersonActive = await querySession.Query<Person>()
                .AnyAsync(p => p.Id == linkPersonId && p.OrgId == config.OrgId && p.DisabledAt == null && p.ErasedAt == null, ct);
            if (!linkPersonActive)
                return (RedirectError(OidcErrorCodes.SignInFailed), emptyOps, emptyCascade);

            if (existingLink is not null && existingLink.PersonId != linkPersonId)
                return (RedirectError(OidcErrorCodes.AlreadyLinkedElsewhere), emptyOps, emptyCascade);

            var existingPersonLink = await querySession.Query<ExternalLoginLink>()
                .FirstOrDefaultAsync(l => l.OrgId == config.OrgId && l.PersonId == linkPersonId, ct);
            if (existingPersonLink is not null && (existingPersonLink.Issuer != claims.Issuer || existingPersonLink.Subject != claims.Subject))
                return (RedirectError(OidcErrorCodes.AlreadyLinkedOther), emptyOps, emptyCascade);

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

            var returnUrl = OidcHelpers.IsSafeLocalReturnUrl(flow.ReturnUrl) ? flow.ReturnUrl : "/settings/account?tab=sign-in";
            return (Results.Redirect(returnUrl), linkOps, emptyCascade);
        }

        if (flow.ReauthPersonId is { } reauthPersonId)
        {
            if (existingLink is null || existingLink.PersonId != reauthPersonId)
                return (RedirectError(OidcErrorCodes.ReauthMismatch), emptyOps, emptyCascade);

            var flowStartedAt = flow.ExpiresAt - OidcHelpers.FlowStateTtl;
            if (claims.AuthTime is not { } authTime)
            {
                logger.LogWarning("OIDC provider omitted auth_time claim during step-up re-authentication for org {OrgId}.", config.OrgId);
                return (RedirectError(OidcErrorCodes.ReauthRequired), emptyOps, emptyCascade);
            }
            if (authTime < flowStartedAt - TimeSpan.FromSeconds(60))
                return (RedirectError(OidcErrorCodes.ReauthRequired), emptyOps, emptyCascade);

            var personExists = await querySession.Query<Person>()
                .AnyAsync(p => p.Id == reauthPersonId && p.OrgId == config.OrgId && p.DisabledAt == null && p.ErasedAt == null, ct);
            if (!personExists)
                return (RedirectError(OidcErrorCodes.SignInFailed), emptyOps, emptyCascade);

            var reauthUser = await users.FindByIdAsync(reauthPersonId.ToString());
            if (reauthUser is null || !await signIn.CanSignInAsync(reauthUser))
                return (RedirectError(OidcErrorCodes.SignInFailed), emptyOps, emptyCascade);

            await SignIns.RefreshRecentSignInAsync(httpContext, signIn, reauthUser, clock, fallbackAmr: "oidc");
            var reauthReturn = OidcHelpers.IsSafeLocalReturnUrl(flow.ReturnUrl) ? flow.ReturnUrl : "/settings/account?tab=sign-in";
            return (Results.Redirect(reauthReturn), emptyOps, emptyCascade);
        }

        MeshsteadUser? user = null;
        List<IMartenOp> ops = [];
        var cascade = emptyCascade;

        if (existingLink is not null)
        {
            var personExists = await querySession.Query<Person>()
                .AnyAsync(p => p.Id == existingLink.PersonId && p.OrgId == config.OrgId && p.DisabledAt == null && p.ErasedAt == null, ct);
            if (!personExists)
                return (RedirectError(OidcErrorCodes.NotProvisioned), emptyOps, emptyCascade);

            user = await users.FindByIdAsync(existingLink.PersonId.ToString());
            if (user is null || !await signIn.CanSignInAsync(user))
                return (RedirectError(OidcErrorCodes.NotProvisioned), emptyOps, emptyCascade);
        }
        else if (config.AutoProvisionUsers)
        {
            try
            {
                (user, ops, cascade) = await OidcHelpers.PrepareProvisionUserAsync(
                    querySession, users, config.OrgId, claims.Issuer, claims, now, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "OIDC user provisioning failed for org {OrgId}.", config.OrgId);
                return (RedirectError(OidcErrorCodes.SignInFailed), emptyOps, emptyCascade);
            }
        }
        else
        {
            return (RedirectError(OidcErrorCodes.NotProvisioned), emptyOps, emptyCascade);
        }

        await OidcHelpers.SyncGroupsAsync(querySession, config.OrgId, user.PersonId, claims.Groups, now, ops, cascade, ct);

        await OidcHelpers.SignInWithOidcAsync(httpContext, store, user, config.OrgId, signIn, clock, ct);
        var target = OidcHelpers.IsSafeLocalReturnUrl(flow.ReturnUrl) ? flow.ReturnUrl : "/";
        return (Results.Redirect(target), ops, cascade);
    }
}
