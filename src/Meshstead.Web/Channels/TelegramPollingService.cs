using System.Collections.Concurrent;
using Meshstead.Channels;
using Meshstead.Channels.Telegram;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Attributes;

namespace Meshstead.Web.Channels;

/// <summary>Published after a Telegram bot config is saved or deleted so the polling worker reloads post-commit.</summary>
[MessageIdentity("meshstead.channels.telegram-polling-config-changed.v1")]
public sealed record TelegramPollingConfigChanged;

public static class TelegramPollingConfigChangedHandler
{
    public static void Handle(TelegramPollingConfigChanged _, TelegramPollingSignal signal) => signal.NotifyChanged();
}

/// <summary>Signals the Telegram polling worker immediately when an admin saves, enables, or deletes any Telegram bot config.</summary>
public sealed class TelegramPollingSignal
{
    private readonly object _gate = new();
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource _cycleCts = new();
    private long _generation;
    private readonly ConcurrentDictionary<Guid, bool> _runningBots = new();

    public bool AnyRunning => _runningBots.Values.Any(v => v);

    public bool IsRunning(Guid configId) => _runningBots.TryGetValue(configId, out var running) && running;

    public long Generation
    {
        get
        {
            lock (_gate) return _generation;
        }
    }

    internal void SetRunning(Guid configId, bool running) => _runningBots[configId] = running;

    internal void PruneStoppedBots(IReadOnlySet<Guid> activeIds)
    {
        foreach (var key in _runningBots.Keys)
        {
            if (!activeIds.Contains(key))
                _runningBots.TryRemove(key, out _);
        }
    }

    public CancellationToken BeginCycle(CancellationToken stoppingToken)
    {
        lock (_gate)
        {
            _cycleCts.Dispose();
            _cycleCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            return _cycleCts.Token;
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
                _cycleCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore race with worker disposal.
            }
        }
    }
}

/// <summary>
/// Long-polling background worker managing one concurrent poller per enabled Telegram bot
/// (org-wide bot + optional per-agent bots), syncing native bot command menus automatically.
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
    public static readonly IReadOnlyList<ChannelCommand> OrgCommands =
    [
        new("agents", "Switch or view agents"),
        new("rooms", "Jump to a shared room"),
        new("new", "Start a new conversation thread"),
        new("status", "Show active agent, room, and thread"),
        new("stop", "Stop the currently running turn"),
        new("yolo", "Toggle yolo mode (/yolo or /yolo off)"),
        new("help", "Show available commands"),
        new("unlink", "Disconnect this Telegram account"),
    ];

    public static readonly IReadOnlyList<ChannelCommand> AgentCommands =
    [
        new("new", "Start a new conversation thread"),
        new("status", "Show current conversation status"),
        new("stop", "Stop the currently running turn"),
        new("yolo", "Toggle yolo mode (/yolo or /yolo off)"),
        new("help", "Show available commands"),
    ];

    private readonly ConcurrentDictionary<Guid, string> _preparedTokenByConfig = new();
    private readonly ConcurrentDictionary<Guid, long> _offsetByConfig = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("Meshstead:Channels:Telegram:PollingEnabled", true))
            return;

        while (!stoppingToken.IsCancellationRequested)
        {
            var attemptGen = signal.Generation;
            try
            {
                var active = await secretStore.ListActiveAsync(TelegramChannel.Id, stoppingToken);
                signal.PruneStoppedBots(active.Select(x => x.Config.Id).ToHashSet());

                if (active.Count == 0)
                {
                    await signal.WaitForSignalAsync(attemptGen, TimeSpan.FromSeconds(30), stoppingToken);
                    continue;
                }

                var cycleCt = signal.BeginCycle(stoppingToken);
                var tasks = active.Select(item => PollSingleBotAsync(item.Config, item.Secret, cycleCt)).ToArray();
                await Task.WhenAll(tasks);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Config changed via TelegramPollingSignal; reload active bots immediately.
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Telegram polling coordinator error; waiting before restart.");
                await signal.WaitForSignalAsync(attemptGen, TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task PollSingleBotAsync(ChannelConfig cfg, string token, CancellationToken cycleCt)
    {
        var backoffSeconds = 2;

        while (!cycleCt.IsCancellationRequested)
        {
            try
            {
                if (!_preparedTokenByConfig.TryGetValue(cfg.Id, out var prevToken)
                    || !string.Equals(prevToken, token, StringComparison.Ordinal))
                {
                    await api.DeleteWebhookAsync(token, cycleCt);
                    await api.SetMyCommandsAsync(
                        token,
                        string.IsNullOrEmpty(cfg.AgentId) ? OrgCommands : AgentCommands,
                        cycleCt);
                    _preparedTokenByConfig[cfg.Id] = token;
                    _offsetByConfig[cfg.Id] = 0;
                }

                signal.SetRunning(cfg.Id, true);
                var offset = _offsetByConfig.GetValueOrDefault(cfg.Id, 0);
                var updates = await api.GetUpdatesAsync(token, offset, 25, cycleCt);
                backoffSeconds = 2;

                foreach (var update in updates)
                {
                    offset = Math.Max(offset, update.UpdateId + 1);
                    _offsetByConfig[cfg.Id] = offset;
                    var now = clock.GetUtcNow();

                    try
                    {
                        if (TelegramUpdateParser.TryParseMessage(update, now, out var inboundMsg, cfg.AgentId) && inboundMsg is not null)
                            await sink.HandleMessageAsync(inboundMsg, cycleCt);
                        else if (TelegramUpdateParser.TryParseAction(update, now, out var inboundAction, cfg.AgentId) && inboundAction is not null)
                            await sink.HandleActionAsync(inboundAction, cycleCt);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cycleCt.IsCancellationRequested)
                    {
                        logger.LogError(ex, "Error processing Telegram update {UpdateId} on bot {ConfigId}.", update.UpdateId, cfg.Id);
                    }
                }
            }
            catch (OperationCanceledException) when (cycleCt.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                signal.SetRunning(cfg.Id, false);
                logger.LogWarning(ex, "Telegram polling error for bot {ConfigId}; retrying in {DelaySeconds}s.", cfg.Id, backoffSeconds);
                await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), cycleCt);
                backoffSeconds = Math.Min(30, backoffSeconds * 2);
            }
        }

        signal.SetRunning(cfg.Id, false);
    }
}
