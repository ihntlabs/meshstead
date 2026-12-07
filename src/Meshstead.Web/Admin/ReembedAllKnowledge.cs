using Meshstead.Knowledge;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record ReembedAllResponse(int CollectionsQueued, int DocumentsQueued);

public static class ReembedAllKnowledgeEndpoint
{
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/embeddings/reembed")]
    public static async Task<IResult> Post(
        [NotBody] Person caller,
        DynamicEmbedder embedder,
        KnowledgeStore knowledge,
        IMessageBus bus,
        CancellationToken ct)
    {
        var status = await embedder.ResolveStatusAsync(caller.OrgId, ct);
        if (!status.Enabled)
            return TypedResults.Problem(Refusals.BadRequest("Configure and enable an embedding model before re-embedding."));

        var collections = await knowledge.ListAllCollectionsInOrgAsync(caller.OrgId, ct);
        var collectionsQueued = 0;
        var documentsQueued = 0;

        foreach (var col in collections)
        {
            var manifest = await knowledge.ListDocumentManifestAsync(caller.OrgId, col.Id, ct);
            if (manifest.Count == 0) continue;

            collectionsQueued++;
            foreach (var (docId, _, contentHash) in manifest)
            {
                await bus.PublishAsync(new EmbedKnowledgeDocument(caller.OrgId, col.Id, docId, contentHash));
                documentsQueued++;
            }
        }

        return TypedResults.Ok(new ReembedAllResponse(collectionsQueued, documentsQueued));
    }
}
