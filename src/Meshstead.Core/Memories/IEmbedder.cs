namespace Meshstead.Memories;

/// <summary>
/// A batch of normalized embedding vectors keyed by <c>"{provider}/{model}/{dims}"</c>.
/// </summary>
public sealed record EmbeddingBatch(string Key, float[][] Vectors);

/// <summary>
/// Embeds text into a dense vector space for semantic memory recall. Returns <see langword="null"/> when unconfigured,
/// failed, timed out, or malformed; never throws except cancellation.
/// </summary>
public interface IEmbedder
{
    Task<EmbeddingBatch?> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct);

    /// <summary>Org-scoped overload; defaults to <see cref="EmbedAsync(IReadOnlyList{string}, CancellationToken)"/> for single-config embedders.</summary>
    Task<EmbeddingBatch?> EmbedAsync(Guid orgId, IReadOnlyList<string> texts, CancellationToken ct) =>
        EmbedAsync(texts, ct);
}

/// <summary>Default no-op embedder when no embedding provider/model is configured.</summary>
public sealed class NoEmbedder : IEmbedder
{
    public Task<EmbeddingBatch?> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
        Task.FromResult<EmbeddingBatch?>(null);
}
