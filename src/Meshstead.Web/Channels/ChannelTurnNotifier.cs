using System.Collections.Concurrent;
using System.Text;
using Marten;
using Meshstead.Channels;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Meshstead.Web.Chat;
using Microsoft.Extensions.Logging;

namespace Meshstead.Web.Channels;

/// <summary>
/// Wraps <see cref="HubTurnNotifier"/> to stream live token drafts via <see cref="IMessagingChannel.SendDraftAsync"/>
/// (Telegram <c>sendMessageDraft</c>) while a person is actively chatting from a messaging channel.
/// Strictly best-effort: never blocks or fails a turn.
/// </summary>
public sealed class ChannelTurnNotifier(
    HubTurnNotifier inner,
    IDocumentStore store,
    ChannelDirectory channels,
    ChannelSecretStore secretStore,
    TimeProvider clock,
    ILogger<ChannelTurnNotifier> logger) : ITurnNotifier
{
    private static readonly TimeSpan DraftThrottle = TimeSpan.FromMilliseconds(250);
    private const int MaxDraftChars = 3800;

    private readonly ConcurrentDictionary<Guid, ActiveTurnStream> _streams = new();

    public async Task TurnStarted(TurnContext ctx, bool listening = false)
    {
        await inner.TurnStarted(ctx, listening);

        try
        {
            var targets = await ResolveActiveTargetsAsync(ctx);
            if (targets.Count == 0)
                return;

            var bytes = ctx.Turn.Value.ToByteArray();
            var raw = Math.Abs(BitConverter.ToInt32(bytes, 0));
            var draftId = raw == 0 ? 1 : raw;

            _streams[ctx.Turn.Value] = new ActiveTurnStream(draftId, targets, clock.GetUtcNow() - DraftThrottle);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Channel draft target lookup failed for turn {TurnId}.", ctx.Turn.Value);
        }
    }

    public async Task Delta(TurnContext ctx, string text)
    {
        await inner.Delta(ctx, text);

        if (!_streams.TryGetValue(ctx.Turn.Value, out var state))
            return;

        string? snapshot = null;
        var now = clock.GetUtcNow();
        lock (state.Gate)
        {
            if (state.Buffer.Length < MaxDraftChars)
                state.Buffer.Append(text);

            if (now - state.LastSentAt >= DraftThrottle && state.Buffer.Length > 0)
            {
                state.LastSentAt = now;
                var current = state.Buffer.ToString();
                snapshot = current.Length <= MaxDraftChars ? current : current[..MaxDraftChars];
            }
        }

        if (snapshot is null)
            return;

        foreach (var target in state.Targets)
        {
            try
            {
                await target.Channel.SendDraftAsync(
                    target.Secret,
                    target.ExternalSpaceId,
                    state.DraftId,
                    snapshot,
                    target.ExternalThreadId,
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Channel SendDraftAsync failed for turn {TurnId}.", ctx.Turn.Value);
            }
        }
    }

    public Task MessagePosted(MessageRecord record) => inner.MessagePosted(record);

    public Task TurnCompleted(TurnContext ctx)
    {
        _streams.TryRemove(ctx.Turn.Value, out _);
        return inner.TurnCompleted(ctx);
    }

    public Task TurnFailed(TurnContext ctx, string userMessage, string detail)
    {
        _streams.TryRemove(ctx.Turn.Value, out _);
        return inner.TurnFailed(ctx, userMessage, detail);
    }

    public Task StepRetrying(TurnContext ctx)
    {
        if (_streams.TryGetValue(ctx.Turn.Value, out var state))
        {
            lock (state.Gate)
                state.Buffer.Clear();
        }
        return inner.StepRetrying(ctx);
    }

    public Task ToolStarted(TurnContext ctx, string callId, string tool) =>
        inner.ToolStarted(ctx, callId, tool);

    public Task ToolFinished(TurnContext ctx, string callId, ToolOutcome outcome) =>
        inner.ToolFinished(ctx, callId, outcome);

    public Task TurnPart(TurnContext ctx, TurnPartAdded part, long seq) =>
        inner.TurnPart(ctx, part, seq);

    public Task ApprovalRequested(TurnContext ctx, PendingApproval approval, bool listening = false) =>
        inner.ApprovalRequested(ctx, approval, listening);

    public Task ApprovalResolved(TurnContext ctx, PendingApproval approval, bool granted, string reason, Guid? by) =>
        inner.ApprovalResolved(ctx, approval, granted, reason, by);

    public Task StandingApprovalTakenBack(Guid owner, Guid ruleId) =>
        inner.StandingApprovalTakenBack(owner, ruleId);

    public Task PromptCacheChanged(TurnContext ctx, PromptCacheState? state) =>
        inner.PromptCacheChanged(ctx, state);

    public Task ChecklistUpdated(TurnContext ctx, IReadOnlyList<ChecklistItem> tasks) =>
        inner.ChecklistUpdated(ctx, tasks);

    private async Task<List<DraftTarget>> ResolveActiveTargetsAsync(TurnContext ctx)
    {
        var cutoff = clock.GetUtcNow() - ChannelAccount.ActiveConversationWindow;
        await using var q = store.QuerySession();
        var candidates = await q.Query<ChannelAccount>()
            .Where(a => a.OrgId == ctx.Org.Value
                && a.DeliveryEnabled
                && a.LastInboundThreadId == ctx.Thread.Value
                && a.LastInboundAt != null
                && a.LastInboundAt >= cutoff)
            .ToListAsync();

        var targets = new List<DraftTarget>();
        if (candidates.Count == 0)
            return targets;

        var room = await q.LoadAsync<Room>(ctx.Room.Value);
        if (room is null || room.Gone)
            return targets;

        foreach (var account in candidates)
        {
            if (!ctx.Audience.Contains(new PersonId(account.PersonId)))
                continue;

            // bridge-v1 does not define streaming token draft events.
            if (ChannelBridgeRules.IsBridgeChannelId(account.ChannelId))
                continue;

            var channel = channels.Find(account.ChannelId);
            if (channel is null)
                continue;

            var resolved = await secretStore.TryResolveBotForDeliveryAsync(
                ctx.Org.Value,
                account.ChannelId,
                account,
                ctx.Agent.Value,
                room.Kind == RoomKind.Private,
                CancellationToken.None);
            if (resolved is not { } bot)
                continue;

            string? externalThreadId = null;
            if (!bot.IsDedicatedAgentBot && bot.Config.HasTopicsEnabled)
            {
                var topicLink = await q.LoadAsync<ChannelTopicLink>(
                    ChannelIds.TopicLinkId(account.ChannelId, bot.Config.BotKey, account.ExternalSpaceId, room.Id));
                externalThreadId = topicLink?.ExternalThreadId;
            }

            targets.Add(new DraftTarget(channel, bot.Secret, account.ExternalSpaceId, externalThreadId));
        }

        return targets;
    }

    private sealed record DraftTarget(
        IMessagingChannel Channel,
        string Secret,
        string ExternalSpaceId,
        string? ExternalThreadId);

    private sealed class ActiveTurnStream(int draftId, List<DraftTarget> targets, DateTimeOffset lastSentAt)
    {
        public object Gate { get; } = new();
        public int DraftId { get; } = draftId;
        public List<DraftTarget> Targets { get; } = targets;
        public StringBuilder Buffer { get; } = new();
        public DateTimeOffset LastSentAt { get; set; } = lastSentAt;
    }
}
