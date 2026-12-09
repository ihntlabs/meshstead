using Marten;
using Meshstead.Knowledge;
using Meshstead.Memories;
using Meshstead.Messages;

namespace Meshstead.Agent.Knowledge;

/// <summary>
/// Embeds all chunks of a <see cref="KnowledgeDocument"/> in batches via <see cref="IEmbedder"/>,
/// verifying <see cref="EmbedKnowledgeDocument.ContentHash"/> still matches before writing.
/// No-op when <see cref="IEmbedder"/> is <see cref="NoEmbedder"/> or returns null.
/// </summary>
public static class EmbedKnowledgeDocumentHandler
{
    public const int BatchSize = 32;

    public sealed record EmbeddingPlan(string EmbeddingKey, Dictionary<Guid, float[]> Embeddings);

    /// <summary>
    /// Reads the document/chunks via <see cref="KnowledgeStore"/> (<see cref="IQuerySession"/>) and calls
    /// <see cref="IEmbedder.EmbedAsync"/> outside any write transaction.
    /// </summary>
    public static async Task<EmbeddingPlan?> LoadAsync(
        EmbedKnowledgeDocument msg,
        KnowledgeStore knowledge,
        IEmbedder embedder,
        CancellationToken ct)
    {
        if (embedder is NoEmbedder) return null;

        var doc = await knowledge.GetDocumentAsync(msg.OrgId, msg.DocumentId, ct);
        if (doc is null || !string.Equals(doc.ContentHash, msg.ContentHash, StringComparison.Ordinal))
            return null;

        var chunks = await knowledge.GetChunksForDocumentAsync(msg.OrgId, msg.DocumentId, ct);
        if (chunks.Count == 0) return null;

        var embeddings = new Dictionary<Guid, float[]>(chunks.Count);
        string? embeddingKey = null;

        for (var i = 0; i < chunks.Count; i += BatchSize)
        {
            var batch = chunks.Skip(i).Take(BatchSize).ToList();
            var texts = batch.Select(c =>
                string.IsNullOrEmpty(c.HeadingPath)
                    ? $"{c.DocumentTitle}\n{c.Text}"
                    : $"{c.DocumentTitle} ({c.HeadingPath})\n{c.Text}").ToList();

            var result = await embedder.EmbedAsync(msg.OrgId, texts, ct);
            if (result is null || result.Vectors.Length != batch.Count || string.IsNullOrWhiteSpace(result.Key))
                return null;

            embeddingKey ??= result.Key;
            if (!string.Equals(embeddingKey, result.Key, StringComparison.Ordinal))
                return null;

            for (var j = 0; j < batch.Count; j++)
            {
                if (result.Vectors[j] is { Length: > 0 } vec)
                    embeddings[batch[j].Id] = vec;
            }
        }

        if (embeddingKey is null || embeddings.Count == 0) return null;

        return new EmbeddingPlan(embeddingKey, embeddings);
    }

    public static async Task HandleAsync(
        EmbedKnowledgeDocument msg,
        EmbeddingPlan? plan,
        IDocumentSession session,
        KnowledgeStore knowledge,
        CancellationToken ct)
    {
        if (plan is null) return;

        // Recheck ContentHash inside the write transaction so stale embeddings never overwrite newer edits.
        await knowledge.UpdateChunkEmbeddingsAsync(
            session, msg.OrgId, msg.DocumentId, msg.ContentHash, plan.EmbeddingKey, plan.Embeddings, ct);
    }
}
