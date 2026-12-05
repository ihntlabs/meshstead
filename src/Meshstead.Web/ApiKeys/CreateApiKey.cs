using Marten;
using Meshstead.Agents;
using Meshstead.ApiKeys;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.ApiKeys;

public sealed record CreateApiKey(string Name, string? DefaultAgentId = null);

public sealed record ApiKeyCreated(
    Guid Id,
    string Name,
    string KeyPrefix,
    string Key,
    string? DefaultAgentId,
    DateTimeOffset CreatedAt) : CreationResponse("/api/me/api-keys/" + Id);

public static class CreateApiKeyEndpoint
{
    public const string NameTitle = "An API key name is 1 to 100 characters.";
    public const string LimitTitle = "You have reached the maximum number of active API keys.";

    public static async Task<(ProblemDetails, AgentDefinition?)> LoadAsync(
        CreateApiKey cmd,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var activeCount = await session.Query<PersonalApiKey>()
            .CountAsync(k => k.OrgId == caller.OrgId && k.PersonId == caller.Id && k.RevokedAt == null, ct);
        if (activeCount >= PersonalApiKey.MaxActiveKeysPerPerson)
            return (Refusals.BadRequest(LimitTitle), null);

        if (string.IsNullOrWhiteSpace(cmd.DefaultAgentId))
            return (WolverineContinue.NoProblems, null);

        if (!AgentId.TryParse(cmd.DefaultAgentId.Trim(), out var agentId))
            return (Refusals.BadRequest("Unknown default agent."), null);

        var agent = await session.LoadAsync<AgentDefinition>(agentId.Value, ct);
        if (agent is null || agent.OrgId != caller.OrgId)
            return (Refusals.BadRequest("Unknown default agent."), null);

        return (WolverineContinue.NoProblems, agent);
    }

    public static ProblemDetails Validate(CreateApiKey cmd)
    {
        var trimmed = cmd.Name?.Trim() ?? "";
        if (trimmed.Length == 0 || trimmed.Length > PersonalApiKey.MaxNameLength)
            return Refusals.BadRequest(NameTitle);

        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/me/api-keys")]
    public static (ApiKeyCreated, IStorageAction<PersonalApiKey>) Post(
        CreateApiKey cmd,
        [NotBody] AgentDefinition? defaultAgent,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var id = Guid.NewGuid();
        var now = clock.GetUtcNow();
        var name = cmd.Name.Trim();
        var (rawKey, prefix, hash) = ApiKeyCrypto.Generate();

        var doc = new PersonalApiKey
        {
            Id = id,
            OrgId = caller.OrgId,
            PersonId = caller.Id,
            Name = name,
            KeyPrefix = prefix,
            KeyHash = hash,
            DefaultAgentId = defaultAgent?.Id,
            CreatedAt = now,
        };

        return (
            new ApiKeyCreated(id, name, prefix, rawKey, defaultAgent?.Id, now),
            Storage.Store(doc));
    }
}
