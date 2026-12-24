using Marten;
using Meshstead.Channels;
using Meshstead.Channels.Discord;
using Meshstead.Channels.Telegram;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Channels;

public sealed record LinkCodeView(string Code, string DeepLinkUrl, DateTimeOffset ExpiresAt);

public static class CreateLinkCodeEndpoint
{
    public static async Task<(ProblemDetails, ChannelConfig?)> LoadAsync(
        string channelId,
        string? agentId,
        [NotBody] Person caller,
        IQuerySession session,
        ChannelDirectory channels,
        CancellationToken ct)
    {
        if (ChannelBridgeRules.TryParseChannelId(channelId, out var bridgeSlug))
        {
            var bridge = await session.Query<ChannelBridgeConfig>()
                .FirstOrDefaultAsync(b => b.OrgId == caller.OrgId && b.Slug == bridgeSlug, ct);
            if (bridge is null)
                return (Refusals.NotFound(), null);
            if (!bridge.Enabled || string.IsNullOrEmpty(bridge.ProtectedSigningSecret))
                return (Refusals.Conflict("This channel bridge is not enabled for your organization yet."), null);

            return (WolverineContinue.NoProblems, ChannelSecretStore.ToSyntheticChannelConfig(bridge));
        }

        if (!channels.Has(channelId))
            return (Refusals.NotFound(), null);

        ChannelConfig? cfg = null;
        if (!string.IsNullOrWhiteSpace(agentId))
        {
            cfg = await session.LoadAsync<ChannelConfig>(ChannelIds.AgentConfigId(caller.OrgId, channelId, agentId.Trim()), ct);
        }

        cfg ??= await session.LoadAsync<ChannelConfig>(ChannelIds.ConfigId(caller.OrgId, channelId), ct);
        cfg ??= await session.Query<ChannelConfig>()
            .FirstOrDefaultAsync(c => c.OrgId == caller.OrgId && c.ChannelId == channelId && c.Enabled && c.ProtectedSecret != null, ct);

        if (cfg is null || !cfg.Enabled || string.IsNullOrEmpty(cfg.ProtectedSecret))
            return (Refusals.Conflict("This channel is not enabled for your organization yet."), null);

        return (WolverineContinue.NoProblems, cfg);
    }

    [WolverinePost("/api/me/channels/{channelId}/link-code")]
    public static async Task<LinkCodeView> Post(
        string channelId,
        [NotBody] Person caller,
        [NotBody] ChannelConfig config,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var priorUnused = await session.Query<ChannelLinkCode>()
            .Where(c => c.OrgId == caller.OrgId && c.PersonId == caller.Id && c.ChannelId == channelId && c.UsedAt == null)
            .ToListAsync(ct);

        foreach (var old in priorUnused)
            session.Delete(old);

        var now = clock.GetUtcNow();
        var (displayCode, token, hash) = ChannelLinkCodeFormat.Generate();
        var codeDoc = new ChannelLinkCode
        {
            Id = hash,
            OrgId = caller.OrgId,
            PersonId = caller.Id,
            ChannelId = channelId,
            CreatedAt = now,
            ExpiresAt = now + ChannelLinkCode.Lifetime,
        };
        session.Insert(codeDoc);

        var deepLink = "";
        if (channelId == TelegramChannel.Id && !string.IsNullOrWhiteSpace(config.BotHandle))
            deepLink = $"https://t.me/{config.BotHandle.TrimStart('@')}?start={token}";
        else if (channelId == DiscordChannel.Id && !string.IsNullOrWhiteSpace(config.BotId))
            deepLink = $"https://discord.com/users/{config.BotId}";

        return new LinkCodeView(displayCode, deepLink, codeDoc.ExpiresAt);
    }
}
