using JasperFx;
using Marten;
using Meshstead.Boards;
using Meshstead.Channels;
using Meshstead.Delivery;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Channels;
using Meshstead.Web.Chat;
using Meshstead.Web.Delivery;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Boards;

/// <summary>
/// Evaluates a board card assignment or comment notification intent (<see cref="RequestBoardCardDelivery"/>),
/// verifies live person status, board visibility, and room notification preference, persists one idempotent
/// <see cref="Meshstead.Delivery.Delivery"/>, cascades <see cref="SendWebPush"/> when the recipient is offline,
/// and delivers directly to linked <see cref="ChannelAccount"/>s with <c>DeliveryEnabled</c>.
/// </summary>
public static class BoardCardDeliveryHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<DocumentAlreadyExistsException>().Discard();

    public static async Task<OutgoingMessages> Handle(
        RequestBoardCardDelivery cmd,
        IDocumentSession session,
        IOrgSnapshotSource snapshots,
        ConnectionRegistry registry,
        ChannelDirectory channels,
        ChannelSecretStore secretStore,
        PublicUrl publicUrl,
        TimeProvider clock,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger(typeof(BoardCardDeliveryHandler));
        var deliveryId = DeliveryIds.For(cmd.RecipientPersonId, cmd.SourceKey);

        var batch = session.CreateBatchQuery();
        var existingTask = batch.Load<Meshstead.Delivery.Delivery>(deliveryId);
        var personTask = batch.Load<Person>(cmd.RecipientPersonId);
        var boardTask = batch.Load<WorkBoard>(cmd.BoardId);
        var cardTask = batch.Load<WorkCard>(cmd.CardId);
        var devicesTask = batch.Query<PushDevice>()
            .Where(d => d.OrgId == cmd.OrgId && d.PersonId == cmd.RecipientPersonId)
            .ToList();
        var accountsTask = batch.Query<ChannelAccount>()
            .Where(a => a.OrgId == cmd.OrgId && a.PersonId == cmd.RecipientPersonId)
            .ToList();
        var configsTask = batch.Query<ChannelConfig>()
            .Where(c => c.OrgId == cmd.OrgId && c.Enabled)
            .ToList();
        await batch.Execute(ct);

        if (await existingTask is not null)
            return [];

        var person = await personTask;
        if (person is null || person.DisabledAt is not null || person.OrgId != cmd.OrgId || !Enum.IsDefined(person.Role))
            return [];

        var board = await boardTask;
        var card = await cardTask;
        if (board is null || board.Archived || board.OrgId != cmd.OrgId)
            return [];
        if (card is null || card.OrgId != cmd.OrgId || card.BoardId != board.Id)
            return [];

        var orgSnapshot = await snapshots.GetAsync(new OrgId(cmd.OrgId), ct);
        if (!BoardStore.CanSee(board, new PersonId(cmd.RecipientPersonId), orgSnapshot))
            return [];

        var now = clock.GetUtcNow();
        if (board.RoomId is { } roomId)
        {
            var roomPref = await session.LoadAsync<RoomNotificationPref>(RoomNotificationPref.IdFor(cmd.RecipientPersonId, roomId), ct);
            if (roomPref is not null && roomPref.EffectiveAt(now).Level == NotificationLevel.Muted)
                return [];
        }

        var devices = await devicesTask;
        var isOnline = registry.IsOnline(new PersonId(cmd.RecipientPersonId));
        var webPushEligible = devices.Count > 0 && !isOnline;

        var enabledChannels = (await configsTask)
            .Select(c => c.ChannelId)
            .ToHashSet(StringComparer.Ordinal);
        var eligibleAccounts = (await accountsTask)
            .Where(a => a.DeliveryEnabled && enabledChannels.Contains(a.ChannelId) && channels.Has(a.ChannelId))
            .ToList();

        var title = cmd.Kind switch
        {
            DeliveryKind.BoardCardAssigned => DeliveryText.BoardCardAssignedTitle(cmd.ActorName, cmd.CardNumber),
            DeliveryKind.BoardCardCommented => DeliveryText.BoardCardCommentedTitle(cmd.ActorName, cmd.CardNumber),
            _ => $"Card #{cmd.CardNumber}",
        };
        var body = DeliveryText.PlainPreview(string.IsNullOrWhiteSpace(cmd.PreviewText) ? cmd.CardTitle : cmd.PreviewText);
        var relativeUrl = $"/boards/{board.Id}?card={card.Id}";

        var delivery = new Meshstead.Delivery.Delivery
        {
            Id = deliveryId,
            OrgId = cmd.OrgId,
            PersonId = cmd.RecipientPersonId,
            RoomId = board.RoomId ?? Guid.Empty,
            ThreadId = Guid.Empty,
            BoardId = board.Id,
            SourceKey = cmd.SourceKey,
            Kind = cmd.Kind,
            Title = title,
            Body = body,
            Url = relativeUrl,
            CreatedAt = now,
        };

        if (webPushEligible)
            delivery.Channels[WebPushChannel.Id] = new ChannelDeliveryStatus(ChannelDeliveryState.Pending, now);

        var fullUrl = $"{publicUrl.Value.ToString().TrimEnd('/')}{relativeUrl}";
        foreach (var account in eligibleAccounts)
        {
            var channel = channels.Find(account.ChannelId);
            if (channel is null)
                continue;

            var orgBot = await secretStore.TryGetOrgActiveAsync(cmd.OrgId, account.ChannelId, ct);
            if (orgBot is not { } bot)
                continue;

            var outbound = new ChannelOutboundMessage(
                delivery.Id,
                account.ExternalSpaceId,
                title,
                body,
                fullUrl,
                null);

            try
            {
                var result = await channel.SendAsync(bot.Secret, outbound, ct);
                switch (result.Outcome)
                {
                    case ChannelSendOutcome.Sent:
                        account.LastDeliveredAt = now;
                        session.Store(account);
                        delivery.Channels[account.ChannelId] = new ChannelDeliveryStatus(ChannelDeliveryState.Sent, now);
                        break;

                    case ChannelSendOutcome.Unreachable:
                        account.DeliveryEnabled = false;
                        session.Store(account);
                        delivery.Channels[account.ChannelId] = new ChannelDeliveryStatus(ChannelDeliveryState.Failed, now, result.Reason ?? "Unreachable");
                        break;

                    default:
                        delivery.Channels[account.ChannelId] = new ChannelDeliveryStatus(ChannelDeliveryState.Failed, now, result.Reason);
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Board card notification send failed on {ChannelId} for person {PersonId}.", account.ChannelId, cmd.RecipientPersonId);
                delivery.Channels[account.ChannelId] = new ChannelDeliveryStatus(ChannelDeliveryState.Failed, now, "Send failed");
            }
        }

        session.Insert(delivery);

        var outgoing = new OutgoingMessages();
        if (webPushEligible)
        {
            foreach (var device in devices)
                outgoing.Add(new SendWebPush(delivery.Id, device.Id));
        }

        return outgoing;
    }
}
