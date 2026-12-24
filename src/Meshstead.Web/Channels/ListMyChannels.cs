using Marten;
using Meshstead.Agents;
using Meshstead.Channels;
using Meshstead.Channels.Discord;
using Meshstead.Channels.Telegram;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Admin;
using Wolverine.Http;

namespace Meshstead.Web.Channels;

public sealed record MyAgentBotView(
    string AgentId,
    string AgentDisplayName,
    string? BotHandle,
    bool Activated,
    string? OpenUrl);

public sealed record MyChannelView(
    string ChannelId,
    string DisplayName,
    bool Configured,
    string? BotHandle,
    bool ThreadedMode,
    bool Linked,
    bool DeliveryEnabled,
    string? ExternalDisplay,
    DateTimeOffset? LinkedAt,
    DateTimeOffset? LastDeliveredAt,
    string? ActiveAgentId,
    string? ActiveRoomName,
    string? ActiveThreadTitle,
    IReadOnlyList<MyAgentBotView> AgentBots,
    string? BotInviteUrl = null);

public static class ListMyChannelsEndpoint
{
    [WolverineGet("/api/me/channels")]
    public static async Task<IReadOnlyList<MyChannelView>> Get(
        [NotBody] Person caller,
        IQuerySession session,
        ChannelDirectory channels,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var configsTask = batch.Query<ChannelConfig>()
            .Where(c => c.OrgId == caller.OrgId && c.Enabled)
            .ToList();
        var bridgesTask = batch.Query<ChannelBridgeConfig>()
            .Where(b => b.OrgId == caller.OrgId && b.Enabled)
            .OrderBy(b => b.DisplayName)
            .ToList();
        var accountsTask = batch.Query<ChannelAccount>()
            .Where(a => a.OrgId == caller.OrgId && a.PersonId == caller.Id)
            .ToList();
        var agentsTask = batch.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId)
            .OrderBy(a => a.DisplayName)
            .ToList();
        await batch.Execute(ct);

        var configs = await configsTask;
        var bridges = await bridgesTask;
        var accounts = (await accountsTask).ToDictionary(a => a.ChannelId, StringComparer.Ordinal);
        var agents = (await agentsTask).ToDictionary(a => a.Id, StringComparer.Ordinal);

        // Load active room/thread titles when linked
        var roomIds = accounts.Values.Where(a => a.ActiveRoomId.HasValue).Select(a => a.ActiveRoomId!.Value).Distinct().ToList();
        var threadIds = accounts.Values.Where(a => a.ActiveThreadId.HasValue).Select(a => a.ActiveThreadId!.Value).Distinct().ToList();
        var rooms = roomIds.Count > 0 ? await session.LoadManyAsync<Room>(ct, roomIds) : [];
        var threads = threadIds.Count > 0 ? await session.LoadManyAsync<ConversationThread>(ct, threadIds) : [];
        var roomMap = rooms.Where(r => !r.Gone && r.People.Contains(caller.Id)).ToDictionary(r => r.Id);
        var threadMap = threads.Where(t => !t.Closed).ToDictionary(t => t.Id);

        var result = channels.All.Select(ch =>
        {
            var channelConfigs = configs.Where(c => c.ChannelId == ch.ChannelId && !string.IsNullOrEmpty(c.ProtectedSecret)).ToList();
            var orgCfg = channelConfigs.FirstOrDefault(c => string.IsNullOrEmpty(c.AgentId));
            accounts.TryGetValue(ch.ChannelId, out var acct);

            var agentBots = channelConfigs
                .Where(c => !string.IsNullOrEmpty(c.AgentId))
                .Select(c =>
                {
                    agents.TryGetValue(c.AgentId!, out var agent);
                    var activated = acct?.ActivatedAgentBots.Contains(c.AgentId!, StringComparer.Ordinal) ?? false;
                    var openUrl = ch.ChannelId switch
                    {
                        TelegramChannel.Id when !string.IsNullOrWhiteSpace(c.BotHandle) => $"https://t.me/{c.BotHandle.TrimStart('@')}",
                        DiscordChannel.Id when !string.IsNullOrWhiteSpace(c.BotId) => $"https://discord.com/users/{c.BotId}",
                        _ => null,
                    };
                    return new MyAgentBotView(
                        c.AgentId!,
                        agent?.DisplayName ?? c.AgentId!,
                        c.BotHandle,
                        activated,
                        openUrl);
                })
                .OrderBy(b => b.AgentDisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            string? activeRoomName = null;
            if (acct?.ActiveRoomId is { } rid && roomMap.TryGetValue(rid, out var activeRoom))
                activeRoomName = activeRoom.Name;

            string? activeThreadTitle = null;
            if (acct?.ActiveThreadId is { } tid && threadMap.TryGetValue(tid, out var activeThread))
                activeThreadTitle = activeThread.Title;

            var inviteUrl = ch.ChannelId == DiscordChannel.Id
                ? DiscordBotConfigHelper.BuildInviteUrl(orgCfg?.BotId)
                : null;

            return new MyChannelView(
                ch.ChannelId,
                ch.DisplayName,
                orgCfg is not null || agentBots.Count > 0,
                orgCfg?.BotHandle,
                orgCfg?.HasTopicsEnabled ?? false,
                acct is not null,
                acct?.DeliveryEnabled ?? false,
                acct?.ExternalDisplay,
                acct?.LinkedAt,
                acct?.LastDeliveredAt,
                acct?.ActiveAgentId,
                activeRoomName,
                activeThreadTitle,
                agentBots,
                inviteUrl);
        }).ToList();

        foreach (var bridge in bridges)
        {
            accounts.TryGetValue(bridge.ChannelId, out var acct);

            string? activeRoomName = null;
            if (acct?.ActiveRoomId is { } rid && roomMap.TryGetValue(rid, out var activeRoom))
                activeRoomName = activeRoom.Name;

            string? activeThreadTitle = null;
            if (acct?.ActiveThreadId is { } tid && threadMap.TryGetValue(tid, out var activeThread))
                activeThreadTitle = activeThread.Title;

            result.Add(new MyChannelView(
                bridge.ChannelId,
                bridge.DisplayName,
                !string.IsNullOrEmpty(bridge.ProtectedSigningSecret),
                null,
                bridge.SupportsThreads,
                acct is not null,
                acct?.DeliveryEnabled ?? false,
                acct?.ExternalDisplay,
                acct?.LinkedAt,
                acct?.LastDeliveredAt,
                acct?.ActiveAgentId,
                activeRoomName,
                activeThreadTitle,
                []));
        }

        return result;
    }
}
