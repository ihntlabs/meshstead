namespace Meshstead.Memories;

/// <summary>
/// Configuration for optional semantic recall embeddings (<c>Meshstead:Memory:Embeddings</c>). When either
/// <see cref="Provider"/> or <see cref="Model"/> is unset, embedding is disabled and recall uses full-text + recency only.
/// </summary>
public sealed class EmbeddingSettings
{
    public const string Section = "Meshstead:Memory:Embeddings";

    public string? Provider { get; set; }
    public string? Model { get; set; }

    public bool Configured => !string.IsNullOrWhiteSpace(Provider) && !string.IsNullOrWhiteSpace(Model);
}
