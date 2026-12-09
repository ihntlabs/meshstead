using System.Collections.Concurrent;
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
/// Background worker managing one concurrent Slack Socket Mode WebSocket session per enabled Slack bot
/// (org-wide bot + optional per-agent bots).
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
    private readonly ConcurrentDictionary<string, string> _userDisplayCache = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("Meshstead:Channels:Slack:SocketEnabled", true))
            return;

        while (!stoppingToken.IsCancellationRequested)
        {
            var attemptGen = signal.Generation;
            try
            {
                var active = await secretStore.ListActiveWithAppSecretAsync(SlackChannel.Id, stoppingToken);
                signal.PruneStoppedBots(active.Select(x => x.Config.Id).ToHashSet());

                if (active.Count == 0)
                {
                    await signal.WaitForSignalAsync(attemptGen, TimeSpan.FromSeconds(30), stoppingToken);
                    continue;
                }

                var cycleCt = signal.BeginCycle(stoppingToken);
                var tasks = active.Select(item => RunSingleBotAsync(item.Config, item.BotToken, item.AppToken, cycleCt)).ToArray();
                await Task.WhenAll(tasks);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Config changed via SlackSocketSignal; reload active bots immediately.
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Slack Socket Mode coordinator error; waiting before restart.");
                await signal.WaitForSignalAsync(attemptGen, TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task RunSingleBotAsync(ChannelConfig cfg, string botToken, string appToken, CancellationToken cycleCt)
    {
        var backoffSeconds = 2;

        while (!cycleCt.IsCancellationRequested)
        {
            try
            {
                var socketUrl = await api.OpenSocketConnectionAsync(appToken, cycleCt);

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
                            DispatchMessage(inboundMsg, botToken, cfg.Id, cycleCt);
                        }
                        return Task.CompletedTask;
                    },
                    onInteraction: interaction =>
                    {
                        if (SlackEventParser.TryParseBlockAction(interaction, clock.GetUtcNow(), out var inboundAction, cfg.AgentId)
                            && inboundAction is not null)
                        {
                            DispatchAction(inboundAction, cfg.Id, cycleCt);
                        }
                        return Task.CompletedTask;
                    },
                    onSlashCommand: slash =>
                    {
                        if (SlackEventParser.TryParseSlashCommand(slash, clock.GetUtcNow(), out var slashMsg, cfg.AgentId)
                            && slashMsg is not null
                            && slashMsg.IsDirectMessage)
                        {
                            DispatchSlashCommand(slashMsg, cfg.Id, cycleCt);
                        }
                        return Task.CompletedTask;
                    },
                    cycleCt);
            }
            catch (OperationCanceledException) when (cycleCt.IsCancellationRequested)
            {
                break;
            }
            catch (InvalidOperationException ex)
            {
                signal.SetRunning(cfg.Id, false);
                logger.LogWarning(ex, "Slack Socket Mode non-recoverable error for bot {ConfigId}; pausing 60s.", cfg.Id);
                await Task.Delay(TimeSpan.FromSeconds(60), cycleCt);
            }
            catch (Exception ex)
            {
                signal.SetRunning(cfg.Id, false);
                logger.LogWarning(ex, "Slack Socket Mode error for bot {ConfigId}; retrying in {DelaySeconds}s.", cfg.Id, backoffSeconds);
                await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), cycleCt);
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
