using Meshstead.Knowledge;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Providers;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Knowledge;

public sealed record KnowledgeChunkView(
    Guid Id,
    int ChunkIndex,
    string HeadingPath,
    IReadOnlyList<string> Tags,
    string Text,
    int CharCount,
    string Status,
    string? EmbeddingKey,
    int Dimensions);

public sealed record KnowledgeDocumentChunksView(
    Guid DocumentId,
    string Path,
    bool EmbeddingsConfigured,
    string? ActiveEmbeddingKey,
    int TotalChunks,
    int EmbeddedChunks,
    int StaleChunks,
    IReadOnlyList<KnowledgeChunkView> Chunks);

public static class GetKnowledgeDocumentChunksEndpoint
{
    public static async Task<(ProblemDetails, KnowledgeDocument?)> LoadAsync(
        Guid id,
        string path,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, col, _) = await KnowledgeAccess.LoadReadableAsync(id, caller, knowledge, snapshots, ct);
        if (col is null) return (problem, null);

        if (!KnowledgeDocument.TryNormalizePath(path, out var normalized, out var error))
            return (Refusals.BadRequest(error!), null);

        var doc = await knowledge.GetDocumentByPathAsync(caller.OrgId, col.Id, normalized, ct);
        if (doc is null)
            return (Refusals.NotFound(), null);

        return (WolverineContinue.NoProblems, doc);
    }

    [NonTransactional]
    [WolverineGet("/api/knowledge/collections/{id}/documents/chunks")]
    public static async Task<KnowledgeDocumentChunksView> Get(
        Guid id,
        [NotBody] KnowledgeDocument doc,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        DynamicEmbedder? embedder,
        CancellationToken ct)
    {
        var chunks = await knowledge.GetChunksForDocumentAsync(caller.OrgId, doc.Id, ct);
        var status = embedder is not null
            ? await embedder.ResolveStatusAsync(caller.OrgId, ct)
            : new EmbeddingStatus(false, null, null, "off");

        var activePrefix = status.Enabled && !string.IsNullOrWhiteSpace(status.Provider) && !string.IsNullOrWhiteSpace(status.Model)
            ? $"{status.Provider}/{status.Model}"
            : null;

        string? activeEmbeddingKey = activePrefix;
        if (activePrefix is not null)
        {
            var matchedKey = chunks
                .Select(c => c.EmbeddingKey)
                .FirstOrDefault(k => !string.IsNullOrWhiteSpace(k) && MatchesActiveModel(k, activePrefix));
            if (matchedKey is not null)
                activeEmbeddingKey = matchedKey;
        }

        var embeddedCount = 0;
        var staleCount = 0;
        var views = new List<KnowledgeChunkView>(chunks.Count);

        foreach (var chunk in chunks)
        {
            var dims = chunk.Embedding?.Length ?? 0;
            var hasVector = dims > 0 && !string.IsNullOrWhiteSpace(chunk.EmbeddingKey);
            string chunkStatus;
            if (!hasVector)
            {
                chunkStatus = "missing";
            }
            else if (activePrefix is not null && MatchesActiveModel(chunk.EmbeddingKey!, activePrefix))
            {
                chunkStatus = "embedded";
                embeddedCount++;
            }
            else
            {
                chunkStatus = "stale";
                staleCount++;
            }

            views.Add(new KnowledgeChunkView(
                chunk.Id,
                chunk.ChunkIndex,
                chunk.HeadingPath,
                [.. chunk.Tags],
                chunk.Text,
                chunk.Text.Length,
                chunkStatus,
                chunk.EmbeddingKey,
                dims));
        }

        return new KnowledgeDocumentChunksView(
            doc.Id,
            doc.Path,
            status.Enabled,
            activeEmbeddingKey,
            chunks.Count,
            embeddedCount,
            staleCount,
            views);
    }

    private static bool MatchesActiveModel(string embeddingKey, string activePrefix) =>
        string.Equals(embeddingKey, activePrefix, StringComparison.Ordinal)
        || embeddingKey.StartsWith(activePrefix + "/", StringComparison.Ordinal);
}

public static class ReembedKnowledgeDocumentEndpoint
{
    public static async Task<(ProblemDetails, KnowledgeCollection?, KnowledgeDocument?)> LoadAsync(
        Guid id,
        string path,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, col, _) = await KnowledgeAccess.LoadManageableAsync(id, caller, knowledge, snapshots, ct);
        if (col is null) return (problem, null, null);

        if (!KnowledgeDocument.TryNormalizePath(path, out var normalized, out var error))
            return (Refusals.BadRequest(error!), null, null);

        var doc = await knowledge.GetDocumentByPathAsync(caller.OrgId, col.Id, normalized, ct);
        if (doc is null)
            return (Refusals.NotFound(), null, null);

        return (WolverineContinue.NoProblems, col, doc);
    }

    [WolverinePost("/api/knowledge/collections/{id}/documents/reembed")]
    public static (KnowledgeReembedResponse, OutgoingMessages) Post(
        Guid id,
        [NotBody] KnowledgeCollection col,
        [NotBody] KnowledgeDocument doc,
        [NotBody] Person caller) =>
        (new KnowledgeReembedResponse(1), [new EmbedKnowledgeDocument(caller.OrgId, col.Id, doc.Id, doc.ContentHash)]);
}
