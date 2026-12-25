using System.Text.Json.Serialization;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Web.Admin;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.OpenAiApi;

public sealed record OpenAiModelList(
    [property: JsonPropertyName("object")] string Object,
    [property: JsonPropertyName("data")] IReadOnlyList<OpenAiModelInfo> Data);

public sealed record OpenAiModelInfo(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("object")] string Object,
    [property: JsonPropertyName("created")] long Created,
    [property: JsonPropertyName("owned_by")] string OwnedBy,
    [property: JsonPropertyName("name")] string Name);

public static class ListModelsEndpoint
{
    [Authorize(Policy = Policies.ApiChat)]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting(Auth.PasswordRateLimit.ApiV1Policy)]
    [WolverineGet("/v1/models")]
    public static async Task<OpenAiModelList> Get(
        [NotBody] Person caller,
        IQuerySession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var agents = await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId && a.ArchivedAt == null
                && a.Runtime != AgentRuntimeKind.ExternalAcp
                && (a.OwnerPersonId == null || a.OwnerPersonId == caller.Id))
            .OrderBy(a => a.Id)
            .ToListAsync(ct);

        var callerGroupIds = caller.Role == OrgRole.Admin
            ? (IReadOnlySet<Guid>)new HashSet<Guid>()
            : await RoomRules.CallerGroupIdsAsync(session, caller.OrgId, caller.Id, ct);

        var created = clock.GetUtcNow().ToUnixTimeSeconds();
        var data = agents
            .Where(a => GroupAccess.CanAccessAgent(a, caller.Id, caller.Role, callerGroupIds))
            .Select(a => new OpenAiModelInfo(
                a.Id,
                "model",
                created,
                "meshstead",
                a.DisplayName))
            .ToList();

        return new OpenAiModelList("list", data);
    }
}
