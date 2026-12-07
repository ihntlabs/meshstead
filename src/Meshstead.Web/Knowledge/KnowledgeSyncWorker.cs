using System.Collections.Concurrent;
using Marten;
using Meshstead.Knowledge;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshstead.Web.Knowledge;

/// <summary>
/// Coordinates Knowledge collection syncs with per-collection locking so manual triggers,
/// webhooks, and the background <see cref="KnowledgeSyncWorker"/> never run concurrently on the same collection.
/// </summary>
public sealed class KnowledgeSyncCoordinator(IServiceScopeFactory scopes, ILogger<KnowledgeSyncCoordinator> logger)
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();

    public async Task<KnowledgeSyncResult?> SyncCollectionAsync(Guid collectionId, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(collectionId, _ => new SemaphoreSlim(1, 1));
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

/// <summary>Polls due Directory and Git knowledge collections on <see cref="KnowledgeSyncOptions.PollIntervalSeconds"/>.</summary>
public sealed class KnowledgeSyncWorker(
    IServiceScopeFactory scopes,
    KnowledgeSyncCoordinator coordinator,
    IOptions<KnowledgeSyncOptions> options,
    TimeProvider clock,
    ILogger<KnowledgeSyncWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(5, options.Value.PollIntervalSeconds));
        using var timer = new PeriodicTimer(interval);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<KnowledgeStore>();
                var due = await store.ListDueSyncCollectionsAsync(clock.GetUtcNow(), stoppingToken);

                foreach (var col in due)
                {
                    if (stoppingToken.IsCancellationRequested) break;
                    try
                    {
                        await coordinator.SyncCollectionAsync(col.Id, stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "Scheduled knowledge sync failed for collection {CollectionId}", col.Id);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "KnowledgeSyncWorker poll iteration failed");
            }
        }
    }
}
