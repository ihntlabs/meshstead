using Meshstead.Channels;
using Meshstead.Channels.Telegram;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meshstead.Web.Channels;

/// <summary>Signals the Telegram polling worker immediately when an admin saves, enables, or deletes Telegram config.</summary>
public sealed class TelegramPollingSignal
{
    private readonly object _gate = new();
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource _pollCts = new();
    private long _generation;
    private volatile bool _running;

    public bool IsRunning => _running;

    public long Generation
    {
        get
        {
            lock (_gate) return _generation;
        }
    }

    internal void SetRunning(bool running) => _running = running;

    public CancellationToken BeginAttempt(CancellationToken stoppingToken)
    {
        lock (_gate)
        {
            _pollCts.Dispose();
            _pollCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            return _pollCts.Token;
        }
    }

    public Task WaitForSignalAsync(long sinceGeneration, TimeSpan timeout, CancellationToken ct)
    {
        Task wakeTask;
        lock (_gate)
        {
            if (_generation != sinceGeneration)
                return Task.CompletedTask;
            wakeTask = _wake.Task;
        }
        return Task.WhenAny(wakeTask, Task.Delay(timeout, ct));
    }

    public void NotifyChanged()
    {
        lock (_gate)
        {
            _generation++;
            _wake.TrySetResult();
            _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                _pollCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore race with worker disposal.
            }
        }
    }
}

/// <summary>
/// Long-polling background worker pulling updates from the Telegram Bot API into <see cref="IChannelInboundSink"/>.
/// Automatically starts when an admin saves an enabled bot token and wakes immediately on config changes.
/// </summary>
public sealed class TelegramPollingService(
    ITelegramBotApi api,
    ChannelSecretStore secretStore,
    IChannelInboundSink sink,
    TelegramPollingSignal signal,
    TimeProvider clock,
    IConfiguration configuration,
    ILogger<TelegramPollingService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("Meshstead:Channels:Telegram:PollingEnabled", true))
        {
            signal.SetRunning(false);
            return;
        }

        string? preparedToken = null;
        long offset = 0;
        var backoffSeconds = 2;

        while (!stoppingToken.IsCancellationRequested)
        {
            var attemptGen = signal.Generation;
            try
            {
                var active = await secretStore.ListActiveAsync(TelegramChannel.Id, stoppingToken);
                if (active.Count == 0)
                {
                    signal.SetRunning(false);
                    preparedToken = null;
                    await signal.WaitForSignalAsync(attemptGen, TimeSpan.FromSeconds(30), stoppingToken);
                    continue;
                }

                var token = active[0].Secret;
                var pollCt = signal.BeginAttempt(stoppingToken);

                if (!string.Equals(preparedToken, token, StringComparison.Ordinal))
                {
                    await api.DeleteWebhookAsync(token, pollCt);
                    preparedToken = token;
                    offset = 0;
                }

                signal.SetRunning(true);
                var updates = await api.GetUpdatesAsync(token, offset, 25, pollCt);
                backoffSeconds = 2;

                foreach (var update in updates)
                {
                    offset = Math.Max(offset, update.UpdateId + 1);
                    var now = clock.GetUtcNow();

                    try
                    {
                        if (TelegramUpdateParser.TryParseMessage(update, now, out var inboundMsg) && inboundMsg is not null)
                            await sink.HandleMessageAsync(inboundMsg, stoppingToken);
                        else if (TelegramUpdateParser.TryParseAction(update, now, out var inboundAction) && inboundAction is not null)
                            await sink.HandleActionAsync(inboundAction, stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                    {
                        logger.LogError(ex, "Error processing Telegram update {UpdateId}.", update.UpdateId);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Config changed via TelegramPollingSignal; loop immediately.
                backoffSeconds = 2;
            }
            catch (Exception ex)
            {
                signal.SetRunning(false);
                logger.LogWarning(ex, "Telegram polling error; retrying in {DelaySeconds}s.", backoffSeconds);
                await signal.WaitForSignalAsync(attemptGen, TimeSpan.FromSeconds(backoffSeconds), stoppingToken);
                backoffSeconds = Math.Min(30, backoffSeconds * 2);
            }
        }

        signal.SetRunning(false);
    }
}
