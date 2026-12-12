using System.Collections.Concurrent;
using Marten;
using Meshstead.Channels;
using Meshstead.Channels.Discord;
using Meshstead.Channels.Slack;
using Meshstead.Channels.Telegram;
using Meshstead.Secrets;
using Meshstead.Web.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Meshstead.Web.Tests.Channels;

[Collection("meshstead")]
public class ChannelHotReloadTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task telegram_hot_reload_leaves_unchanged_bot_connected_when_second_bot_added_updated_and_deleted()
    {
        var fam = await f.FamilyAsync();
        var orgId = (await f.Query().LoadAsync<Meshstead.Orgs.Person>(fam.Jeff))!.OrgId;
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        var protector = f.Host.Services.GetRequiredService<ISecretProtector>();
        var secretStore = new ChannelSecretStore(store, protector);
        var signal = new TelegramPollingSignal();
        var api = new TrackingTelegramBotApi();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Meshstead:Channels:Telegram:PollingEnabled"] = "true" })
            .Build();

        var orgBotId = ChannelIds.ConfigId(orgId, TelegramChannel.Id);
        var agentBotId = ChannelIds.AgentConfigId(orgId, TelegramChannel.Id, "jules");

        await SaveConfigAsync(store, protector, orgBotId, orgId, TelegramChannel.Id, null, "111:TOKEN_ORG_A");

        var service = new TelegramPollingService(
            api, secretStore, new NoopInboundSink(), signal, f.Clock, config, NullLogger<TelegramPollingService>.Instance);

        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => signal.IsRunning(orgBotId) && api.PollCount("111:TOKEN_ORG_A") >= 1);
            var orgStartCount = api.DeleteWebhookCount("111:TOKEN_ORG_A");
            orgStartCount.ShouldBe(1);

            // Add a second bot -> org bot must NOT be cancelled or restarted!
            await SaveConfigAsync(store, protector, agentBotId, orgId, TelegramChannel.Id, "jules", "222:TOKEN_AGENT_1");
            signal.NotifyChanged();

            await WaitUntilAsync(() => signal.IsRunning(agentBotId) && api.PollCount("222:TOKEN_AGENT_1") >= 1);
            api.CancellationCount("111:TOKEN_ORG_A").ShouldBe(0);
            api.DeleteWebhookCount("111:TOKEN_ORG_A").ShouldBe(1);

            // Update second bot's token -> second bot reloads, org bot stays untouched!
            await SaveConfigAsync(store, protector, agentBotId, orgId, TelegramChannel.Id, "jules", "222:TOKEN_AGENT_2");
            signal.NotifyChanged();

            await WaitUntilAsync(() => api.PollCount("222:TOKEN_AGENT_2") >= 1);
            api.CancellationCount("222:TOKEN_AGENT_1").ShouldBeGreaterThanOrEqualTo(1);
            api.CancellationCount("111:TOKEN_ORG_A").ShouldBe(0);

            // Delete second bot -> second bot stops & pruned, org bot stays running!
            await using (var s = store.LightweightSession())
            {
                s.Delete<ChannelConfig>(agentBotId);
                await s.SaveChangesAsync();
            }
            signal.NotifyChanged();

            await WaitUntilAsync(() => !signal.IsRunning(agentBotId));
            signal.IsRunning(orgBotId).ShouldBeTrue();
            api.CancellationCount("111:TOKEN_ORG_A").ShouldBe(0);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task discord_hot_reload_leaves_unchanged_bot_connected_when_second_bot_changes()
    {
        var fam = await f.FamilyAsync();
        var orgId = (await f.Query().LoadAsync<Meshstead.Orgs.Person>(fam.Jeff))!.OrgId;
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        var protector = f.Host.Services.GetRequiredService<ISecretProtector>();
        var secretStore = new ChannelSecretStore(store, protector);
        var signal = new DiscordGatewaySignal();
        var gateway = new TrackingDiscordGatewayClient();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Meshstead:Channels:Discord:GatewayEnabled"] = "true" })
            .Build();

        var orgBotId = ChannelIds.ConfigId(orgId, DiscordChannel.Id);
        var agentBotId = ChannelIds.AgentConfigId(orgId, DiscordChannel.Id, "jules");

        await SaveConfigAsync(store, protector, orgBotId, orgId, DiscordChannel.Id, null, "DISCORD_ORG_A");

        var service = new DiscordGatewayService(
            new TestDiscordBotApi(), gateway, secretStore, new NoopInboundSink(), signal, f.Clock, config, NullLogger<DiscordGatewayService>.Instance);

        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => signal.IsRunning(orgBotId));
            gateway.SessionStarts("DISCORD_ORG_A").ShouldBe(1);

            await SaveConfigAsync(store, protector, agentBotId, orgId, DiscordChannel.Id, "jules", "DISCORD_AGENT_1");
            signal.NotifyChanged();

            await WaitUntilAsync(() => signal.IsRunning(agentBotId));
            gateway.SessionCancellations("DISCORD_ORG_A").ShouldBe(0);
            gateway.SessionStarts("DISCORD_ORG_A").ShouldBe(1);

            await using (var s = store.LightweightSession())
            {
                s.Delete<ChannelConfig>(agentBotId);
                await s.SaveChangesAsync();
            }
            signal.NotifyChanged();

            await WaitUntilAsync(() => !signal.IsRunning(agentBotId));
            signal.IsRunning(orgBotId).ShouldBeTrue();
            gateway.SessionCancellations("DISCORD_ORG_A").ShouldBe(0);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task slack_hot_reload_leaves_unchanged_bot_connected_when_second_bot_changes()
    {
        var fam = await f.FamilyAsync();
        var orgId = (await f.Query().LoadAsync<Meshstead.Orgs.Person>(fam.Jeff))!.OrgId;
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        var protector = f.Host.Services.GetRequiredService<ISecretProtector>();
        var secretStore = new ChannelSecretStore(store, protector);
        var signal = new SlackSocketSignal();
        var socket = new TrackingSlackSocketClient();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Meshstead:Channels:Slack:SocketEnabled"] = "true" })
            .Build();

        var orgBotId = ChannelIds.ConfigId(orgId, SlackChannel.Id);
        var agentBotId = ChannelIds.AgentConfigId(orgId, SlackChannel.Id, "jules");

        await SaveConfigAsync(store, protector, orgBotId, orgId, SlackChannel.Id, null, "xoxb-org-a", "xapp-org-a");

        var service = new SlackSocketService(
            new TestSlackApi(), socket, secretStore, new NoopInboundSink(), signal, f.Clock, config, NullLogger<SlackSocketService>.Instance);

        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => signal.IsRunning(orgBotId));
            var initialStarts = socket.TotalStarts;
            initialStarts.ShouldBe(1);

            await SaveConfigAsync(store, protector, agentBotId, orgId, SlackChannel.Id, "jules", "xoxb-agent-1", "xapp-agent-1");
            signal.NotifyChanged();

            await WaitUntilAsync(() => signal.IsRunning(agentBotId));
            socket.TotalCancellations.ShouldBe(0);
            socket.TotalStarts.ShouldBe(2);

            await using (var s = store.LightweightSession())
            {
                s.Delete<ChannelConfig>(agentBotId);
                await s.SaveChangesAsync();
            }
            signal.NotifyChanged();

            await WaitUntilAsync(() => !signal.IsRunning(agentBotId));
            signal.IsRunning(orgBotId).ShouldBeTrue();
            socket.TotalCancellations.ShouldBe(1);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task deleting_agent_removes_its_channel_configs_and_signals_reload()
    {
        var fam = await f.FamilyAsync();
        var orgId = (await f.Query().LoadAsync<Meshstead.Orgs.Person>(fam.Jeff))!.OrgId;
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        var protector = f.Host.Services.GetRequiredService<ISecretProtector>();
        var tgSignal = f.Host.Services.GetRequiredService<TelegramPollingSignal>();

        var agentBotId = ChannelIds.AgentConfigId(orgId, TelegramChannel.Id, "jules");
        await SaveConfigAsync(store, protector, agentBotId, orgId, TelegramChannel.Id, "jules", "333:AGENT_TOKEN");
        var beforeGen = tgSignal.Generation;

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Delete.Url("/api/agents/jules");
            s.StatusCodeShouldBe(204);
        });

        await using (var q = f.Query())
            (await q.LoadAsync<ChannelConfig>(agentBotId)).ShouldBeNull();

        await WaitUntilAsync(() => tgSignal.Generation > beforeGen);
    }

    private static async Task SaveConfigAsync(
        IDocumentStore store,
        ISecretProtector protector,
        Guid configId,
        Guid orgId,
        string channelId,
        string? agentId,
        string botToken,
        string? appToken = null)
    {
        await using var s = store.LightweightSession();
        s.Store(new ChannelConfig
        {
            Id = configId,
            OrgId = orgId,
            ChannelId = channelId,
            AgentId = agentId,
            Enabled = true,
            ProtectedSecret = protector.Protect(botToken),
            ProtectedAppSecret = appToken is null ? null : protector.Protect(appToken),
            BotId = agentId ?? "org-bot",
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await s.SaveChangesAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Condition was not met within timeout.");
            await Task.Delay(25);
        }
    }

    private sealed class NoopInboundSink : IChannelInboundSink
    {
        public Task HandleMessageAsync(ChannelInboundMessage message, CancellationToken ct) => Task.CompletedTask;
        public Task HandleActionAsync(ChannelInboundAction action, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class TrackingTelegramBotApi : ITelegramBotApi
    {
        private readonly ConcurrentDictionary<string, int> _deleteWebhook = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _polls = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _cancels = new(StringComparer.Ordinal);

        public int DeleteWebhookCount(string token) => _deleteWebhook.GetValueOrDefault(token, 0);
        public int PollCount(string token) => _polls.GetValueOrDefault(token, 0);
        public int CancellationCount(string token) => _cancels.GetValueOrDefault(token, 0);

        public Task<(bool Ok, TelegramBotInfo? Bot, string? Error)> GetMeAsync(string token, CancellationToken ct) =>
            Task.FromResult<(bool, TelegramBotInfo?, string?)>((true, new TelegramBotInfo("1", "bot", "Bot", false), null));

        public Task DeleteWebhookAsync(string token, CancellationToken ct)
        {
            _deleteWebhook.AddOrUpdate(token, 1, (_, c) => c + 1);
            return Task.CompletedTask;
        }

        public Task SetMyCommandsAsync(string token, IReadOnlyList<ChannelCommand> commands, CancellationToken ct) => Task.CompletedTask;

        public async Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(string token, long offset, int timeoutSeconds, CancellationToken ct)
        {
            _polls.AddOrUpdate(token, 1, (_, c) => c + 1);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _cancels.AddOrUpdate(token, 1, (_, c) => c + 1);
                throw;
            }
            return [];
        }

        public Task<ChannelOutboundResult> SendMessageAsync(string token, string chatId, string htmlText, IReadOnlyList<ChannelActionButton>? buttons, string? replyToMessageId, string? messageThreadId, CancellationToken ct) =>
            Task.FromResult(new ChannelOutboundResult(ChannelSendOutcome.Sent, "1"));
        public Task EditMessageTextAsync(string token, string chatId, string messageId, string htmlText, bool clearButtons, CancellationToken ct) =>
            Task.CompletedTask;
        public Task AnswerCallbackQueryAsync(string token, string callbackQueryId, string? text, CancellationToken ct) => Task.CompletedTask;
        public Task SendChatActionAsync(string token, string chatId, string action, string? messageThreadId, CancellationToken ct) => Task.CompletedTask;
        public Task SendMessageDraftAsync(string token, string chatId, int draftId, string text, string? messageThreadId, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> CreateForumTopicAsync(string token, string chatId, string name, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<Stream?> DownloadFileAsync(string token, string fileId, long maxBytes, CancellationToken ct) => Task.FromResult<Stream?>(null);
    }

    private sealed class TrackingDiscordGatewayClient : IDiscordGatewayClient
    {
        private readonly ConcurrentDictionary<string, int> _starts = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _cancels = new(StringComparer.Ordinal);

        public int SessionStarts(string token) => _starts.GetValueOrDefault(token, 0);
        public int SessionCancellations(string token) => _cancels.GetValueOrDefault(token, 0);

        public async Task RunSessionAsync(
            string token,
            string gatewayUrl,
            DiscordGatewaySessionState state,
            Func<DiscordGatewayReady, Task> onReady,
            Func<DiscordMessage, string?, Task> onMessage,
            Func<DiscordInteraction, Task> onInteraction,
            CancellationToken ct)
        {
            _starts.AddOrUpdate(token, 1, (_, c) => c + 1);
            await onReady(new DiscordGatewayReady("session-1", null, new DiscordUser("app-1", "bot", Bot: true)));
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _cancels.AddOrUpdate(token, 1, (_, c) => c + 1);
                throw;
            }
        }
    }

    private sealed class TrackingSlackSocketClient : ISlackSocketClient
    {
        private int _starts;
        private int _cancels;
        public int TotalStarts => Volatile.Read(ref _starts);
        public int TotalCancellations => Volatile.Read(ref _cancels);

        public async Task RunSessionAsync(
            string socketUrl,
            Func<Task> onHello,
            Func<SlackMessageEvent, Task> onMessage,
            Func<SlackInteractionPayload, Task> onInteraction,
            Func<SlackSlashCommandPayload, Task> onSlashCommand,
            CancellationToken ct)
        {
            Interlocked.Increment(ref _starts);
            await onHello();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Interlocked.Increment(ref _cancels);
                throw;
            }
        }
    }
}
