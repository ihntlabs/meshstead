using Marten;
using Meshstead.Channels;
using Meshstead.Channels.Telegram;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Web.Channels;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record PutTelegramChannel(bool Enabled, string? BotToken)
{
    /// <summary>Leaves the bot token out, so logging or diagnostics never print it.</summary>
    public override string ToString() => $"{nameof(PutTelegramChannel)} {{ Enabled = {Enabled} }}";
}

internal static class TelegramBotConfigHelper
{
    public static async Task<(ProblemDetails, TelegramBotInfo?)> ValidateAsync(
        PutTelegramChannel? cmd,
        Guid targetConfigId,
        Guid orgId,
        ChannelConfig? existing,
        IQuerySession session,
        ITelegramBotApi api,
        ISecretProtector protector,
        CancellationToken ct)
    {
        if (cmd is null)
            return (Refusals.BadRequest("Telegram settings are required."), null);

        string? tokenToVerify = null;
        if (!string.IsNullOrWhiteSpace(cmd.BotToken))
        {
            if (!TelegramTokenPolicy.TryNormalize(cmd.BotToken, out var normalized, out var err))
                return (Refusals.BadRequest(err ?? "Invalid Telegram bot token."), null);
            tokenToVerify = normalized;
        }
        else if (cmd.Enabled)
        {
            if (existing is null || string.IsNullOrEmpty(existing.ProtectedSecret))
                return (Refusals.BadRequest("A bot token is required to enable Telegram."), null);

            if (!protector.TryUnprotect(existing.ProtectedSecret, out var saved) || string.IsNullOrEmpty(saved))
                return (Refusals.BadRequest("Saved bot token could not be decrypted. Enter a new bot token."), null);

            tokenToVerify = saved;
        }

        if (tokenToVerify is null)
            return (WolverineContinue.NoProblems, null);

        var (ok, bot, error) = await api.GetMeAsync(tokenToVerify, ct);
        if (!ok || bot is null)
            return (Refusals.BadRequest(error ?? "Could not verify Telegram bot token."), null);

        var duplicate = await session.Query<ChannelConfig>()
            .FirstOrDefaultAsync(c => c.OrgId == orgId
                && c.ChannelId == TelegramChannel.Id
                && c.Id != targetConfigId
                && c.BotId == bot.BotId, ct);
        if (duplicate is not null)
            return (Refusals.Conflict("This Telegram bot token is already assigned to another configuration."), null);

        return (WolverineContinue.NoProblems, bot);
    }

    public static async Task SaveAsync(
        PutTelegramChannel cmd,
        Guid targetConfigId,
        string? agentId,
        ChannelConfig? existing,
        TelegramBotInfo? bot,
        Person caller,
        IDocumentSession session,
        ISecretProtector protector,
        TelegramPollingSignal signal,
        TimeProvider clock,
        CancellationToken ct)
    {
        var cfg = existing ?? new ChannelConfig
        {
            Id = targetConfigId,
            OrgId = caller.OrgId,
            ChannelId = TelegramChannel.Id,
            AgentId = agentId,
        };

        cfg.AgentId = agentId;
        cfg.Enabled = cmd.Enabled;
        if (TelegramTokenPolicy.TryNormalize(cmd.BotToken, out var normalized, out _))
        {
            cfg.ProtectedSecret = protector.Protect(normalized);
            cfg.SecretLast4 = ProviderDirectory.Last4(normalized);
        }

        if (bot is not null)
        {
            cfg.BotId = bot.BotId;
            cfg.BotHandle = string.IsNullOrWhiteSpace(bot.Username) ? bot.DisplayName : bot.Username;
            cfg.HasTopicsEnabled = bot.HasTopicsEnabled;
        }

        cfg.UpdatedAt = clock.GetUtcNow();
        cfg.UpdatedBy = caller.Id;

        session.Store(cfg);
        await session.SaveChangesAsync(ct);
        signal.NotifyChanged();
    }
}
