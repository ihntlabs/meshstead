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

    public static async Task HandleAsync(
        EmbedKnowledgeDocument msg,
        IDocumentSession session,
        KnowledgeStore knowledge,
        IEmbedder embedder,
        CancellationToken ct)
    {
        if (embedder is NoEmbedder) return;

        var doc = await knowledge.GetDocumentAsync(msg.OrgId, msg.DocumentId, ct);
        if (doc is null || !string.Equals(doc.ContentHash, msg.ContentHash, StringComparison.Ordinal))
            return;

        var chunks = await knowledge.GetChunksForDocumentAsync(msg.OrgId, msg.DocumentId, ct);
        if (chunks.Count == 0) return;

        var embeddings = new Dictionary<Guid, float[]>(chunks.Count);
        string? embeddingKey = null;

        for (var i = 0; i < chunks.Count; i += BatchSize)
        {
            var batch = chunks.Skip(i).Take(BatchSize).ToList();
            var texts = batch.Select(c =>
                string.IsNullOrEmpty(c.HeadingPath)
                    ? $"{c.DocumentTitle}\n{c.Text}"
                    : $"{c.DocumentTitle} ({c.HeadingPath})\n{c.Text}").ToList();

            var result = await embedder.EmbedAsync(texts, ct);
            if (result is null || result.Vectors.Length != batch.Count || string.IsNullOrWhiteSpace(result.Key))
                return;

            embeddingKey ??= result.Key;
            if (!string.Equals(embeddingKey, result.Key, StringComparison.Ordinal))
                return;

            for (var j = 0; j < batch.Count; j++)
            {
                if (result.Vectors[j] is { Length: > 0 } vec)
                    embeddings[batch[j].Id] = vec;
            }
        }

        if (embeddingKey is null || embeddings.Count == 0) return;

        var updated = await knowledge.UpdateChunkEmbeddingsAsync(
            session, msg.OrgId, msg.DocumentId, msg.ContentHash, embeddingKey, embeddings, ct);
        if (updated)
            await session.SaveChangesAsync(ct);
    }
}
