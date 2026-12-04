using Marten;
using Meshstead.Channels;
using Meshstead.Channels.Discord;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Web.Channels;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record PutDiscordChannel(bool Enabled, string? BotToken)
{
    /// <summary>Leaves the bot token out, so logging or diagnostics never print it.</summary>
    public override string ToString() => $"{nameof(PutDiscordChannel)} {{ Enabled = {Enabled} }}";
}

internal static class DiscordBotConfigHelper
{
    public static string? BuildInviteUrl(string? botUserId) =>
        string.IsNullOrWhiteSpace(botUserId)
            ? null
            : $"https://discord.com/oauth2/authorize?client_id={Uri.EscapeDataString(botUserId.Trim())}&scope=bot%20applications.commands&permissions=2048";

    public static async Task<(ProblemDetails, DiscordBotInfo?)> ValidateAsync(
        PutDiscordChannel? cmd,
        Guid targetConfigId,
        Guid orgId,
        ChannelConfig? existing,
        IQuerySession session,
        IDiscordBotApi api,
        ISecretProtector protector,
        CancellationToken ct)
    {
        if (cmd is null)
            return (Refusals.BadRequest("Discord settings are required."), null);

        string? tokenToVerify = null;
        if (!string.IsNullOrWhiteSpace(cmd.BotToken))
        {
            if (!DiscordTokenPolicy.TryNormalize(cmd.BotToken, out var normalized, out var err))
                return (Refusals.BadRequest(err ?? "Invalid Discord bot token."), null);
            tokenToVerify = normalized;
        }
        else if (cmd.Enabled)
        {
            if (existing is null || string.IsNullOrEmpty(existing.ProtectedSecret))
                return (Refusals.BadRequest("A bot token is required to enable Discord."), null);

            if (!protector.TryUnprotect(existing.ProtectedSecret, out var saved) || string.IsNullOrEmpty(saved))
                return (Refusals.BadRequest("Saved bot token could not be decrypted. Enter a new bot token."), null);

            tokenToVerify = saved;
        }

        if (tokenToVerify is null)
            return (WolverineContinue.NoProblems, null);

        var (ok, bot, error) = await api.GetMeAsync(tokenToVerify, ct);
        if (!ok || bot is null)
            return (Refusals.BadRequest(error ?? "Could not verify Discord bot token."), null);

        var duplicate = await session.Query<ChannelConfig>()
            .FirstOrDefaultAsync(c => c.OrgId == orgId
                && c.ChannelId == DiscordChannel.Id
                && c.Id != targetConfigId
                && c.BotId == bot.BotUserId, ct);
        if (duplicate is not null)
            return (Refusals.Conflict("This Discord bot token is already assigned to another configuration."), null);

        return (WolverineContinue.NoProblems, bot);
    }

    public static async Task SaveAsync(
        PutDiscordChannel cmd,
        Guid targetConfigId,
        string? agentId,
        ChannelConfig? existing,
        DiscordBotInfo? bot,
        Person caller,
        IDocumentSession session,
        ISecretProtector protector,
        DiscordGatewaySignal signal,
        TimeProvider clock,
        CancellationToken ct)
    {
        var cfg = existing ?? new ChannelConfig
        {
            Id = targetConfigId,
            OrgId = caller.OrgId,
            ChannelId = DiscordChannel.Id,
            AgentId = agentId,
        };

        cfg.AgentId = agentId;
        cfg.Enabled = cmd.Enabled;
        if (DiscordTokenPolicy.TryNormalize(cmd.BotToken, out var normalized, out _))
        {
            cfg.ProtectedSecret = protector.Protect(normalized);
            cfg.SecretLast4 = ProviderDirectory.Last4(normalized);
        }

        if (bot is not null)
        {
            cfg.BotId = bot.BotUserId;
            cfg.BotHandle = string.IsNullOrWhiteSpace(bot.Handle) ? bot.DisplayName : bot.Handle;
            cfg.HasTopicsEnabled = false;
        }

        cfg.UpdatedAt = clock.GetUtcNow();
        cfg.UpdatedBy = caller.Id;

        session.Store(cfg);
        await session.SaveChangesAsync(ct);
        signal.NotifyChanged();
    }
}
