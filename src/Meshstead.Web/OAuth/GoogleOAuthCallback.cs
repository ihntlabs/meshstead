using Marten;
using Meshstead.Connections;
using Meshstead.Identity;
using Meshstead.MailCalendar;
using Meshstead.MailCalendar.Providers;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.OAuth;

public sealed record GoogleOAuthLoaded(OAuthConnectFlowState? Flow, Person? Caller, Organization? Org);

public static class GoogleOAuthCallbackEndpoint
{
    private const string DefaultReturn = "/settings/integrations?tab=mail-cal";

    public static async Task<GoogleOAuthLoaded> LoadAsync(
        string? state,
        IQuerySession session,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(state))
            return new GoogleOAuthLoaded(null, null, null);

        var flow = await session.LoadAsync<OAuthConnectFlowState>(state, ct);
        if (flow is null)
            return new GoogleOAuthLoaded(null, null, null);

        var batch = session.CreateBatchQuery();
        var callerTask = batch.Load<Person>(flow.PersonId);
        var orgTask = batch.Load<Organization>(flow.OrgId);
        await batch.Execute(ct);
        return new GoogleOAuthLoaded(flow, await callerTask, await orgTask);
    }

    public static IResult Validate(
        string? code,
        string? error,
        [NotBody] GoogleOAuthLoaded loaded,
        HttpContext httpContext,
        TimeProvider clock)
    {
        var flow = loaded.Flow;
        var caller = loaded.Caller;
        var returnBase = flow?.ReturnUrl ?? DefaultReturn;

        if (!string.IsNullOrWhiteSpace(error))
        {
            OAuthHelpers.VerifyAndClearCorrelationCookie(httpContext, flow?.CorrelationToken ?? "");
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "provider_error"));
        }

        if (flow is null
            || !string.Equals(flow.ProviderId, GoogleMailCalOAuth.ProviderId, StringComparison.OrdinalIgnoreCase)
            || flow.ExpiresAt <= clock.GetUtcNow()
            || string.IsNullOrWhiteSpace(flow.CodeVerifier))
        {
            OAuthHelpers.VerifyAndClearCorrelationCookie(httpContext, "");
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "invalid_state"));
        }

        if (!OAuthHelpers.VerifyAndClearCorrelationCookie(httpContext, flow.CorrelationToken))
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "invalid_state"));

        var signedInPerson = httpContext.User.GetPersonId();
        if (signedInPerson is null || signedInPerson.Value.Value != flow.PersonId)
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "session_mismatch"));

        if (caller is null || caller.DisabledAt is not null || caller.OrgId != flow.OrgId)
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "account_disabled"));

        if (loaded.Org is not null && !loaded.Org.IsPluginEnabled(MailCalendarPlugin.PluginId))
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "plugin_disabled"));

        var opts = GoogleOAuthStartBuilder.FromMetadata(flow.Metadata);
        if (opts.Scope != MailCalAccountScope.Personal && caller.Role != OrgRole.Admin)
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "forbidden"));

        if (string.IsNullOrWhiteSpace(code))
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "invalid_state"));

        return WolverineContinue.Result();
    }

    [AllowAnonymous]
    [WolverineGet("/api/oauth/google/callback")]
    public static async Task<(IResult, IEnumerable<IMartenOp>, OutgoingMessages)> Get(
        string? code,
        [NotBody] GoogleOAuthLoaded loaded,
        IDocumentStore store,
        IOAuthAppCatalog catalog,
        IOAuthClientResolver resolver,
        IOAuthCodeExchanger exchanger,
        MailCalAccountStore accountStore,
        SecretKey key,
        PublicUrl publicUrl,
        TimeProvider clock,
        CancellationToken ct)
    {
        var flow = loaded.Flow!;
        var opts = GoogleOAuthStartBuilder.FromMetadata(flow.Metadata);
        var now = clock.GetUtcNow();
        var emptyOps = Array.Empty<IMartenOp>();
        var emptyCascade = new OutgoingMessages();
        var returnBase = flow.ReturnUrl;

        IResult ErrorRedirect(string codeName) =>
            Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", codeName));

        if (!await OAuthHelpers.ConsumeFlowStateAsync(store, flow.Id, now, ct))
            return (ErrorRedirect("invalid_state"), emptyOps, emptyCascade);

        if (!key.Present)
            return (ErrorRedirect("no_key"), emptyOps, emptyCascade);

        if (!catalog.TryGet(GoogleMailCalOAuth.ProviderId, out var descriptor) || descriptor is null)
            return (ErrorRedirect("not_configured"), emptyOps, emptyCascade);

        var client = await resolver.ResolveAsync(flow.OrgId, descriptor.Id, ct);
        if (client is null)
            return (ErrorRedirect("not_configured"), emptyOps, emptyCascade);

        OAuthTokenExchangeResult tokens;
        try
        {
            tokens = await exchanger.ExchangeAuthorizationCodeAsync(
                descriptor.TokenEndpoint,
                client.ClientId,
                client.ClientSecret,
                code!,
                OAuthHelpers.CallbackUrl(publicUrl, descriptor),
                flow.CodeVerifier,
                ct);
        }
        catch (OAuthExchangeException ex)
        {
            return (ErrorRedirect(ex.Code), emptyOps, emptyCascade);
        }

        var email = await exchanger.FetchGoogleAccountEmailAsync(tokens.AccessToken, opts.IncludeMail, ct);
        if (string.IsNullOrWhiteSpace(email))
            return (ErrorRedirect("email_unavailable"), emptyOps, emptyCascade);

        var orgId = new OrgId(flow.OrgId);
        var personId = new PersonId(flow.PersonId);
        var existingInScope = opts.Scope == MailCalAccountScope.Personal
            ? await accountStore.ListAsync(orgId, personId, ct)
            : (await accountStore.ListSharedInOrgAsync(orgId, ct))
                .Where(a => a.Scope == opts.Scope && string.Equals(a.AgentId, opts.AgentId, StringComparison.OrdinalIgnoreCase))
                .ToList();

        MailCalAccount? earlier = null;
        string label;
        if (!string.IsNullOrWhiteSpace(opts.AccountLabel))
        {
            label = opts.AccountLabel.Trim();
            MailCalRules.TryNormalizeLabel(label, out var normalized, out _);
            earlier = existingInScope.FirstOrDefault(a => a.NormalizedLabel == normalized);
        }
        else
        {
            var sameEmail = existingInScope.FirstOrDefault(a =>
                a.Kind == MailCalAccountKind.Google
                && string.Equals(a.AccountAddress, email, StringComparison.OrdinalIgnoreCase));
            if (sameEmail is not null)
            {
                earlier = sameEmail;
                label = sameEmail.Label;
            }
            else
            {
                var used = existingInScope.Select(a => a.NormalizedLabel).ToHashSet(StringComparer.Ordinal);
                label = "google";
                if (used.Contains(label))
                {
                    var n = 2;
                    while (used.Contains($"google-{n}")) n++;
                    label = $"google-{n}";
                }
            }
        }

        var refreshToken = tokens.RefreshToken;
        if (string.IsNullOrWhiteSpace(refreshToken) && earlier is not null)
        {
            var priorSecret = await accountStore.OpenSecretAsync(earlier, ct);
            refreshToken = priorSecret?.RefreshToken;
        }

        var expiresAt = tokens.ExpiresInSeconds is { } secs ? now.AddSeconds(secs) : (DateTimeOffset?)null;
        var payload = new MailCalSecretPayload(
            Username: null,
            Password: null,
            BearerToken: tokens.AccessToken,
            RefreshToken: refreshToken,
            ClientId: null,
            ClientSecret: null,
            TokenExpiresAt: expiresAt);

        var prepared = accountStore.PrepareUpsert(
            orgId,
            personId,
            label,
            MailCalAccountKind.Google,
            email,
            "https://gmail.googleapis.com:443",
            useTls: true,
            smtpEndpoint: null,
            smtpUseTls: true,
            defaultCalendarId: opts.DefaultCalendarId ?? earlier?.DefaultCalendarId,
            payload: payload,
            existing: earlier,
            now: now,
            scope: opts.Scope,
            agentId: opts.AgentId,
            allowInSharedRoomsWithApproval: opts.AllowInSharedRoomsWithApproval,
            mailAccessMode: opts.MailAccessMode,
            supportsMailOverride: opts.IncludeMail,
            supportsCalendarOverride: opts.IncludeCalendar);

        var successUrl = OAuthHelpers.AppendQuery(returnBase, "oauth_connected", descriptor.Id);
        successUrl = OAuthHelpers.AppendQuery(successUrl, "label", prepared.Account.Label);
        return (Results.Redirect(successUrl), [prepared.ToOp()], emptyCascade);
    }
}
