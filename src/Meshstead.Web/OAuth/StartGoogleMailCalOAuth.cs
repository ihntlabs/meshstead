using Marten;
using Meshstead.Auth;
using Meshstead.Connections;
using Meshstead.MailCalendar;
using Meshstead.MailCalendar.Providers;
using Meshstead.Orgs;
using Meshstead.Web.Connections;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.OAuth;

public sealed record StartGoogleMailCalOAuthInput(
    string? Label = null,
    string? MailAccessMode = null,
    bool IncludeMail = true,
    bool IncludeCalendar = true,
    bool AllowInSharedRoomsWithApproval = false,
    string? DefaultCalendarId = null,
    string? ReturnUrl = null);

public sealed record OAuthStartResponse(string AuthorizeUrl);

internal sealed record GoogleMailCalFlowOptions(
    string? AccountLabel,
    MailCalAccountScope Scope,
    string? AgentId,
    bool AllowInSharedRoomsWithApproval,
    MailAccessMode MailAccessMode,
    bool IncludeMail,
    bool IncludeCalendar,
    string? DefaultCalendarId);

internal static class GoogleOAuthStartBuilder
{
    public static Dictionary<string, string> ToMetadata(GoogleMailCalFlowOptions opts)
    {
        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["scope"] = opts.Scope.ToString(),
            ["allowShared"] = opts.AllowInSharedRoomsWithApproval ? "true" : "false",
            ["mailAccessMode"] = opts.MailAccessMode.ToString(),
            ["includeMail"] = opts.IncludeMail ? "true" : "false",
            ["includeCalendar"] = opts.IncludeCalendar ? "true" : "false",
        };
        if (!string.IsNullOrWhiteSpace(opts.AccountLabel)) meta["accountLabel"] = opts.AccountLabel;
        if (!string.IsNullOrWhiteSpace(opts.AgentId)) meta["agentId"] = opts.AgentId;
        if (!string.IsNullOrWhiteSpace(opts.DefaultCalendarId)) meta["defaultCalendarId"] = opts.DefaultCalendarId;
        return meta;
    }

    public static GoogleMailCalFlowOptions FromMetadata(IReadOnlyDictionary<string, string> meta)
    {
        var scope = meta.TryGetValue("scope", out var s) && Enum.TryParse<MailCalAccountScope>(s, out var parsedScope)
            ? parsedScope
            : MailCalAccountScope.Personal;
        var mode = meta.TryGetValue("mailAccessMode", out var m) && Enum.TryParse<MailAccessMode>(m, out var parsedMode)
            ? parsedMode
            : MailAccessMode.Full;
        var allowShared = meta.TryGetValue("allowShared", out var a) && string.Equals(a, "true", StringComparison.OrdinalIgnoreCase);
        var includeMail = !meta.TryGetValue("includeMail", out var im) || string.Equals(im, "true", StringComparison.OrdinalIgnoreCase);
        var includeCalendar = !meta.TryGetValue("includeCalendar", out var ic) || string.Equals(ic, "true", StringComparison.OrdinalIgnoreCase);
        meta.TryGetValue("accountLabel", out var label);
        meta.TryGetValue("agentId", out var agentId);
        meta.TryGetValue("defaultCalendarId", out var defaultCalendarId);
        return new GoogleMailCalFlowOptions(label, scope, agentId, allowShared, mode, includeMail, includeCalendar, defaultCalendarId);
    }

    public static string BuildAuthorizeUrl(
        OAuthAppDescriptor descriptor,
        string clientId,
        PublicUrl publicUrl,
        string state,
        string codeChallenge,
        bool includeMail,
        bool includeCalendar,
        MailAccessMode mailAccessMode)
    {
        var scopes = new List<string> { "openid", "email" };
        if (includeMail)
        {
            scopes.Add("https://www.googleapis.com/auth/gmail.readonly");
            if (mailAccessMode != MailAccessMode.ReadOnly)
                scopes.Add("https://www.googleapis.com/auth/gmail.compose");
        }
        if (includeCalendar)
        {
            scopes.Add("https://www.googleapis.com/auth/calendar.readonly");
            scopes.Add("https://www.googleapis.com/auth/calendar.events");
        }

        var redirectUri = OAuthHelpers.CallbackUrl(publicUrl, descriptor);
        return descriptor.AuthorizeEndpoint
            + $"?client_id={Uri.EscapeDataString(clientId)}"
            + $"&redirect_uri={Uri.EscapeDataString(redirectUri)}"
            + "&response_type=code"
            + $"&scope={Uri.EscapeDataString(string.Join(' ', scopes))}"
            + $"&state={Uri.EscapeDataString(state)}"
            + $"&code_challenge={Uri.EscapeDataString(codeChallenge)}"
            + "&code_challenge_method=S256"
            + "&access_type=offline"
            + "&prompt=consent";
    }
}

