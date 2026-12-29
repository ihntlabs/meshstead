using Marten;
using Meshstead.Connections;
using Meshstead.Identity;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.OAuth;

public sealed record ConnectionOAuthLoaded(
    OAuthConnectFlowState? Flow,
    Person? Caller,
    Organization? Org,
    IOAuthConnectionKind? ConnectionKind);

public static class ConnectionOAuthCallbackEndpoint
{
    private const string DefaultReturn = "/settings/integrations?tab=connections";

    public static async Task<ConnectionOAuthLoaded> LoadAsync(
        string kind,
        string? state,
        IQuerySession session,
        IEnumerable<IConnectionKind> kinds,
        CancellationToken ct)
    {
        var connectionKind = kinds
            .OfType<IOAuthConnectionKind>()
            .FirstOrDefault(k => string.Equals(k.Id, kind, StringComparison.OrdinalIgnoreCase));

        if (string.IsNullOrWhiteSpace(state))
            return new ConnectionOAuthLoaded(null, null, null, connectionKind);

        var flow = await session.LoadAsync<OAuthConnectFlowState>(state, ct);
        if (flow is null)
            return new ConnectionOAuthLoaded(null, null, null, connectionKind);

        var batch = session.CreateBatchQuery();
        var callerRead = batch.Load<Person>(flow.PersonId);
        var orgRead = batch.Load<Organization>(flow.OrgId);
        await batch.Execute(ct);
        return new ConnectionOAuthLoaded(flow, await callerRead, await orgRead, connectionKind);
    }

    public static IResult Validate(
        string kind,
        string? code,
        string? error,
        [NotBody] ConnectionOAuthLoaded loaded,
        IPluginCatalog plugins,
        HttpContext httpContext,
        TimeProvider clock)
    {
        var flow = loaded.Flow;
        var caller = loaded.Caller;
        var org = loaded.Org;
        var connectionKind = loaded.ConnectionKind;
        var returnBase = flow?.ReturnUrl ?? connectionKind?.OAuth.DefaultReturnUrl ?? DefaultReturn;

        if (!string.IsNullOrWhiteSpace(error))
        {
            OAuthHelpers.VerifyAndClearCorrelationCookie(httpContext, flow?.CorrelationToken ?? "");
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "provider_error"));
        }

        if (connectionKind is null)
        {
            OAuthHelpers.VerifyAndClearCorrelationCookie(httpContext, "");
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "not_configured"));
        }

        if (flow is null
            || !string.Equals(flow.ProviderId, connectionKind.OAuth.Id, StringComparison.OrdinalIgnoreCase)
            || flow.ExpiresAt <= clock.GetUtcNow())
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

        if (org is not null && !org.IsPluginEnabled(plugins.PluginOfConnectionKind(connectionKind.Id)))
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "plugin_disabled"));

        if (string.IsNullOrWhiteSpace(code))
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "invalid_state"));

        return WolverineContinue.Result();
    }

    [AllowAnonymous]
    [WolverineGet("/api/oauth/connections/{kind}/callback")]
    public static async Task<(IResult, IEnumerable<IMartenOp>, OutgoingMessages)> Get(
        string kind,
        string? code,
        [NotBody] ConnectionOAuthLoaded loaded,
        IDocumentStore store,
        IOAuthClientResolver resolver,
        IOAuthCodeExchanger exchanger,
        ConnectionStore connections,
        InternalDestinations destinations,
        IConnectionTransport transport,
        SecretKey key,
        PublicUrl publicUrl,
        TimeProvider clock,
        CancellationToken ct)
    {
        var flow = loaded.Flow!;
        var connectionKind = loaded.ConnectionKind!;
        var descriptor = connectionKind.OAuth;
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

        var orgId = new OrgId(flow.OrgId);
        var origins = new List<Origin>();
        var listed = new List<ApprovedDestination>();
        foreach (var host in connectionKind.Hosts)
        {
            Origin.TryParse($"https://{host}", out var origin);
            if (await destinations.FindAsync(orgId, origin.Host, origin.Port, ct) is { Addresses.Count: > 0 } entry)
                listed.Add(ApprovedDestination.Of(entry));
            origins.Add(origin);
        }

        using var http = ConnectionAccess.SignedClient(connectionKind, tokens.AccessToken, origins, listed, transport);
        var check = await connectionKind.CheckAsync(http, ct);
        if (check.Problem is not null || string.IsNullOrWhiteSpace(check.Account))
            return (ErrorRedirect("verification_failed"), emptyOps, emptyCascade);

        DateTimeOffset? accessTokenExpiresAt = tokens.ExpiresInSeconds is { } secs and > 0
            ? clock.GetUtcNow().AddSeconds(secs)
            : null;
        var earlier = await connections.FindAsync(orgId, new PersonId(flow.PersonId), connectionKind.Id, ct);
        var change = connections.Replacement(
            orgId,
            new PersonId(flow.PersonId),
            connectionKind,
            check.Account,
            [],
            tokens.AccessToken,
            check.CommitName,
            check.CommitEmail,
            earlier,
            tokens.RefreshToken,
            accessTokenExpiresAt,
            connectedViaOAuth: true);

        OutgoingMessages cascade = change.ReplacedId is { } replaced ? [new GitConnectionRevoked(replaced)] : [];
        var successUrl = OAuthHelpers.AppendQuery(returnBase, "oauth_connected", connectionKind.Id);
        return (Results.Redirect(successUrl), [change.Op], cascade);
    }
}
