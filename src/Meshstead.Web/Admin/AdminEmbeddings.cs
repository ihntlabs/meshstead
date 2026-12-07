using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>Admin view of the organization's embedding configuration.</summary>
public sealed record EmbeddingsView(
    bool Enabled,
    string? Provider,
    string? Model,
    string Source,
    DateTimeOffset? UpdatedAt);

public static class AdminEmbeddingsEndpoint
{
    public static Task<EmbeddingConfig?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<EmbeddingConfig>(caller.OrgId, ct);

    [Authorize(Policy = Policies.Admin)]
    [NonTransactional]
    [WolverineGet("/api/admin/embeddings")]
    public static async Task<EmbeddingsView> Get(
        [NotBody] EmbeddingConfig? stored,
        [NotBody] Person caller,
        DynamicEmbedder embedder,
        CancellationToken ct)
    {
        var status = await embedder.ResolveStatusAsync(caller.OrgId, ct);
        return new EmbeddingsView(
            status.Enabled,
            status.Provider,
            status.Model,
            status.Source,
            stored?.UpdatedAt);
    }
}
