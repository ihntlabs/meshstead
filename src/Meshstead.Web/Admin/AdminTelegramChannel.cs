using Marten;
using Meshstead.Agents;
using Meshstead.Channels;
using Meshstead.Channels.Telegram;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.Web.Channels;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record TelegramBotSlotView(
    string AgentId,
    bool Enabled,
    bool TokenSet,
    string? TokenLast4,
    string? BotHandle,
    bool ThreadedMode,
    bool Running);

/// <summary>
/// Admin status of the org's Telegram bot channel and optional per-agent bots. Uses operating fields only.
/// </summary>
public sealed record TelegramAdminView(
    bool Enabled,
    bool TokenSet,
    string? TokenLast4,
    string? BotHandle,
    bool ThreadedMode,
    bool Running,
    int LinkedCount,
    IReadOnlyList<TelegramBotSlotView> AgentBots);

public static class AdminTelegramChannelEndpoint
{
    public static async Task<(IReadOnlyList<ChannelConfig> Configs, IReadOnlyList<AgentDefinition> Agents, int LinkedCount)> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var configsTask = batch.Query<ChannelConfig>()
            .Where(c => c.OrgId == caller.OrgId && c.ChannelId == TelegramChannel.Id)
            .ToList();
        var agentsTask = batch.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId && a.ArchivedAt == null && a.OwnerPersonId == null)
            .OrderBy(a => a.DisplayName)
            .ToList();
        var countTask = batch.Query<ChannelAccount>()
            .Count(a => a.OrgId == caller.OrgId && a.ChannelId == TelegramChannel.Id);
        await batch.Execute(ct);
        return (await configsTask, await agentsTask, (int)await countTask);
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/channels/telegram")]
    public static TelegramAdminView Get(
        [NotBody] IReadOnlyList<ChannelConfig> configs,
        [NotBody] IReadOnlyList<AgentDefinition> agents,
        [NotBody] int linkedCount,
        TelegramPollingSignal signal)
    {
        var orgConfig = configs.FirstOrDefault(c => string.IsNullOrEmpty(c.AgentId));
        var byAgent = configs
            .Where(c => !string.IsNullOrEmpty(c.AgentId))
            .ToDictionary(c => c.AgentId!, StringComparer.Ordinal);

        var agentSlots = agents.Select(a =>
        {
            if (byAgent.TryGetValue(a.Id, out var c))
            {
                return new TelegramBotSlotView(
                    a.Id,
                    c.Enabled,
                    !string.IsNullOrEmpty(c.ProtectedSecret),
                    c.SecretLast4,
                    c.BotHandle,
                    c.HasTopicsEnabled,
                    c.Enabled && signal.IsRunning(c.Id));
            }
            return new TelegramBotSlotView(a.Id, false, false, null, null, false, false);
        }).ToList();

        return orgConfig is null
            ? new TelegramAdminView(false, false, null, null, false, false, linkedCount, agentSlots)
            : new TelegramAdminView(
                orgConfig.Enabled,
                !string.IsNullOrEmpty(orgConfig.ProtectedSecret),
                orgConfig.SecretLast4,
                orgConfig.BotHandle,
                orgConfig.HasTopicsEnabled,
                orgConfig.Enabled && signal.IsRunning(orgConfig.Id),
                linkedCount,
                agentSlots);
    }
}
