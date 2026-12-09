using Marten;
using Meshstead.Knowledge;
using Meshstead.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolverine;

namespace Meshstead.Web.Knowledge;

public static class KnowledgeSyncSchedule
{
    public const string TickScheduleName = "knowledge-sync-tick";
    public const string Queue = "knowledge-sync";

    public static string CronForPollIntervalSeconds(int pollIntervalSeconds)
    {
        var clampedSeconds = Math.Max(5, pollIntervalSeconds);
        var minutes = Math.Max(1, (int)Math.Ceiling(clampedSeconds / 60.0));
        return minutes switch
        {
            1 => "* * * * *",
            < 60 => $"*/{minutes} * * * *",
            _ => "0 * * * *",
        };
    }
}

/// <summary>
/// Coordinates Knowledge collection syncs with bounded striped locking so manual triggers,
/// webhooks, and scheduled <see cref="SyncKnowledgeCollection"/> runs never execute concurrently on the same collection.
/// </summary>
public sealed class KnowledgeSyncCoordinator(IServiceScopeFactory scopes, ILogger<KnowledgeSyncCoordinator> logger)
{
    private const int LockStripes = 64;
    private readonly SemaphoreSlim[] _stripes = [.. Enumerable.Range(0, LockStripes).Select(_ => new SemaphoreSlim(1, 1))];

    public async Task<KnowledgeSyncResult?> SyncCollectionAsync(Guid collectionId, CancellationToken ct)
    {
        var gate = _stripes[(collectionId.GetHashCode() & 0x7FFF_FFFF) % LockStripes];
        await gate.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            var store = scope.ServiceProvider.GetRequiredService<KnowledgeStore>();

            var collection = await store.GetCollectionByIdForSystemAsync(collectionId, ct);
            if (collection is null || collection.Source.Kind == KnowledgeSourceKind.Manual)
                return null;

            return collection.Source.Kind switch
            {
                KnowledgeSourceKind.Directory => await scope.ServiceProvider
                    .GetRequiredService<DirectoryKnowledgeSyncer>()
                    .SyncAsync(session, store, collection, ct),
                KnowledgeSourceKind.Git => await scope.ServiceProvider
                    .GetRequiredService<GitKnowledgeSyncer>()
                    .SyncAsync(session, store, collection, ct),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Knowledge sync failed for collection {CollectionId}", collectionId);
            throw;
        }
        finally
        {
            gate.Release();
        }
    }
}

/// <summary>Loads due Directory and Git knowledge collections on each recurring tick and fans out per-collection sync messages.</summary>
public static class KnowledgeSyncTickHandler
{
    public static Task<IReadOnlyList<KnowledgeCollection>> LoadAsync(
        KnowledgeSyncTick _,
        KnowledgeStore store,
        TimeProvider clock,
        CancellationToken ct) =>
        store.ListDueSyncCollectionsAsync(clock.GetUtcNow(), ct);

    public static OutgoingMessages Handle(KnowledgeSyncTick _, IReadOnlyList<KnowledgeCollection> due)
    {
        var outgoing = new OutgoingMessages();
        foreach (var col in due)
            outgoing.Add(new SyncKnowledgeCollection(col.Id));
        return outgoing;
    }
}

/// <summary>Runs a scheduled <see cref="SyncKnowledgeCollection"/> partitioned by <see cref="SyncKnowledgeCollection.CollectionId"/>.</summary>
public static class SyncKnowledgeCollectionHandler
{
    public static async Task HandleAsync(
        SyncKnowledgeCollection msg,
        KnowledgeSyncCoordinator coordinator,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            await coordinator.SyncCollectionAsync(msg.CollectionId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Scheduled knowledge sync failed for collection {CollectionId}", msg.CollectionId);
        }
    }
}
