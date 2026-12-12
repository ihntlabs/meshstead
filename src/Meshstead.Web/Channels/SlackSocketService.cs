using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Meshstead.Channels;
using Meshstead.Channels.Slack;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Attributes;

namespace Meshstead.Web.Channels;

/// <summary>Published after a Slack bot config is saved or deleted so the Socket Mode worker reloads post-commit.</summary>
[MessageIdentity("meshstead.channels.slack-socket-config-changed.v1")]
public sealed record SlackSocketConfigChanged;

public static class SlackSocketConfigChangedHandler
{
    public static void Handle(SlackSocketConfigChanged _, SlackSocketSignal signal) => signal.NotifyChanged();
}

/// <summary>Signals the Slack Socket Mode worker immediately when an admin saves, enables, or deletes any Slack bot config.</summary>
public sealed class SlackSocketSignal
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
/// Background worker managing one independently supervised Slack Socket Mode WebSocket session per enabled Slack bot
/// (org-wide bot + optional per-agent bots), hot-reloading added/updated/deleted bots without interrupting unchanged bots.
/// </summary>
public sealed class SlackSocketService(
    ISlackApi api,
    ISlackSocketClient socket,
    ChannelSecretStore secretStore,
    IChannelInboundSink sink,
    SlackSocketSignal signal,
    TimeProvider clock,
    IConfiguration configuration,
    ILogger<SlackSocketService> logger) : BackgroundService
{
    private sealed record SupervisedBot(Task Task, CancellationTokenSource Cts, string SecretFingerprint);

    private readonly ConcurrentDictionary<string, string> _userDisplayCache = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, SupervisedBot> _supervised = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("Meshstead:Channels:Slack:SocketEnabled", true))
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
                    logger.LogWarning(ex, "Slack Socket Mode coordinator error; retrying in 5s.");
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
        var active = await secretStore.ListActiveWithAppSecretAsync(SlackChannel.Id, stoppingToken);
        var desired = active.ToDictionary(
            x => x.Config.Id,
            x => (x.Config, x.BotToken, x.AppToken, Fingerprint: Fingerprint(x.Config, x.BotToken, x.AppToken)));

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
            if (removed)
                logger.LogInformation("Slack bot {ConfigId} stopped and removed from supervision.", id);
            else
                logger.LogInformation("Slack bot {ConfigId} stopped for live config reload.", id);
        }

        signal.PruneStoppedBots(desired.Keys.ToHashSet());

        foreach (var (id, (cfg, botToken, appToken, fingerprint)) in desired)
        {
            if (_supervised.ContainsKey(id)) continue;

            var botCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var task = RunSingleBotAsync(cfg, botToken, appToken, botCts.Token);
            _supervised[id] = new SupervisedBot(task, botCts, fingerprint);
            logger.LogInformation("Slack bot {ConfigId} ({BotKey}) started.", id, cfg.BotKey);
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
            logger.LogWarning("Timed out waiting for Slack bot {ConfigId} to stop during hot-reload.", configId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Slack bot {ConfigId} ended with an error while stopping.", configId);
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

    private static string Fingerprint(ChannelConfig cfg, string botToken, string appToken) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{botToken}\0{appToken}\0{cfg.AgentId}\0{cfg.BotId}")));

    private async Task RunSingleBotAsync(ChannelConfig cfg, string botToken, string appToken, CancellationToken botCt)
    {
        var backoffSeconds = 2;

        while (!botCt.IsCancellationRequested)
        {
            try
            {
                var socketUrl = await api.OpenSocketConnectionAsync(appToken, botCt);

                await socket.RunSessionAsync(
                    socketUrl,
                    onHello: () =>
                    {
                        signal.SetRunning(cfg.Id, true);
                        backoffSeconds = 2;
                        return Task.CompletedTask;
                    },
                    onMessage: evt =>
                    {
                        if (!string.IsNullOrEmpty(cfg.BotId) && string.Equals(evt.User, cfg.BotId, StringComparison.Ordinal))
                            return Task.CompletedTask;

                        string? display = null;
                        if (!string.IsNullOrEmpty(evt.User))
                            _userDisplayCache.TryGetValue(evt.User, out display);

                        if (SlackEventParser.TryParseMessage(evt, clock.GetUtcNow(), out var inboundMsg, cfg.AgentId, display)
                            && inboundMsg is not null
                            && inboundMsg.IsDirectMessage)
                        {
                            DispatchMessage(inboundMsg, botToken, cfg.Id, botCt);
                        }
                        return Task.CompletedTask;
                    },
                    onInteraction: interaction =>
                    {
                        if (SlackEventParser.TryParseBlockAction(interaction, clock.GetUtcNow(), out var inboundAction, cfg.AgentId)
                            && inboundAction is not null)
                        {
                            DispatchAction(inboundAction, cfg.Id, botCt);
                        }
                        return Task.CompletedTask;
                    },
                    onSlashCommand: slash =>
                    {
                        if (SlackEventParser.TryParseSlashCommand(slash, clock.GetUtcNow(), out var slashMsg, cfg.AgentId)
                            && slashMsg is not null
                            && slashMsg.IsDirectMessage)
                        {
                            DispatchSlashCommand(slashMsg, cfg.Id, botCt);
                        }
                        return Task.CompletedTask;
                    },
                    botCt);
            }
            catch (OperationCanceledException) when (botCt.IsCancellationRequested)
            {
                break;
            }
            catch (InvalidOperationException ex)
            {
                signal.SetRunning(cfg.Id, false);
                logger.LogWarning(ex, "Slack Socket Mode non-recoverable error for bot {ConfigId}; pausing 60s.", cfg.Id);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(60), botCt);
                }
                catch (OperationCanceledException) when (botCt.IsCancellationRequested)
                {
                    break;
                }
            }
            catch (Exception ex)
            {
                signal.SetRunning(cfg.Id, false);
                logger.LogWarning(ex, "Slack Socket Mode error for bot {ConfigId}; retrying in {DelaySeconds}s.", cfg.Id, backoffSeconds);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), botCt);
                }
                catch (OperationCanceledException) when (botCt.IsCancellationRequested)
                {
                    break;
                }
                backoffSeconds = Math.Min(60, backoffSeconds * 2);
            }
        }

        signal.SetRunning(cfg.Id, false);
    }

    private void DispatchMessage(ChannelInboundMessage msg, string botToken, Guid configId, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (string.Equals(msg.ExternalUserDisplay, msg.ExternalUserId, StringComparison.Ordinal))
                {
                    var resolved = await api.GetUserDisplayNameAsync(botToken, msg.ExternalUserId, ct);
                    if (!string.IsNullOrWhiteSpace(resolved))
                    {
                        _userDisplayCache[msg.ExternalUserId] = resolved;
                        msg = msg with { ExternalUserDisplay = resolved };
                    }
                }
                await sink.HandleMessageAsync(msg, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Error processing Slack message {MessageId} on bot {ConfigId}.", msg.ExternalMessageId, configId);
            }
        }, ct);
    }

    private void DispatchAction(ChannelInboundAction action, Guid configId, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await sink.HandleActionAsync(action, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Error processing Slack interaction {InteractionId} on bot {ConfigId}.", action.InteractionId, configId);
            }
        }, ct);
    }

    private void DispatchSlashCommand(ChannelInboundMessage msg, Guid configId, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await sink.HandleMessageAsync(msg, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Error processing Slack slash command on bot {ConfigId}.", configId);
            }
        }, ct);
    }
}
