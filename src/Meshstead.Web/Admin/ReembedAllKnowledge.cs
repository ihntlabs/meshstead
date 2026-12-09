using Meshstead.Knowledge;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record ReembedAllResponse(int CollectionsQueued, int DocumentsQueued);

public static class ReembedAllKnowledgeEndpoint
{
    public static async Task<ProblemDetails> ValidateAsync(
        [NotBody] Person caller,
        DynamicEmbedder embedder,
        CancellationToken ct)
    {
        var status = await embedder.ResolveStatusAsync(caller.OrgId, ct);
        return status.Enabled
            ? WolverineContinue.NoProblems
            : Refusals.BadRequest("Configure and enable an embedding model before re-embedding.");
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/embeddings/reembed")]
    public static async Task<(ReembedAllResponse, OutgoingMessages)> Post(
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        CancellationToken ct)
    {
        var collections = await knowledge.ListAllCollectionsInOrgAsync(caller.OrgId, ct);
        var collectionsQueued = 0;
        var outgoing = new OutgoingMessages();

        foreach (var col in collections)
        {
            var manifest = await knowledge.ListDocumentManifestAsync(caller.OrgId, col.Id, ct);
            if (manifest.Count == 0) continue;

            collectionsQueued++;
            foreach (var (docId, _, contentHash) in manifest)
                outgoing.Add(new EmbedKnowledgeDocument(caller.OrgId, col.Id, docId, contentHash));
        }

        return (new ReembedAllResponse(collectionsQueued, outgoing.Count), outgoing);
    }
}
