using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Porchlight.Agents;
using Porchlight.Providers;
using Porchlight.Web.Auth;
using Wolverine.Http;

namespace Porchlight.Web.Admin;

public sealed record UpdateAgent(string DisplayName, string Soul, string Provider, string Model);

public static class UpdateAgentEndpoint
{
    public static async Task<ProblemDetails> ValidateAsync(UpdateAgent cmd, IAgentChatClientFactory providers, CancellationToken ct) =>
        AgentRules.Check(cmd.DisplayName, cmd.Soul, cmd.Provider, cmd.Model, providers)
        ?? await AgentRules.CheckModelAsync(cmd.Provider, cmd.Model, providers, ct)
        ?? WolverineContinue.NoProblems;

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/agents/{id}")]
    public static async Task<IResult> Put(string id, UpdateAgent cmd, ClaimsPrincipal user, IDocumentSession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var agent = await session.LoadAsync<AgentDefinition>(id, ct);
        if (agent is null || agent.CircleId != caller.CircleId) return Results.NotFound();

        agent.DisplayName = cmd.DisplayName.Trim();
        agent.Soul = cmd.Soul ?? "";
        agent.Provider = cmd.Provider;
        agent.Model = cmd.Model.Trim();
        session.Store(agent);
        return Results.NoContent();
    }
}