public static class StartGoogleMailCalOAuthEndpoint
{
    public sealed record PreparedStart(
        ResolvedOAuthClient Client,
        OAuthConnectFlowState Flow,
        string AuthorizeUrl);

    public static async Task<(ProblemDetails, PreparedStart?)> LoadAsync(
        StartGoogleMailCalOAuthInput? input,
        [NotBody] Person caller,
        IQuerySession session,
        IOAuthAppCatalog catalog,
        IOAuthClientResolver resolver,
        SecretKey key,
        PublicUrl publicUrl,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (!key.Present)
            return (new ProblemDetails { Status = StatusCodes.Status503ServiceUnavailable, Title = GitConnectionProblems.NoKey }, null);

        if (!catalog.TryGet(GoogleMailCalOAuth.ProviderId, out var descriptor) || descriptor is null)
            return (Refusals.NotFound(), null);

        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        if (org is not null && !org.IsPluginEnabled(MailCalendarPlugin.PluginId))
            return (Refusals.NotFound(), null);

        var client = await resolver.ResolveAsync(caller.OrgId, descriptor.Id, ct);
        if (client is null)
            return (Refusals.BadRequest("Google OAuth is not configured by an administrator."), null);

        var req = input ?? new StartGoogleMailCalOAuthInput();
        if (!req.IncludeMail && !req.IncludeCalendar)
            return (Refusals.BadRequest("Select at least Mail or Calendar access."), null);

        string? label = null;
        if (!string.IsNullOrWhiteSpace(req.Label))
        {
            if (!MailCalRules.TryNormalizeLabel(req.Label, out _, out var labelErr))
                return (Refusals.BadRequest(labelErr!), null);
            label = req.Label.Trim();
        }

        var mailAccessMode = MailAccessMode.Full;
        if (!string.IsNullOrWhiteSpace(req.MailAccessMode) && !MailCalRules.TryParseAccessMode(req.MailAccessMode, out mailAccessMode))
            return (Refusals.BadRequest("Mail access mode must be 'full', 'draft_only', or 'read_only'."), null);

        var state = PkceHelper.GenerateToken();
        var verifier = PkceHelper.GenerateCodeVerifier();
        var challenge = PkceHelper.ComputeS256Challenge(verifier);
        var corr = PkceHelper.GenerateToken();
        var now = clock.GetUtcNow();

        var flow = new OAuthConnectFlowState
        {
            Id = state,
            OrgId = caller.OrgId,
            PersonId = caller.Id,
            ProviderId = descriptor.Id,
            CodeVerifier = verifier,
            CorrelationToken = corr,
            ReturnUrl = OAuthHelpers.SafeReturnUrl(req.ReturnUrl, descriptor.DefaultReturnUrl ?? "/settings/integrations?tab=mail-cal"),
            ExpiresAt = now.Add(OAuthHelpers.FlowStateTtl),
            Metadata = GoogleOAuthStartBuilder.ToMetadata(new GoogleMailCalFlowOptions(
                label,
                MailCalAccountScope.Personal,
                null,
                req.AllowInSharedRoomsWithApproval,
                mailAccessMode,
                req.IncludeMail,
                req.IncludeCalendar,
                string.IsNullOrWhiteSpace(req.DefaultCalendarId) ? null : req.DefaultCalendarId.Trim())),
        };

        var authorizeUrl = GoogleOAuthStartBuilder.BuildAuthorizeUrl(
            descriptor, client.ClientId, publicUrl, state, challenge, req.IncludeMail, req.IncludeCalendar, mailAccessMode);

        return (WolverineContinue.NoProblems, new PreparedStart(client, flow, authorizeUrl));
    }

    [WolverinePost("/api/me/mail-calendar/oauth/google/start")]
    public static (OAuthStartResponse, Insert<OAuthConnectFlowState>) Post(
        StartGoogleMailCalOAuthInput? input,
        [NotBody] Person caller,
        [NotBody] PreparedStart prepared,
        HttpContext httpContext)
    {
        OAuthHelpers.SetCorrelationCookie(httpContext, prepared.Flow.CorrelationToken, prepared.Flow.ExpiresAt);
        return (new OAuthStartResponse(prepared.AuthorizeUrl), Storage.Insert(prepared.Flow));
    }
}
