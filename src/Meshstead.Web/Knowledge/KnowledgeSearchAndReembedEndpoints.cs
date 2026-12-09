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
    public sealed record Plan(string Query, string? Tag);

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

    public static (ProblemDetails, Plan?) Validate(KnowledgeSearchRequest req)
    {
        var query = req.Query?.Trim() ?? "";
        var tag = req.Tag?.Trim().TrimStart('#');
        if (string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(tag))
            return (Refusals.BadRequest("Provide a search query or tag."), null);

        return (WolverineContinue.NoProblems, new Plan(query, tag));
    }

    [WolverinePost("/api/knowledge/collections/{id}/search")]
    public static async Task<KnowledgeSearchResponse> Post(
        Guid id,
        KnowledgeSearchRequest req,
        [NotBody] Plan plan,
        [NotBody] KnowledgeCollection col,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        IEmbedder embedder,
        CancellationToken ct)
    {
        float[]? vector = null;
        string? embeddingKey = null;
        if (!string.IsNullOrWhiteSpace(plan.Query) && embedder is not NoEmbedder)
        {
            var embedded = await embedder.EmbedAsync(caller.OrgId, [plan.Query], ct);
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
            plan.Query,
            vector,
            embeddingKey,
            ct,
            plan.Tag,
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

        return new KnowledgeSearchResponse(hits);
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
    public static async Task<(KnowledgeReembedResponse, OutgoingMessages)> Post(
        Guid id,
        [NotBody] KnowledgeCollection col,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        CancellationToken ct)
    {
        var manifest = await knowledge.ListDocumentManifestAsync(caller.OrgId, col.Id, ct);
        var outgoing = new OutgoingMessages();
        foreach (var (docId, _, contentHash) in manifest)
            outgoing.Add(new EmbedKnowledgeDocument(caller.OrgId, col.Id, docId, contentHash));

        return (new KnowledgeReembedResponse(manifest.Count), outgoing);
    }
}
