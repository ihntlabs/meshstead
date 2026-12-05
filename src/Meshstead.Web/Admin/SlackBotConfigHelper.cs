using Marten;
using Meshstead.Channels;
using Meshstead.Channels.Slack;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Web.Channels;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record PutSlackChannel(bool Enabled, string? BotToken, string? AppToken)
{
    /// <summary>Leaves bot and app tokens out, so logging or diagnostics never print them.</summary>
    public override string ToString() => $"{nameof(PutSlackChannel)} {{ Enabled = {Enabled} }}";
}

internal static class SlackBotConfigHelper
{
    public static async Task<(ProblemDetails, SlackBotInfo?)> ValidateAsync(
        PutSlackChannel? cmd,
        Guid targetConfigId,
        Guid orgId,
        ChannelConfig? existing,
        IQuerySession session,
        ISlackApi api,
        ISecretProtector protector,
        CancellationToken ct)
    {
        if (cmd is null)
            return (Refusals.BadRequest("Slack settings are required."), null);

        string? botTokenToVerify = null;
        if (!string.IsNullOrWhiteSpace(cmd.BotToken))
        {
            if (!SlackTokenPolicy.TryNormalizeBotToken(cmd.BotToken, out var normalizedBot, out var botErr))
                return (Refusals.BadRequest(botErr ?? "Invalid Slack bot token."), null);
            botTokenToVerify = normalizedBot;
        }
        else if (cmd.Enabled)
        {
            if (existing is null || string.IsNullOrEmpty(existing.ProtectedSecret))
                return (Refusals.BadRequest("A bot token (xoxb-) is required to enable Slack."), null);

            if (!protector.TryUnprotect(existing.ProtectedSecret, out var savedBot) || string.IsNullOrEmpty(savedBot))
                return (Refusals.BadRequest("Saved bot token could not be decrypted. Enter a new bot token."), null);

            botTokenToVerify = savedBot;
        }

        if (!string.IsNullOrWhiteSpace(cmd.AppToken))
        {
            if (!SlackTokenPolicy.TryNormalizeAppToken(cmd.AppToken, out _, out var appErr))
                return (Refusals.BadRequest(appErr ?? "Invalid Slack app-level token."), null);
        }
        else if (cmd.Enabled)
        {
            if (existing is null || string.IsNullOrEmpty(existing.ProtectedAppSecret))
                return (Refusals.BadRequest("An app-level token (xapp-) is required to enable Slack Socket Mode."), null);

            if (!protector.TryUnprotect(existing.ProtectedAppSecret, out var savedApp) || string.IsNullOrEmpty(savedApp))
                return (Refusals.BadRequest("Saved app-level token could not be decrypted. Enter a new app-level token."), null);
        }

        if (botTokenToVerify is null)
            return (WolverineContinue.NoProblems, null);

        var (ok, bot, error) = await api.AuthTestAsync(botTokenToVerify, ct);
        if (!ok || bot is null)
            return (Refusals.BadRequest(error ?? "Could not verify Slack bot token."), null);

        var duplicate = await session.Query<ChannelConfig>()
            .FirstOrDefaultAsync(c => c.OrgId == orgId
                && c.ChannelId == SlackChannel.Id
                && c.Id != targetConfigId
                && c.BotId == bot.BotUserId, ct);
        if (duplicate is not null)
            return (Refusals.Conflict("This Slack bot token is already assigned to another configuration."), null);

        return (WolverineContinue.NoProblems, bot);
    }

    public static (IStorageAction<ChannelConfig>, OutgoingMessages) BuildStoreAction(
        PutSlackChannel cmd,
        Guid targetConfigId,
        string? agentId,
        ChannelConfig? existing,
        SlackBotInfo? bot,
        Person caller,
        ISecretProtector protector,
        TimeProvider clock)
    {
        var cfg = existing ?? new ChannelConfig
        {
            Id = targetConfigId,
            OrgId = caller.OrgId,
            ChannelId = SlackChannel.Id,
            AgentId = agentId,
        };

        cfg.AgentId = agentId;
        cfg.Enabled = cmd.Enabled;

        if (SlackTokenPolicy.TryNormalizeBotToken(cmd.BotToken, out var normalizedBot, out _))
        {
            cfg.ProtectedSecret = protector.Protect(normalizedBot);
            cfg.SecretLast4 = ProviderDirectory.Last4(normalizedBot);
        }

        if (SlackTokenPolicy.TryNormalizeAppToken(cmd.AppToken, out var normalizedApp, out _))
        {
            cfg.ProtectedAppSecret = protector.Protect(normalizedApp);
            cfg.AppSecretLast4 = ProviderDirectory.Last4(normalizedApp);
        }

        if (bot is not null)
        {
            cfg.BotId = bot.BotUserId;
            cfg.BotHandle = string.IsNullOrWhiteSpace(bot.Handle) ? bot.DisplayName : bot.Handle;
            cfg.HasTopicsEnabled = false;
        }

        cfg.UpdatedAt = clock.GetUtcNow();
        cfg.UpdatedBy = caller.Id;

        return (Storage.Store(cfg), [new SlackSocketConfigChanged()]);
    }
}
