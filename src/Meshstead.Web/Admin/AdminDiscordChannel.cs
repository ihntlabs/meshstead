using Marten;
using Meshstead.Agents;
using Meshstead.Channels;
using Meshstead.Channels.Discord;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.Web.Channels;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record DiscordBotSlotView(
    string AgentId,
    bool Enabled,
    bool TokenSet,
    string? TokenLast4,
    string? BotHandle,
    string? BotUserId,
    string? InviteUrl,
    bool Running);

/// <summary>
/// Admin status of the org's Discord bot channel and optional per-agent bots. Uses operating fields only.
/// </summary>
public sealed record DiscordAdminView(
    bool Enabled,
    bool TokenSet,
    string? TokenLast4,
    string? BotHandle,
    string? BotUserId,
    string? InviteUrl,
    bool Running,
    int LinkedCount,
    IReadOnlyList<DiscordBotSlotView> AgentBots);

public static class AdminDiscordChannelEndpoint
{
    public static async Task<(IReadOnlyList<ChannelConfig> Configs, IReadOnlyList<AgentDefinition> Agents, int LinkedCount)> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var configsTask = batch.Query<ChannelConfig>()
            .Where(c => c.OrgId == caller.OrgId && c.ChannelId == DiscordChannel.Id)
            .ToList();
        var agentsTask = batch.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId && a.ArchivedAt == null && a.OwnerPersonId == null)
            .OrderBy(a => a.DisplayName)
            .ToList();
        var countTask = batch.Query<ChannelAccount>()
            .Count(a => a.OrgId == caller.OrgId && a.ChannelId == DiscordChannel.Id);
        await batch.Execute(ct);
        return (await configsTask, await agentsTask, (int)await countTask);
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/channels/discord")]
    public static DiscordAdminView Get(
        [NotBody] IReadOnlyList<ChannelConfig> configs,
        [NotBody] IReadOnlyList<AgentDefinition> agents,
        [NotBody] int linkedCount,
        DiscordGatewaySignal signal)
    {
        var orgConfig = configs.FirstOrDefault(c => string.IsNullOrEmpty(c.AgentId));
        var byAgent = configs
            .Where(c => !string.IsNullOrEmpty(c.AgentId))
            .ToDictionary(c => c.AgentId!, StringComparer.Ordinal);

        var agentSlots = agents.Select(a =>
        {
            if (byAgent.TryGetValue(a.Id, out var c))
            {
                return new DiscordBotSlotView(
                    a.Id,
                    c.Enabled,
                    !string.IsNullOrEmpty(c.ProtectedSecret),
                    c.SecretLast4,
                    c.BotHandle,
                    c.BotId,
                    DiscordBotConfigHelper.BuildInviteUrl(c.BotId),
                    c.Enabled && signal.IsRunning(c.Id));
            }
            return new DiscordBotSlotView(a.Id, false, false, null, null, null, null, false);
        }).ToList();

        return orgConfig is null
            ? new DiscordAdminView(false, false, null, null, null, null, false, linkedCount, agentSlots)
            : new DiscordAdminView(
                orgConfig.Enabled,
                !string.IsNullOrEmpty(orgConfig.ProtectedSecret),
                orgConfig.SecretLast4,
                orgConfig.BotHandle,
                orgConfig.BotId,
                DiscordBotConfigHelper.BuildInviteUrl(orgConfig.BotId),
                orgConfig.Enabled && signal.IsRunning(orgConfig.Id),
                linkedCount,
                agentSlots);
    }
}
