using Marten;
using Meshstead.ApiKeys;
using Meshstead.Orgs;
using Wolverine.Http;

namespace Meshstead.Web.ApiKeys;

public sealed record ApiKeySummary(
    Guid Id,
    string Name,
    string KeyPrefix,
    string? DefaultAgentId,
    IReadOnlyList<string> Scopes,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt);

public static class ListApiKeysEndpoint
{
    [WolverineGet("/api/me/api-keys")]
    public static async Task<IReadOnlyList<ApiKeySummary>> Get(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var keys = await session.Query<PersonalApiKey>()
            .Where(k => k.OrgId == caller.OrgId && k.PersonId == caller.Id && k.RevokedAt == null)
            .OrderByDescending(k => k.CreatedAt)
            .ToListAsync(ct);

        return keys.Select(k => new ApiKeySummary(
                k.Id,
                k.Name,
                k.KeyPrefix,
                k.DefaultAgentId,
                k.Scopes is { Count: > 0 } ? k.Scopes : [ApiKeyScopes.Chat],
                k.CreatedAt,
                k.LastUsedAt))
            .ToList();
    }
}
