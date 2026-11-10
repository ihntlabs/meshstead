using System.Security.Claims;
using System.Text.Json.Serialization;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Porchlight.Agents;
using Porchlight.Circles;
using Porchlight.Providers;
using Porchlight.Web.Auth;
using Porchlight.Web.Setup;
using Wolverine.Http;

namespace Porchlight.Web.Admin;

public sealed record CreateAgent(string Id, string DisplayName, string Soul, string Provider, string Model);
public sealed record UpdateAgent(string DisplayName, string Soul, string Provider, string Model);
public sealed record AgentCreated(string Id) : CreationResponse("/api/agents/" + Id);

/// <summary>Members see id and name; admins also see soul, provider and model.</summary>
public sealed record AgentView(
    string Id,
    string DisplayName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Soul = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Provider = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null);

internal static class AgentRules
{
    public const int MaxSoulLength = 100_000;

    public static ProblemDetails? Check(string displayName, string? soul, string provider, string model, IAgentChatClientFactory providers)
    {
        if (Names.Invalid(displayName))
            return new ProblemDetails { Status = 400, Title = "A display name is required (up to 100 characters)." };
        if ((soul?.Length ?? 0) > MaxSoulLength)
            return new ProblemDetails { Status = 400, Title = "The soul is too long." };
        if (string.IsNullOrWhiteSpace(provider) || !providers.HasProvider(provider))
            return new ProblemDetails { Status = 400, Title = $"Unknown provider '{provider}'." };
        if (string.IsNullOrWhiteSpace(model))
            return new ProblemDetails { Status = 400, Title = "A model is required." };
        return null;
    }

    /// <summary>
    /// Refuses a model the provider says it doesn't offer. When the provider can't be asked, the save
    /// goes through: an outage shouldn't block editing a persona, and a wrong name still shows up,
    /// with the provider's reason, on the first failed turn.
    /// </summary>
    public static async Task<ProblemDetails?> CheckModelAsync(string provider, string model, IAgentChatClientFactory providers, CancellationToken ct)
    {
        var offered = (await providers.ListModelsAsync(provider, ct)).Models;
        if (offered is null || offered.Contains(model.Trim(), StringComparer.Ordinal)) return null;
        var list = string.Join(", ", offered.Take(30)) + (offered.Count > 30 ? ", …" : "");
        return new ProblemDetails { Status = 400, Title = $"{provider} doesn't offer a model named '{model.Trim()}'. It offers: {list}." };
    }
}

public static class CreateAgentEndpoint
{
    public static async Task<ProblemDetails> ValidateAsync(CreateAgent cmd, IQuerySession session, IAgentChatClientFactory providers, CancellationToken ct)
    {
        if (!AgentId.IsValid(cmd.Id))
            return new ProblemDetails { Status = 400, Title = "An agent id is a lowercase slug: a letter, then 1-31 letters, digits or dashes." };
        if (AgentRules.Check(cmd.DisplayName, cmd.Soul, cmd.Provider, cmd.Model, providers) is { } problem)
            return problem;
        if (await session.LoadAsync<AgentDefinition>(cmd.Id, ct) is not null)
            return new ProblemDetails { Status = 409, Title = $"An agent '{cmd.Id}' already exists." };
        if (await AgentRules.CheckModelAsync(cmd.Provider, cmd.Model, providers, ct) is { } wrongModel)
            return wrongModel;
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/agents")]
    public static async Task<AgentCreated> Post(CreateAgent cmd, ClaimsPrincipal user, IDocumentSession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        session.Insert(new AgentDefinition
        {
            Id = cmd.Id,
            CircleId = caller.CircleId,
            DisplayName = cmd.DisplayName.Trim(),
            Soul = cmd.Soul ?? "",
            Provider = cmd.Provider,
            Model = cmd.Model.Trim(),
        });
        return new AgentCreated(cmd.Id);
    }
}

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

public static class ListAgentsEndpoint
{
    [WolverineGet("/api/agents")]
    public static async Task<IReadOnlyList<AgentView>> Get(ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var agents = await session.Query<AgentDefinition>()
            .Where(a => a.CircleId == caller.CircleId)
            .OrderBy(a => a.DisplayName)
            .ToListAsync(ct);
        var admin = caller.Role == CircleRole.Admin;
        return agents
            .Select(a => admin ? new AgentView(a.Id, a.DisplayName, a.Soul, a.Provider, a.Model) : new AgentView(a.Id, a.DisplayName))
            .ToList();
    }
}
