using Marten;
using Meshstead.Agents;
using Meshstead.Channels;
using Meshstead.Channels.Slack;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.Web.Channels;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record SlackBotSlotView(
    string AgentId,
    bool Enabled,
    bool BotTokenSet,
    string? BotTokenLast4,
    bool AppTokenSet,
    string? AppTokenLast4,
    string? BotHandle,
    string? BotUserId,
    bool Running);

/// <summary>
/// Admin status of the org's Slack bot channel and optional per-agent bots. Uses operating fields only.
/// </summary>
public sealed record SlackAdminView(
    bool Enabled,
    bool BotTokenSet,
    string? BotTokenLast4,
    bool AppTokenSet,
    string? AppTokenLast4,
    string? BotHandle,
    string? BotUserId,
    bool Running,
    int LinkedCount,
    IReadOnlyList<SlackBotSlotView> AgentBots);

public static class AdminSlackChannelEndpoint
{
    public static async Task<(IReadOnlyList<ChannelConfig> Configs, IReadOnlyList<AgentDefinition> Agents, int LinkedCount)> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var configsTask = batch.Query<ChannelConfig>()
            .Where(c => c.OrgId == caller.OrgId && c.ChannelId == SlackChannel.Id)
            .ToList();
        var agentsTask = batch.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId && a.ArchivedAt == null && a.OwnerPersonId == null)
            .OrderBy(a => a.DisplayName)
            .ToList();
        var countTask = batch.Query<ChannelAccount>()
            .Count(a => a.OrgId == caller.OrgId && a.ChannelId == SlackChannel.Id);
        await batch.Execute(ct);
        return (await configsTask, await agentsTask, (int)await countTask);
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/channels/slack")]
    public static SlackAdminView Get(
        [NotBody] IReadOnlyList<ChannelConfig> configs,
        [NotBody] IReadOnlyList<AgentDefinition> agents,
        [NotBody] int linkedCount,
        SlackSocketSignal signal)
    {
        var orgConfig = configs.FirstOrDefault(c => string.IsNullOrEmpty(c.AgentId));
        var byAgent = configs
            .Where(c => !string.IsNullOrEmpty(c.AgentId))
            .ToDictionary(c => c.AgentId!, StringComparer.Ordinal);

        var agentSlots = agents.Select(a =>
        {
            if (byAgent.TryGetValue(a.Id, out var c))
            {
                return new SlackBotSlotView(
                    a.Id,
                    c.Enabled,
                    !string.IsNullOrEmpty(c.ProtectedSecret),
                    c.SecretLast4,
                    !string.IsNullOrEmpty(c.ProtectedAppSecret),
                    c.AppSecretLast4,
                    c.BotHandle,
                    c.BotId,
                    c.Enabled && signal.IsRunning(c.Id));
            }
            return new SlackBotSlotView(a.Id, false, false, null, false, null, null, null, false);
        }).ToList();

        return orgConfig is null
            ? new SlackAdminView(false, false, null, false, null, null, null, false, linkedCount, agentSlots)
            : new SlackAdminView(
                orgConfig.Enabled,
                !string.IsNullOrEmpty(orgConfig.ProtectedSecret),
                orgConfig.SecretLast4,
                !string.IsNullOrEmpty(orgConfig.ProtectedAppSecret),
                orgConfig.AppSecretLast4,
                orgConfig.BotHandle,
                orgConfig.BotId,
                orgConfig.Enabled && signal.IsRunning(orgConfig.Id),
                linkedCount,
                agentSlots);
    }
}
