using JasperFx.Core;
using Marten;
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
/// re-verifying live room membership, visibility, approval state, and bot config immediately before sending.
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
        if (delivery is null || account is null || !account.DeliveryEnabled
            || account.PersonId != delivery.PersonId || account.OrgId != delivery.OrgId)
            return;

        var channel = channels.Find(account.ChannelId);
        var active = await secretStore.TryGetActiveAsync(account.OrgId, account.ChannelId, ct);
        if (channel is null || active is not { } cfg)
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

        var now = clock.GetUtcNow();
        var orgSnapshot = await new MartenOrgSnapshotSource(session).GetAsync(new OrgId(delivery.OrgId), ct);

        MessageRecord? message = messageTask is not null ? await messageTask : null;
        if (delivery.MessageId is not null)
        {
            if (message is null || message.ThreadId != thread.Id)
                return;
            if (!VisibilityPolicy.CanSee(new PersonId(delivery.PersonId), message.ToVisibility(), orgSnapshot))
                return;
        }

        string body;
        IReadOnlyList<ChannelActionButton>? buttons = null;

        if (delivery.Kind == DeliveryKind.ApprovalRequested)
        {
            if (delivery.TurnId is not { } turnId || string.IsNullOrEmpty(delivery.CallId))
                return;
            var key = TurnStepRecord.CallKey(turnId, delivery.CallId);
            if (!thread.PendingApprovals.TryGetValue(key, out var pending))
                return;
            if (pending.ExpiresAt <= now)
                return;
            if (!ApprovalAuthority.CanSeeCard(new PersonId(delivery.PersonId), pending, new RoomId(room.Id), orgSnapshot))
                return;

            var token = ChannelApprovalAction.NewToken();
            var action = new ChannelApprovalAction
            {
                Id = token,
                OrgId = delivery.OrgId,
                PersonId = delivery.PersonId,
                RoomId = delivery.RoomId,
                ThreadId = delivery.ThreadId,
                TurnId = turnId,
                CallId = delivery.CallId,
                ExpiresAt = pending.ExpiresAt,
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

        var fullUrl = $"{publicUrl.Value.ToString().TrimEnd('/')}{delivery.Url}";
        var outbound = new ChannelOutboundMessage(
            delivery.Id,
            account.ExternalSpaceId,
            delivery.Title,
            body,
            fullUrl,
            buttons);

        var result = await channel.SendAsync(cfg.Secret, outbound, ct);
        switch (result.Outcome)
        {
            case ChannelSendOutcome.Sent:
                account.LastDeliveredAt = now;
                delivery.Channels[account.ChannelId] = new ChannelDeliveryStatus(ChannelDeliveryState.Sent, now);
                session.Store(account);
                session.Store(delivery);

                if (!string.IsNullOrEmpty(result.ExternalMessageId))
                {
                    session.Store(new ChannelMessageLink
                    {
                        Id = ChannelIds.MessageLinkId(account.ChannelId, account.ExternalSpaceId, result.ExternalMessageId),
                        OrgId = delivery.OrgId,
                        PersonId = delivery.PersonId,
                        ChannelId = account.ChannelId,
                        ExternalSpaceId = account.ExternalSpaceId,
                        ExternalMessageId = result.ExternalMessageId,
                        RoomId = delivery.RoomId,
                        ThreadId = delivery.ThreadId,
                        AgentId = message?.AuthorKind == AuthorKind.Agent ? message.AuthorId : null,
                        Direction = ChannelMessageDirection.Outbound,
                        CreatedAt = now,
                    });
                }
                break;

            case ChannelSendOutcome.Unreachable:
                account.DeliveryEnabled = false;
                delivery.Channels[account.ChannelId] = new ChannelDeliveryStatus(
                    ChannelDeliveryState.Failed, now, result.Reason ?? "Unreachable");
                session.Store(account);
                session.Store(delivery);
                logger.LogInformation(
                    "Disabled {ChannelId} delivery for account {AccountId} after unreachable response ({StatusCode}).",
                    account.ChannelId, account.Id, result.StatusCode);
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
