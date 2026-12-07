namespace Meshstead.Memories;

/// <summary>
/// Per-organization runtime configuration for semantic recall embeddings (<see cref="OrgId"/> is the Marten identity).
/// Overrides startup <c>Meshstead:Memory:Embeddings</c> when present.
/// </summary>
public sealed class EmbeddingConfig
{
    public const int MaxModelLength = 128;

    public Guid OrgId { get; set; }

    public bool Disabled { get; set; }

    public string? Provider { get; set; }

    public string? Model { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid UpdatedBy { get; set; }
}

/// <summary>Effective embedding configuration status for an organization.</summary>
public sealed record EmbeddingStatus(bool Enabled, string? Provider, string? Model, string Source);

/// <summary>Invalidates any cached runtime embedding configuration so updates take effect immediately.</summary>
public interface IEmbeddingCacheInvalidator
{
    void InvalidateCache();
}
