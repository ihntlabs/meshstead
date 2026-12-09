using Meshstead.Secrets;

namespace Meshstead.Memories;

/// <summary>
/// Prepares search/trigger text before sending it to an external embedder: lists held secrets (failing closed),
/// strips ANSI escapes, scrubs held secrets and well-known key shapes, and returns <see langword="null"/> if
/// any secret or key shape was found.
/// </summary>
public static class MemoryQueryScrubber
{
    public static async Task<string?> ScrubAsync(string text, IEnumerable<IKnownSecrets> secrets, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var rawListed = new List<string>();
        HeldSecrets held;
        try
        {
            var listed = new List<string>();
            foreach (var source in secrets)
            {
                var items = await source.ListAsync(ct);
                rawListed.AddRange(items);
                listed.AddRange(source.ForContent(items));
            }
            held = HeldSecrets.Of(listed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }

        if (KeyShapes.Carries(text, rawListed)) return null;

        var cleaned = AnswerText.Clean(text, held, out var removed, out var masked);
        if (removed > 0 || masked > 0
            || cleaned.Contains(SecretForms.Removed, StringComparison.Ordinal)
            || cleaned.Contains(SecretForms.Unchecked, StringComparison.Ordinal))
            return null;

        var line = MemoryStore.Line(cleaned);
        return line.Length == 0 ? null : line;
    }

    public static Task<(float[]? Vector, string? Key)> EmbedQueryAsync(string text, IEmbedder embedder,
        IEnumerable<IKnownSecrets> secrets, CancellationToken ct) =>
        EmbedQueryAsync(Guid.Empty, text, embedder, secrets, ct);

    public static async Task<(float[]? Vector, string? Key)> EmbedQueryAsync(Guid orgId, string text, IEmbedder embedder,
        IEnumerable<IKnownSecrets> secrets, CancellationToken ct)
    {
        var scrubbed = await ScrubAsync(text, secrets, ct);
        if (scrubbed is null) return (null, null);

        var batch = orgId == Guid.Empty
            ? await embedder.EmbedAsync([scrubbed], ct)
            : await embedder.EmbedAsync(orgId, [scrubbed], ct);
        return batch is { Vectors.Length: > 0 } ? (batch.Vectors[0], batch.Key) : (null, null);
    }
}
