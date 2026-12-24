using Marten;
using Meshstead.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meshstead.Web.Channels.Bridges;

/// <summary>Loads enabled <see cref="ChannelBridgeConfig"/> documents into <see cref="ChannelDirectory"/> at startup.</summary>
public sealed class BridgeDirectoryWarmupService(
    IDocumentStore store,
    ChannelDirectory channels,
    ILogger<BridgeDirectoryWarmupService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var q = store.QuerySession();
            var bridges = await q.Query<ChannelBridgeConfig>()
                .Where(b => b.Enabled && b.ProtectedSigningSecret != null)
                .ToListAsync(cancellationToken);

            foreach (var bridge in bridges)
                channels.UpsertBridge(bridge);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not warm ChannelDirectory with configured bridges at startup.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
