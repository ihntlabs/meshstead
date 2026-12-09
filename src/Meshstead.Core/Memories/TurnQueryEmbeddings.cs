using Meshstead.Secrets;

namespace Meshstead.Memories;

/// <summary>
/// Bounded per-turn cache of query embeddings so multi-step tool turns embed an unchanged trigger at most once,
/// while still scrubbing against current <see cref="IKnownSecrets"/> on every step so a newly added secret fails closed.
/// Caches <see langword="null"/> results too so a timed-out or failing embedder stalls step 1 at most once.
/// </summary>
public sealed class TurnQueryEmbeddings
{
    public const int MaxEntries = 256;

    private readonly Lock _lock = new();
    private readonly Dictionary<(Guid TurnId, string Text), (float[]? Vector, string? Key)> _cache = new();
    private readonly Queue<(Guid TurnId, string Text)> _order = new();

    public Task<(float[]? Vector, string? Key)> GetOrEmbedAsync(Guid turnId, string triggerText,
        IEmbedder embedder, IEnumerable<IKnownSecrets> secrets, CancellationToken ct) =>
        GetOrEmbedAsync(Guid.Empty, turnId, triggerText, embedder, secrets, ct);

    public async Task<(float[]? Vector, string? Key)> GetOrEmbedAsync(Guid orgId, Guid turnId, string triggerText,
        IEmbedder embedder, IEnumerable<IKnownSecrets> secrets, CancellationToken ct)
    {
        var scrubbed = await MemoryQueryScrubber.ScrubAsync(triggerText, secrets, ct);
        if (scrubbed is null) return (null, null);

        var cacheKey = (turnId, scrubbed);
        lock (_lock)
        {
            if (_cache.TryGetValue(cacheKey, out var cached)) return cached;
        }

        var batch = orgId == Guid.Empty
            ? await embedder.EmbedAsync([scrubbed], ct)
            : await embedder.EmbedAsync(orgId, [scrubbed], ct);
        var entry = batch is { Vectors.Length: > 0 } ? (batch.Vectors[0], (string?)batch.Key) : ((float[]?)null, (string?)null);

        lock (_lock)
        {
            if (!_cache.ContainsKey(cacheKey))
            {
                if (_cache.Count >= MaxEntries && _order.TryDequeue(out var oldest))
                    _cache.Remove(oldest);
                _cache[cacheKey] = entry;
                _order.Enqueue(cacheKey);
            }
        }

        return entry;
    }
}
