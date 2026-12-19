using Marten;
using Meshstead.Agents;
using Meshstead.Auth;
using Meshstead.Connections;
using Meshstead.MailCalendar;
using Meshstead.MailCalendar.Providers;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.Web.Connections;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.OAuth;

public sealed record StartAdminGoogleMailCalOAuthInput(
    string Scope,
    string? AgentId = null,
    string? Label = null,
    string? MailAccessMode = null,
    bool IncludeMail = true,
    bool IncludeCalendar = true,
    string? DefaultCalendarId = null,
    string? ReturnUrl = null);

[Authorize(Policy = Policies.Admin)]
public static class StartAdminGoogleMailCalOAuthEndpoint
{
    public sealed record PreparedStart(
        OAuthConnectFlowState Flow,
        string AuthorizeUrl);

    public static async Task<(ProblemDetails, PreparedStart?)> LoadAsync(
        StartAdminGoogleMailCalOAuthInput? input,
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

        if (input is null || !MailCalRules.TryParseScope(input.Scope, out var scope) || scope == MailCalAccountScope.Personal)
            return (Refusals.BadRequest("Admin-managed account scope must be 'org' or 'agent'."), null);

        if (!catalog.TryGet(GoogleMailCalOAuth.ProviderId, out var descriptor) || descriptor is null)
            return (Refusals.NotFound(), null);

        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        if (org is not null && !org.IsPluginEnabled(MailCalendarPlugin.PluginId))
            return (Refusals.NotFound(), null);

        string? resolvedAgentId = null;
        if (scope == MailCalAccountScope.Agent)
        {
            if (string.IsNullOrWhiteSpace(input.AgentId))
                return (Refusals.BadRequest("Select an agent for an agent-scoped mailbox."), null);
            var candidate = input.AgentId.Trim().ToLowerInvariant();
            var agent = await session.LoadAsync<AgentDefinition>(candidate, ct);
            if (agent is null || agent.OrgId != caller.OrgId || agent.ArchivedAt is not null || agent.Runtime != AgentRuntimeKind.Native || agent.OwnerPersonId is not null)
                return (Refusals.BadRequest("That agent was not found in your organization."), null);
            resolvedAgentId = agent.Id;
        }

        var client = await resolver.ResolveAsync(caller.OrgId, descriptor.Id, ct);
        if (client is null)
            return (Refusals.BadRequest("Google OAuth is not configured by an administrator."), null);

        if (!input.IncludeMail && !input.IncludeCalendar)
            return (Refusals.BadRequest("Select at least Mail or Calendar access."), null);

        string? label = null;
        if (!string.IsNullOrWhiteSpace(input.Label))
        {
            if (!MailCalRules.TryNormalizeLabel(input.Label, out _, out var labelErr))
                return (Refusals.BadRequest(labelErr!), null);
            label = input.Label.Trim();
        }

        var mailAccessMode = MailAccessMode.Full;
        if (!string.IsNullOrWhiteSpace(input.MailAccessMode) && !MailCalRules.TryParseAccessMode(input.MailAccessMode, out mailAccessMode))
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
            ReturnUrl = OAuthHelpers.SafeReturnUrl(input.ReturnUrl, descriptor.DefaultReturnUrl ?? "/settings/integrations?tab=mail-cal"),
            ExpiresAt = now.Add(OAuthHelpers.FlowStateTtl),
            Metadata = GoogleOAuthStartBuilder.ToMetadata(new GoogleMailCalFlowOptions(
                label,
                scope,
                resolvedAgentId,
                false,
                mailAccessMode,
                input.IncludeMail,
                input.IncludeCalendar,
                string.IsNullOrWhiteSpace(input.DefaultCalendarId) ? null : input.DefaultCalendarId.Trim())),
        };

        var authorizeUrl = GoogleOAuthStartBuilder.BuildAuthorizeUrl(
            descriptor, client.ClientId, publicUrl, state, challenge, input.IncludeMail, input.IncludeCalendar, mailAccessMode);

        return (WolverineContinue.NoProblems, new PreparedStart(flow, authorizeUrl));
    }

    [WolverinePost("/api/admin/mail-calendar/oauth/google/start")]
    public static (OAuthStartResponse, Insert<OAuthConnectFlowState>) Post(
        StartAdminGoogleMailCalOAuthInput input,
        [NotBody] Person caller,
        [NotBody] PreparedStart prepared,
        HttpContext httpContext)
    {
        OAuthHelpers.SetCorrelationCookie(httpContext, prepared.Flow.CorrelationToken, prepared.Flow.ExpiresAt);
        return (new OAuthStartResponse(prepared.AuthorizeUrl), Storage.Insert(prepared.Flow));
    }
}
