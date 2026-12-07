using Marten;
using Microsoft.Extensions.Options;

namespace Meshstead.Knowledge;

/// <summary>
/// Syncs a <see cref="KnowledgeCollection"/> from a local/mounted directory (e.g. an Obsidian vault)
/// strictly within <see cref="KnowledgeSyncOptions.AllowedSourceRoots"/>.
/// </summary>
public sealed class DirectoryKnowledgeSyncer(
    IOptions<KnowledgeSyncOptions> options,
    TimeProvider clock,
    IKnowledgeEmbeddingDispatcher? embedder = null)
{
    public async Task<KnowledgeSyncResult> SyncAsync(
        IDocumentSession session,
        KnowledgeStore store,
        KnowledgeCollection collection,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var opts = options.Value;

        if (!opts.TryValidateDirectoryPath(collection.Source.DirectoryPath, out var canonicalRoot, out var pathError))
            return await RecordFailureAsync(session, collection, pathError!, now, ct);

        if (!Directory.Exists(canonicalRoot))
            return await RecordFailureAsync(session, collection, $"Directory does not exist: {collection.Source.DirectoryPath}", now, ct);

        return await KnowledgeDirectoryScanner.ScanAndSyncAsync(
            session, store, collection, canonicalRoot, opts, embedder, now, ct);
    }

    private static async Task<KnowledgeSyncResult> RecordFailureAsync(
        IDocumentSession session,
        KnowledgeCollection collection,
        string error,
        DateTimeOffset now,
        CancellationToken ct)
    {
        collection.Source.LastSyncedAt = now;
        collection.Source.LastSyncError = error;
        collection.Source.LastSyncSummary = $"Failed: {error}";
        collection.UpdatedAt = now;
        KnowledgeStore.StoreCollection(session, collection);
        await session.SaveChangesAsync(ct);
        return new KnowledgeSyncResult(0, 0, 0, [error], now);
    }
}
