using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Agents;
using Meshstead.Providers;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record UpdateAgent(string DisplayName, string Soul, string Provider, string Model,
    List<string>? Tools = null, int? ContextWindow = null, int? CommandSeconds = null, string? Role = null);

public static class UpdateAgentEndpoint
{
    public static async Task<ProblemDetails> ValidateAsync(UpdateAgent cmd, IAgentChatClientFactory providers, IToolCatalog catalog, CancellationToken ct) =>
        await AgentRules.CheckAsync(cmd.DisplayName, cmd.Soul, cmd.Role, cmd.Provider, cmd.Model, providers, cmd.Tools, cmd.ContextWindow, cmd.CommandSeconds, catalog, ct)
        ?? await AgentRules.CheckModelAsync(cmd.Provider, cmd.Model, providers, ct)
        ?? WolverineContinue.NoProblems;

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/agents/{id}")]
    public static async Task<IResult> Put(string id, UpdateAgent cmd, ClaimsPrincipal user, IDocumentSession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var agent = await session.LoadAsync<AgentDefinition>(id, ct);
        if (agent is null || agent.OrgId != caller.OrgId) return Results.NotFound();

        agent.DisplayName = cmd.DisplayName.Trim();
        agent.Soul = cmd.Soul ?? "";
        agent.Provider = cmd.Provider;
        agent.Model = cmd.Model.Trim();
        agent.Tools = AgentRules.StoredTools(cmd.Tools);
        agent.ContextWindow = cmd.ContextWindow;
        agent.CommandSeconds = cmd.CommandSeconds;
        agent.Role = cmd.Role?.Trim() ?? "";
        session.Store(agent);
        return Results.NoContent();
    }
}
