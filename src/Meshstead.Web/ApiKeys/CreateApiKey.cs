using Marten;
using Meshstead.Agents;
using Meshstead.ApiKeys;
using Meshstead.Orgs;
using Meshstead.Web.Admin;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.ApiKeys;

public sealed record CreateApiKey(string Name, string? DefaultAgentId = null, bool AllowAdmin = false);

public sealed record ApiKeyCreated(
    Guid Id,
    string Name,
    string KeyPrefix,
    string Key,
    string? DefaultAgentId,
    IReadOnlyList<string> Scopes,
    DateTimeOffset CreatedAt) : CreationResponse("/api/me/api-keys/" + Id);

public static class CreateApiKeyEndpoint
{
    public const string NameTitle = "An API key name is 1 to 100 characters.";
    public const string LimitTitle = "You have reached the maximum number of active API keys.";
    public const string AdminScopeTitle = "Only admins can create admin-scoped API keys.";

    public static async Task<(ProblemDetails, AgentDefinition?)> LoadAsync(
        CreateApiKey cmd,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        if (cmd.AllowAdmin && caller.Role != OrgRole.Admin)
            return (Refusals.BadRequest(AdminScopeTitle), null);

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
        if (agent.OwnerPersonId is { } owner && owner != caller.Id)
            return (Refusals.BadRequest("Unknown default agent."), null);
        if (agent.IsPersonalExternal)
            return (Refusals.BadRequest(RoomRules.PersonalExternalSharedRoomRefusal), null);
        if (agent.Runtime == AgentRuntimeKind.ExternalAcp && agent.OwnerPersonId is null)
            return (Refusals.BadRequest(Meshstead.Devices.WorkspaceHostAccess.PrivateRoomRefusal), null);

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

        var scopes = cmd.AllowAdmin && caller.Role == OrgRole.Admin
            ? new List<string> { ApiKeyScopes.Chat, ApiKeyScopes.Admin }
            : new List<string> { ApiKeyScopes.Chat };

        var doc = new PersonalApiKey
        {
            Id = id,
            OrgId = caller.OrgId,
            PersonId = caller.Id,
            Name = name,
            KeyPrefix = prefix,
            KeyHash = hash,
            DefaultAgentId = defaultAgent?.Id,
            Scopes = scopes,
            CreatedAt = now,
        };

        return (
            new ApiKeyCreated(id, name, prefix, rawKey, defaultAgent?.Id, scopes, now),
            Storage.Store(doc));
    }
}
