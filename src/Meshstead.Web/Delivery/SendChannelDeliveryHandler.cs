using JasperFx.Core;
using Marten;
using Meshstead.Agents;
using Meshstead.Channels;
using Meshstead.Delivery;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Channels;
using Microsoft.Extensions.Logging;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Delivery;

/// <summary>
/// Dispatches one authorized <see cref="Delivery"/> over a linked <see cref="ChannelAccount"/>,
/// routing to a dedicated per-agent bot or Private-Chat Topic when configured and re-verifying
/// live room membership, visibility, and approval state immediately before sending.
/// </summary>
public static class SendChannelDeliveryHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<ChannelTransientException>()
            .ScheduleRetry(5.Seconds(), 30.Seconds(), 2.Minutes())
            .Then.Discard();

    public static async Task Handle(
        SendChannelDelivery cmd,
        IDocumentSession session,
        ChannelDirectory channels,
        ChannelSecretStore secretStore,
        PublicUrl publicUrl,
        TimeProvider clock,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger(typeof(SendChannelDeliveryHandler));

        var batch = session.CreateBatchQuery();
        var deliveryTask = batch.Load<Meshstead.Delivery.Delivery>(cmd.DeliveryId);
        var accountTask = batch.Load<ChannelAccount>(cmd.AccountId);
        await batch.Execute(ct);

        var delivery = await deliveryTask;
        var account = await accountTask;
        var now = clock.GetUtcNow();
        var isActiveInbound = account is not null
            && delivery is not null
            && account.LastInboundThreadId == delivery.ThreadId
            && account.LastInboundAt is { } lastInbound
            && now - lastInbound <= ChannelAccount.ActiveConversationWindow;

        if (delivery is null || account is null || (!account.DeliveryEnabled && !isActiveInbound)
            || account.PersonId != delivery.PersonId || account.OrgId != delivery.OrgId)
            return;

        var channel = channels.Find(account.ChannelId);
        if (channel is null)
            return;

        var metaBatch = session.CreateBatchQuery();
        var roomTask = metaBatch.Load<Room>(delivery.RoomId);
        var threadTask = metaBatch.Load<ConversationThread>(delivery.ThreadId);
        var messageTask = delivery.MessageId is { } mid ? metaBatch.Load<MessageRecord>(mid) : null;
        await metaBatch.Execute(ct);

        var room = await roomTask;
        var thread = await threadTask;
        if (room is null || room.Gone || !room.People.Contains(delivery.PersonId))
            return;
        if (thread is null || thread.Closed || thread.RoomId != room.Id)
            return;

        var orgSnapshot = await new MartenOrgSnapshotSource(session).GetAsync(new OrgId(delivery.OrgId), ct);

        MessageRecord? message = messageTask is not null ? await messageTask : null;
        if (delivery.MessageId is not null)
        {
            if (message is null || message.ThreadId != thread.Id)
                return;
            if (!VisibilityPolicy.CanSee(new PersonId(delivery.PersonId), message.ToVisibility(), orgSnapshot))
                return;
        }

        PendingApproval? pending = null;
        if (delivery.Kind == DeliveryKind.ApprovalRequested)
        {
            if (delivery.TurnId is not { } turnId || string.IsNullOrEmpty(delivery.CallId))
                return;
            var key = TurnStepRecord.CallKey(turnId, delivery.CallId);
            if (!thread.PendingApprovals.TryGetValue(key, out pending))
                return;
            if (pending.ExpiresAt <= now)
                return;
            if (!ApprovalAuthority.CanSeeCard(new PersonId(delivery.PersonId), pending, new RoomId(room.Id), orgSnapshot))
                return;
        }

        var agentId = delivery.Kind switch
        {
            DeliveryKind.ApprovalRequested => pending!.Agent,
            _ when message?.AuthorKind == AuthorKind.Agent => message.AuthorId,
            _ when room.Agents.Count == 1 => room.Agents[0],
            _ => null,
        };
        var agent = !string.IsNullOrEmpty(agentId) ? await session.LoadAsync<AgentDefinition>(agentId, ct) : null;

        var resolvedBot = await secretStore.TryResolveBotForDeliveryAsync(
            delivery.OrgId,
            account.ChannelId,
            account,
            agentId,
            room.Kind == RoomKind.Private,
            ct);
        if (resolvedBot is not { } bot)
            return;

        string body;
        IReadOnlyList<ChannelActionButton>? buttons = null;

        if (delivery.Kind == DeliveryKind.ApprovalRequested)
        {
            var token = ChannelApprovalAction.NewToken();
            var action = new ChannelApprovalAction
            {
                Id = token,
                OrgId = delivery.OrgId,
                PersonId = delivery.PersonId,
                RoomId = delivery.RoomId,
                ThreadId = delivery.ThreadId,
                TurnId = delivery.TurnId!.Value,
                CallId = delivery.CallId!,
                ExpiresAt = pending!.ExpiresAt,
            };
            session.Insert(action);

            var reason = string.IsNullOrWhiteSpace(pending.Reason) ? delivery.Body : pending.Reason.Trim();
            body = string.IsNullOrWhiteSpace(pending.Tool) ? reason : $"{reason}\nTool: {pending.Tool}";
            buttons =
            [
                new("Approve", ChannelApprovalAction.GrantData(token)),
                new("Deny", ChannelApprovalAction.DenyData(token)),
            ];
        }
        else
        {
            body = !string.IsNullOrWhiteSpace(message?.Text) ? message.Text : delivery.Body;
        }

        // Resolve or auto-create a Private-Chat Topic when the org bot has Threaded Mode enabled.
        ChannelTopicLink? topicLink = null;
        if (!bot.IsDedicatedAgentBot && bot.Config.HasTopicsEnabled)
        {
            var topicLinkId = ChannelIds.TopicLinkId(account.ChannelId, bot.Config.BotKey, account.ExternalSpaceId, room.Id);
            topicLink = await session.LoadAsync<ChannelTopicLink>(topicLinkId, ct);
            if (topicLink is null)
            {
                var topicTitle = room.Kind == RoomKind.Private
                    ? (agent?.DisplayName ?? room.Name)
                    : $"# {room.Name}";
                var createdTopicId = await channel.CreateTopicAsync(bot.Secret, account.ExternalSpaceId, topicTitle, ct);
                if (!string.IsNullOrEmpty(createdTopicId))
                {
                    topicLink = new ChannelTopicLink
                    {
                        Id = topicLinkId,
                        OrgId = delivery.OrgId,
                        PersonId = delivery.PersonId,
                        ChannelId = account.ChannelId,
                        BotKey = bot.Config.BotKey,
                        ExternalSpaceId = account.ExternalSpaceId,
                        ExternalThreadId = createdTopicId,
                        RoomId = room.Id,
                        AgentId = room.Kind == RoomKind.Private ? agentId : null,
                        ActiveThreadId = delivery.ThreadId,
                        CreatedAt = now,
                    };
                }
            }
            else
            {
                topicLink.ActiveThreadId = delivery.ThreadId;
            }

            if (topicLink is not null)
                session.Store(topicLink);
        }

        var isPrivateReply = delivery.Kind == DeliveryKind.AgentReply && room.Kind == RoomKind.Private;
        var omitHeader = isPrivateReply && (bot.IsDedicatedAgentBot || topicLink is not null);
        var omitUrl = isPrivateReply;

        var fullUrl = $"{publicUrl.Value.ToString().TrimEnd('/')}{delivery.Url}";
        var outbound = new ChannelOutboundMessage(
            delivery.Id,
            account.ExternalSpaceId,
            delivery.Title,
            body,
            fullUrl,
            buttons,
            ExternalThreadId: topicLink?.ExternalThreadId,
            OmitHeader: omitHeader,
            OmitUrl: omitUrl);

        var result = await channel.SendAsync(bot.Secret, outbound, ct);
        switch (result.Outcome)
        {
            case ChannelSendOutcome.Sent:
                account.LastDeliveredAt = now;
                delivery.Channels[account.ChannelId] = new ChannelDeliveryStatus(ChannelDeliveryState.Sent, now);
                session.Store(account);
                session.Store(delivery);

                if (!string.IsNullOrEmpty(result.ExternalMessageId))
                {
                    var spaceKey = bot.IsDedicatedAgentBot ? $"{bot.Config.BotKey}:{account.ExternalSpaceId}" : account.ExternalSpaceId;
                    session.Store(new ChannelMessageLink
                    {
                        Id = ChannelIds.MessageLinkId(account.ChannelId, spaceKey, result.ExternalMessageId),
                        OrgId = delivery.OrgId,
                        PersonId = delivery.PersonId,
                        ChannelId = account.ChannelId,
                        ExternalSpaceId = account.ExternalSpaceId,
                        ExternalMessageId = result.ExternalMessageId,
                        RoomId = delivery.RoomId,
                        ThreadId = delivery.ThreadId,
                        AgentId = agentId,
                        Direction = ChannelMessageDirection.Outbound,
                        CreatedAt = now,
                    });
                }
                break;

            case ChannelSendOutcome.Unreachable:
                if (bot.IsDedicatedAgentBot && !string.IsNullOrEmpty(agentId))
                {
                    account.ActivatedAgentBots.RemoveAll(a => string.Equals(a, agentId, StringComparison.Ordinal));
                }
                else
                {
                    account.DeliveryEnabled = false;
                }
                delivery.Channels[account.ChannelId] = new ChannelDeliveryStatus(
                    ChannelDeliveryState.Failed, now, result.Reason ?? "Unreachable");
                session.Store(account);
                session.Store(delivery);
                logger.LogInformation(
                    "Disabled {ChannelId} delivery ({BotKey}) for account {AccountId} after unreachable response ({StatusCode}).",
                    account.ChannelId, bot.Config.BotKey, account.Id, result.StatusCode);
                break;

            case ChannelSendOutcome.TransientFailure:
                logger.LogWarning(
                    "Transient {ChannelId} delivery failure for delivery {DeliveryId} account {AccountId}: status {StatusCode}.",
                    account.ChannelId, delivery.Id, account.Id, result.StatusCode);
                throw new ChannelTransientException(account.ChannelId, result.StatusCode, result.Reason);

            case ChannelSendOutcome.PermanentFailure:
                delivery.Channels[account.ChannelId] = new ChannelDeliveryStatus(
                    ChannelDeliveryState.Failed, now, result.Reason);
                session.Store(delivery);
                logger.LogWarning(
                    "Permanent {ChannelId} delivery failure for delivery {DeliveryId} account {AccountId}: status {StatusCode} ({Reason}).",
                    account.ChannelId, delivery.Id, account.Id, result.StatusCode, result.Reason);
                break;
        }
    }
}
