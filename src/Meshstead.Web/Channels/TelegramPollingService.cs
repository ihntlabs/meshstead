using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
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
        }
    }
}

/// <summary>
/// Long-polling background worker managing one independently supervised poller per enabled Telegram bot
/// (org-wide bot + optional per-agent bots), hot-reloading added/updated/deleted bots without interrupting unchanged bots.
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

    private sealed record SupervisedBot(Task Task, CancellationTokenSource Cts, string SecretFingerprint);

    private readonly ConcurrentDictionary<Guid, string> _preparedTokenByConfig = new();
    private readonly ConcurrentDictionary<Guid, long> _offsetByConfig = new();
    private readonly Dictionary<Guid, SupervisedBot> _supervised = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("Meshstead:Channels:Telegram:PollingEnabled", true))
            return;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var attemptGen = signal.Generation;
                try
                {
                    await ReconcileAsync(stoppingToken);
                    await signal.WaitForSignalAsync(attemptGen, TimeSpan.FromSeconds(30), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Telegram polling coordinator error; retrying in 5s.");
                    await signal.WaitForSignalAsync(attemptGen, TimeSpan.FromSeconds(5), stoppingToken);
                }
            }
        }
        finally
        {
            await StopAllBotsAsync();
        }
    }

    private async Task ReconcileAsync(CancellationToken stoppingToken)
    {
        var active = await secretStore.ListActiveAsync(TelegramChannel.Id, stoppingToken);
        var desired = active.ToDictionary(x => x.Config.Id, x => (x.Config, x.Secret, Fingerprint: Fingerprint(x.Config, x.Secret)));

        // Stop deleted, disabled, or credential-changed bots without touching unchanged bots.
        var toStop = new List<(Guid Id, SupervisedBot Bot, bool Removed)>();
        foreach (var (id, bot) in _supervised)
        {
            if (!desired.TryGetValue(id, out var target))
                toStop.Add((id, bot, Removed: true));
            else if (!string.Equals(bot.SecretFingerprint, target.Fingerprint, StringComparison.Ordinal) || bot.Task.IsCompleted)
                toStop.Add((id, bot, Removed: false));
        }

        foreach (var (id, bot, removed) in toStop)
        {
            _supervised.Remove(id);
            await StopBotAsync(id, bot, stoppingToken);
            _preparedTokenByConfig.TryRemove(id, out _);
            _offsetByConfig.TryRemove(id, out _);
            if (removed)
                logger.LogInformation("Telegram bot {ConfigId} stopped and removed from supervision.", id);
            else
                logger.LogInformation("Telegram bot {ConfigId} stopped for live config reload.", id);
        }

        signal.PruneStoppedBots(desired.Keys.ToHashSet());

        // Start newly added or reloaded bots.
        foreach (var (id, (cfg, secret, fingerprint)) in desired)
        {
            if (_supervised.ContainsKey(id)) continue;

            var botCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var task = PollSingleBotAsync(cfg, secret, botCts.Token);
            _supervised[id] = new SupervisedBot(task, botCts, fingerprint);
            logger.LogInformation("Telegram bot {ConfigId} ({BotKey}) started.", id, cfg.BotKey);
        }
    }

    private async Task StopBotAsync(Guid configId, SupervisedBot bot, CancellationToken stoppingToken)
    {
        try
        {
            await bot.Cts.CancelAsync();
            await bot.Task.WaitAsync(TimeSpan.FromSeconds(5), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Expected on cancellation.
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Timed out waiting for Telegram bot {ConfigId} to stop during hot-reload.", configId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Telegram bot {ConfigId} ended with an error while stopping.", configId);
        }
        finally
        {
            bot.Cts.Dispose();
            signal.SetRunning(configId, false);
        }
    }

    private async Task StopAllBotsAsync()
    {
        foreach (var (_, bot) in _supervised)
        {
            try { await bot.Cts.CancelAsync(); } catch (ObjectDisposedException) { }
        }

        foreach (var (id, bot) in _supervised)
        {
            try
            {
                await bot.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // Ignore shutdown cancellation/timeout errors.
            }
            finally
            {
                bot.Cts.Dispose();
                signal.SetRunning(id, false);
            }
        }

        _supervised.Clear();
        signal.PruneStoppedBots(new HashSet<Guid>());
    }

    private static string Fingerprint(ChannelConfig cfg, string secret) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{secret}\0{cfg.AgentId}\0{cfg.BotId}")));

    private async Task PollSingleBotAsync(ChannelConfig cfg, string token, CancellationToken botCt)
    {
        var backoffSeconds = 2;

        while (!botCt.IsCancellationRequested)
        {
            try
            {
                if (!_preparedTokenByConfig.TryGetValue(cfg.Id, out var prevToken)
                    || !string.Equals(prevToken, token, StringComparison.Ordinal))
                {
                    await api.DeleteWebhookAsync(token, botCt);
                    await api.SetMyCommandsAsync(
                        token,
                        string.IsNullOrEmpty(cfg.AgentId) ? OrgCommands : AgentCommands,
                        botCt);
                    _preparedTokenByConfig[cfg.Id] = token;
                    _offsetByConfig[cfg.Id] = 0;
                }

                signal.SetRunning(cfg.Id, true);
                var offset = _offsetByConfig.GetValueOrDefault(cfg.Id, 0);
                var updates = await api.GetUpdatesAsync(token, offset, 25, botCt);
                backoffSeconds = 2;

                foreach (var update in updates)
                {
                    offset = Math.Max(offset, update.UpdateId + 1);
                    _offsetByConfig[cfg.Id] = offset;
                    var now = clock.GetUtcNow();

                    try
                    {
                        if (TelegramUpdateParser.TryParseMessage(update, now, out var inboundMsg, cfg.AgentId) && inboundMsg is not null)
                            await sink.HandleMessageAsync(inboundMsg, botCt);
                        else if (TelegramUpdateParser.TryParseAction(update, now, out var inboundAction, cfg.AgentId) && inboundAction is not null)
                            await sink.HandleActionAsync(inboundAction, botCt);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !botCt.IsCancellationRequested)
                    {
                        logger.LogError(ex, "Error processing Telegram update {UpdateId} on bot {ConfigId}.", update.UpdateId, cfg.Id);
                    }
                }
            }
            catch (OperationCanceledException) when (botCt.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                signal.SetRunning(cfg.Id, false);
                logger.LogWarning(ex, "Telegram polling error for bot {ConfigId}; retrying in {DelaySeconds}s.", cfg.Id, backoffSeconds);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), botCt);
                }
                catch (OperationCanceledException) when (botCt.IsCancellationRequested)
                {
                    break;
                }
                backoffSeconds = Math.Min(30, backoffSeconds * 2);
            }
        }

        signal.SetRunning(cfg.Id, false);
    }
}
