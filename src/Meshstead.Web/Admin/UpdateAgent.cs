using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Agents;
using Meshstead.Orgs;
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

    /// <summary>
    /// Saves an agent of the caller's org. 204, or an empty 404 for an agent that does not exist or is another org's (not told apart).
    /// The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    // Idiom deviation: the agent is still loaded by hand and refused with an empty IResult 404 (plan 2026-11-16, Task 1.3: this file
    // gets only the caller here); Task 2.4 moves the load to [Entity] with a Validate for the other org and returns Storage.Update.
    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/agents/{id}")]
    public static async Task<IResult> Put(string id, UpdateAgent cmd, [NotBody] Person caller, IDocumentSession session, CancellationToken ct)
    {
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
