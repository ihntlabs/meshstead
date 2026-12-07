using Meshstead.Knowledge;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Knowledge;

public sealed record KnowledgeSearchRequest(
    string? Query = null,
    string? Tag = null,
    int? Limit = null);

public sealed record KnowledgeSearchHitView(
    Guid ChunkId,
    Guid DocumentId,
    string DocumentPath,
    string DocumentTitle,
    string HeadingPath,
    IReadOnlyList<string> Tags,
    int ChunkIndex,
    string Text);

public sealed record KnowledgeSearchResponse(IReadOnlyList<KnowledgeSearchHitView> Results);

public sealed record KnowledgeReembedResponse(int Queued);

public static class SearchKnowledgeCollectionEndpoint
{
    public static async Task<(ProblemDetails, KnowledgeCollection?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, col, _) = await KnowledgeAccess.LoadReadableAsync(id, caller, knowledge, snapshots, ct);
        return (problem, col);
    }

    [WolverinePost("/api/knowledge/collections/{id}/search")]
    public static async Task<IResult> Post(
        Guid id,
        KnowledgeSearchRequest req,
        [NotBody] KnowledgeCollection col,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        IEmbedder embedder,
        CancellationToken ct)
    {
        var query = req.Query?.Trim() ?? "";
        var tag = req.Tag?.Trim().TrimStart('#');
        if (string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(tag))
            return TypedResults.Problem(Refusals.BadRequest("Provide a search query or tag."));

        float[]? vector = null;
        string? embeddingKey = null;
        if (!string.IsNullOrWhiteSpace(query) && embedder is not NoEmbedder)
        {
            var embedded = await embedder.EmbedAsync([query], ct);
            if (embedded is { Vectors.Length: > 0 } && embedded.Vectors[0] is { Length: > 0 } v)
            {
                vector = v;
                embeddingKey = embedded.Key;
            }
        }

        var limit = req.Limit ?? KnowledgeStore.DefaultSearchLimit;
        var chunks = await knowledge.SearchAsync(
            new OrgId(caller.OrgId),
            [col.Id],
            query,
            vector,
            embeddingKey,
            ct,
            tag,
            limit);

        var hits = chunks.Select(c => new KnowledgeSearchHitView(
            c.Id,
            c.DocumentId,
            c.DocumentPath,
            c.DocumentTitle,
            c.HeadingPath,
            [.. c.Tags],
            c.ChunkIndex,
            c.Text)).ToList();

        return TypedResults.Ok(new KnowledgeSearchResponse(hits));
    }
}

public static class ReembedKnowledgeCollectionEndpoint
{
    public static async Task<(ProblemDetails, KnowledgeCollection?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, col, _) = await KnowledgeAccess.LoadManageableAsync(id, caller, knowledge, snapshots, ct);
        return (problem, col);
    }

    [WolverinePost("/api/knowledge/collections/{id}/reembed")]
    public static async Task<KnowledgeReembedResponse> Post(
        Guid id,
        [NotBody] KnowledgeCollection col,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        IMessageBus bus,
        CancellationToken ct)
    {
        var manifest = await knowledge.ListDocumentManifestAsync(caller.OrgId, col.Id, ct);
        foreach (var (docId, _, contentHash) in manifest)
            await bus.PublishAsync(new EmbedKnowledgeDocument(caller.OrgId, col.Id, docId, contentHash));

        return new KnowledgeReembedResponse(manifest.Count);
    }
}
