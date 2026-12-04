using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshstead.Tools.Mcp;

/// <summary>
/// Periodically reaps idle persistent stdio MCP sessions and cleanly shuts down all active MCP process groups when the host stops.
/// </summary>
internal sealed class McpStdioIdleReaper(
    IServiceProvider services,
    IOptions<McpStdioOptions> options,
    TimeProvider time,
    ILogger<McpStdioIdleReaper> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (services.GetService<IMcpStdioClient>() is not McpStdioClient stdioClient)
            return;

        var interval = options.Value.ReaperInterval > TimeSpan.Zero
            ? options.Value.ReaperInterval
            : TimeSpan.FromSeconds(30);

        using var timer = new PeriodicTimer(interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await stdioClient.ReapIdleAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    log.LogWarning("MCP stdio idle reaper pass failed: {ExceptionType}", ex.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (services.GetService<IMcpStdioClient>() is McpStdioClient stdioClient)
            await stdioClient.DisposeAsync();
    }
}
