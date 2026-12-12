using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Meshstead.Channels;
using Meshstead.Channels.Discord;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Attributes;

namespace Meshstead.Web.Channels;

/// <summary>Published after a Discord bot config is saved or deleted so the Gateway worker reloads post-commit.</summary>
[MessageIdentity("meshstead.channels.discord-gateway-config-changed.v1")]
public sealed record DiscordGatewayConfigChanged;

public static class DiscordGatewayConfigChangedHandler
{
    public static void Handle(DiscordGatewayConfigChanged _, DiscordGatewaySignal signal) => signal.NotifyChanged();
}

/// <summary>Signals the Discord Gateway worker immediately when an admin saves, enables, or deletes any Discord bot config.</summary>
public sealed class DiscordGatewaySignal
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
/// Background worker managing one independently supervised Discord Gateway v10 WebSocket session per enabled Discord bot
/// (org-wide bot + optional per-agent bots), hot-reloading added/updated/deleted bots without interrupting unchanged bots.
/// </summary>
public sealed class DiscordGatewayService(
    IDiscordBotApi api,
    IDiscordGatewayClient gateway,
    ChannelSecretStore secretStore,
    IChannelInboundSink sink,
    DiscordGatewaySignal signal,
    TimeProvider clock,
    IConfiguration configuration,
    ILogger<DiscordGatewayService> logger) : BackgroundService
{
    public static readonly IReadOnlyList<ChannelCommand> OrgCommands =
    [
        new("link", "Link your Discord account to Meshstead"),
        new("agents", "Switch or view agents"),
        new("rooms", "Jump to a shared room"),
        new("use", "Switch active agent by name"),
        new("new", "Start a new conversation thread"),
        new("status", "Show active agent, room, and thread"),
        new("stop", "Stop the currently running turn"),
        new("yolo", "Toggle yolo mode (/yolo or /yolo off)"),
        new("help", "Show available commands"),
        new("unlink", "Disconnect this Discord account"),
    ];

    public static readonly IReadOnlyList<ChannelCommand> AgentCommands =
    [
        new("link", "Link your Discord account to Meshstead"),
        new("new", "Start a new conversation thread"),
        new("status", "Show current conversation status"),
        new("stop", "Stop the currently running turn"),
        new("yolo", "Toggle yolo mode (/yolo or /yolo off)"),
        new("help", "Show available commands"),
    ];

    private sealed record SupervisedBot(Task Task, CancellationTokenSource Cts, string SecretFingerprint);

    private readonly ConcurrentDictionary<Guid, DiscordGatewaySessionState> _sessionsByConfig = new();
    private readonly ConcurrentDictionary<Guid, string> _commandsSyncedToken = new();
    private readonly Dictionary<Guid, SupervisedBot> _supervised = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("Meshstead:Channels:Discord:GatewayEnabled", true))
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
                    logger.LogWarning(ex, "Discord Gateway coordinator error; retrying in 5s.");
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
        var active = await secretStore.ListActiveAsync(DiscordChannel.Id, stoppingToken);
        var desired = active.ToDictionary(x => x.Config.Id, x => (x.Config, x.Secret, Fingerprint: Fingerprint(x.Config, x.Secret)));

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
            _sessionsByConfig.TryRemove(id, out _);
            _commandsSyncedToken.TryRemove(id, out _);
            if (removed)
                logger.LogInformation("Discord bot {ConfigId} stopped and removed from supervision.", id);
            else
                logger.LogInformation("Discord bot {ConfigId} stopped for live config reload.", id);
        }

        signal.PruneStoppedBots(desired.Keys.ToHashSet());

        foreach (var (id, (cfg, secret, fingerprint)) in desired)
        {
            if (_supervised.ContainsKey(id)) continue;

            var botCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var task = RunSingleBotAsync(cfg, secret, botCts.Token);
            _supervised[id] = new SupervisedBot(task, botCts, fingerprint);
            logger.LogInformation("Discord bot {ConfigId} ({BotKey}) started.", id, cfg.BotKey);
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
            logger.LogWarning("Timed out waiting for Discord bot {ConfigId} to stop during hot-reload.", configId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Discord bot {ConfigId} ended with an error while stopping.", configId);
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

    private async Task RunSingleBotAsync(ChannelConfig cfg, string token, CancellationToken botCt)
    {
        var backoffSeconds = 2;
        var sessionState = _sessionsByConfig.GetOrAdd(cfg.Id, _ => new DiscordGatewaySessionState());
        string? cachedGatewayUrl = null;

        while (!botCt.IsCancellationRequested)
        {
            try
            {
                cachedGatewayUrl ??= await api.GetGatewayUrlAsync(token, botCt);

                await gateway.RunSessionAsync(
                    token,
                    cachedGatewayUrl,
                    sessionState,
                    onReady: async ready =>
                    {
                        signal.SetRunning(cfg.Id, true);
                        backoffSeconds = 2;

                        var appId = ready.User?.Id ?? cfg.BotId;
                        if (!string.IsNullOrWhiteSpace(appId)
                            && (!_commandsSyncedToken.TryGetValue(cfg.Id, out var prevToken)
                                || !string.Equals(prevToken, token, StringComparison.Ordinal)))
                        {
                            var commands = string.IsNullOrEmpty(cfg.AgentId) ? OrgCommands : AgentCommands;
                            await api.RegisterGlobalCommandsAsync(token, appId, commands, botCt);
                            _commandsSyncedToken[cfg.Id] = token;
                        }
                    },
                    onMessage: (msg, botUserId) =>
                    {
                        if (!string.IsNullOrEmpty(botUserId) && string.Equals(msg.Author?.Id, botUserId, StringComparison.Ordinal))
                            return Task.CompletedTask;

                        if (DiscordEventParser.TryParseMessage(msg, clock.GetUtcNow(), out var inboundMsg, cfg.AgentId)
                            && inboundMsg is not null)
                        {
                            DispatchMessage(inboundMsg, cfg.Id, botCt);
                        }
                        return Task.CompletedTask;
                    },
                    onInteraction: interaction =>
                    {
                        if (interaction.Type == DiscordEventParser.InteractionTypeMessageComponent
                            && DiscordEventParser.TryParseButtonAction(interaction, clock.GetUtcNow(), out var inboundAction, cfg.AgentId)
                            && inboundAction is not null)
                        {
                            DispatchAction(inboundAction, cfg.Id, botCt);
                        }
                        else if (interaction.Type == DiscordEventParser.InteractionTypeApplicationCommand
                            && DiscordEventParser.TryParseSlashCommand(interaction, clock.GetUtcNow(), out var slashMsg, cfg.AgentId)
                            && slashMsg is not null)
                        {
                            DispatchSlashCommand(interaction, slashMsg, cfg.Id, botCt);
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
                sessionState.Reset();
                cachedGatewayUrl = null;
                logger.LogWarning(ex, "Discord Gateway non-recoverable error for bot {ConfigId}; pausing 60s.", cfg.Id);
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
                logger.LogWarning(ex, "Discord Gateway error for bot {ConfigId}; retrying in {DelaySeconds}s.", cfg.Id, backoffSeconds);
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

    private void DispatchMessage(ChannelInboundMessage msg, Guid configId, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await sink.HandleMessageAsync(msg, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Error processing Discord message {MessageId} on bot {ConfigId}.", msg.ExternalMessageId, configId);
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
                logger.LogError(ex, "Error processing Discord interaction {InteractionId} on bot {ConfigId}.", action.InteractionId, configId);
            }
        }, ct);
    }

    private void DispatchSlashCommand(DiscordInteraction interaction, ChannelInboundMessage msg, Guid configId, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await api.RespondToInteractionAsync(interaction.Id, interaction.Token, callbackType: 5, content: null, ephemeral: true, ct);
                await sink.HandleMessageAsync(msg, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Error processing Discord slash command /{Command} on bot {ConfigId}.", interaction.Data?.Name, configId);
            }
            finally
            {
                await api.DeleteOriginalInteractionResponseAsync(interaction.ApplicationId, interaction.Token, CancellationToken.None);
            }
        }, ct);
    }
}
