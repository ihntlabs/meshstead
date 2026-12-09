using System.Collections.Concurrent;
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
/// Background worker managing one concurrent Discord Gateway v10 WebSocket session per enabled Discord bot
/// (org-wide bot + optional per-agent bots).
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

    private readonly ConcurrentDictionary<Guid, DiscordGatewaySessionState> _sessionsByConfig = new();
    private readonly ConcurrentDictionary<Guid, string> _commandsSyncedToken = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("Meshstead:Channels:Discord:GatewayEnabled", true))
            return;

        while (!stoppingToken.IsCancellationRequested)
        {
            var attemptGen = signal.Generation;
            try
            {
                var active = await secretStore.ListActiveAsync(DiscordChannel.Id, stoppingToken);
                signal.PruneStoppedBots(active.Select(x => x.Config.Id).ToHashSet());

                if (active.Count == 0)
                {
                    await signal.WaitForSignalAsync(attemptGen, TimeSpan.FromSeconds(30), stoppingToken);
                    continue;
                }

                var cycleCt = signal.BeginCycle(stoppingToken);
                var tasks = active.Select(item => RunSingleBotAsync(item.Config, item.Secret, cycleCt)).ToArray();
                await Task.WhenAll(tasks);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Config changed via DiscordGatewaySignal; reload active bots immediately.
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Discord Gateway coordinator error; waiting before restart.");
                await signal.WaitForSignalAsync(attemptGen, TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task RunSingleBotAsync(ChannelConfig cfg, string token, CancellationToken cycleCt)
    {
        var backoffSeconds = 2;
        var sessionState = _sessionsByConfig.GetOrAdd(cfg.Id, _ => new DiscordGatewaySessionState());
        string? cachedGatewayUrl = null;

        while (!cycleCt.IsCancellationRequested)
        {
            try
            {
                cachedGatewayUrl ??= await api.GetGatewayUrlAsync(token, cycleCt);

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
                            await api.RegisterGlobalCommandsAsync(token, appId, commands, cycleCt);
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
                            DispatchMessage(inboundMsg, cfg.Id, cycleCt);
                        }
                        return Task.CompletedTask;
                    },
                    onInteraction: interaction =>
                    {
                        if (interaction.Type == DiscordEventParser.InteractionTypeMessageComponent
                            && DiscordEventParser.TryParseButtonAction(interaction, clock.GetUtcNow(), out var inboundAction, cfg.AgentId)
                            && inboundAction is not null)
                        {
                            DispatchAction(inboundAction, cfg.Id, cycleCt);
                        }
                        else if (interaction.Type == DiscordEventParser.InteractionTypeApplicationCommand
                            && DiscordEventParser.TryParseSlashCommand(interaction, clock.GetUtcNow(), out var slashMsg, cfg.AgentId)
                            && slashMsg is not null)
                        {
                            DispatchSlashCommand(interaction, slashMsg, cfg.Id, cycleCt);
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
                sessionState.Reset();
                cachedGatewayUrl = null;
                logger.LogWarning(ex, "Discord Gateway non-recoverable error for bot {ConfigId}; pausing 60s.", cfg.Id);
                await Task.Delay(TimeSpan.FromSeconds(60), cycleCt);
            }
            catch (Exception ex)
            {
                signal.SetRunning(cfg.Id, false);
                logger.LogWarning(ex, "Discord Gateway error for bot {ConfigId}; retrying in {DelaySeconds}s.", cfg.Id, backoffSeconds);
                await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), cycleCt);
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
