using JasperFx.Core;
using Marten;
using Meshstead.Boards;
using Meshstead.Delivery;
using Meshstead.Identity;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Delivery;

/// <summary>
/// Sends one encrypted Web Push notification for one <see cref="PushDevice"/>, validating session security-stamp freshness,
/// the 30-day session lifetime, and live room membership immediately before posting.
/// </summary>
public static class SendWebPushHandler
{
    public static readonly TimeSpan DeviceMaxIdle = TimeSpan.FromDays(30);

    public static void Configure(HandlerChain chain) =>
        chain.OnException<WebPushTransientException>()
            .ScheduleRetry(5.Seconds(), 30.Seconds(), 2.Minutes())
            .Then.Discard();

    public static async Task<RecordDeliveryChannelStatus?> Handle(
        SendWebPush cmd,
        IDocumentSession session,
        UserManager<MeshsteadUser> users,
        IWebPushTransport transport,
        TimeProvider clock,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger(typeof(SendWebPushHandler));

        var batch = session.CreateBatchQuery();
        var deliveryTask = batch.Load<Meshstead.Delivery.Delivery>(cmd.DeliveryId);
        var deviceTask = batch.Load<PushDevice>(cmd.DeviceId);
        await batch.Execute(ct);

        var delivery = await deliveryTask;
        var device = await deviceTask;
        if (delivery is null || device is null || device.PersonId != delivery.PersonId || device.OrgId != delivery.OrgId)
            return null;

        var now = clock.GetUtcNow();
        var user = await users.FindByIdAsync(device.PersonId.ToString());
        if (user is null
            || string.IsNullOrEmpty(user.SecurityStamp)
            || !string.Equals(device.SecurityStamp, user.SecurityStamp, StringComparison.Ordinal)
            || now - device.LastSeenAt > DeviceMaxIdle)
        {
            session.Delete(device);
            logger.LogInformation("Dropped stale push device {DeviceId} for person {PersonId}.", device.Id, device.PersonId);
            return null;
        }

        if (delivery.BoardId is { } boardId)
        {
            // Re-verify live board visibility in case access changed while a retry was waiting.
            var board = await session.LoadAsync<WorkBoard>(boardId, ct);
            if (board is null || board.Archived || board.OrgId != delivery.OrgId)
                return null;
            var orgSnapshot = await new MartenOrgSnapshotSource(session).GetAsync(new OrgId(delivery.OrgId), ct);
            if (!BoardStore.CanSee(board, new PersonId(delivery.PersonId), orgSnapshot))
                return null;
        }
        else
        {
            // Re-verify live room membership in case the person lost access while a retry was waiting.
            var room = await session.LoadAsync<Room>(delivery.RoomId, ct);
            if (room is null || room.Gone || !room.People.Contains(delivery.PersonId))
                return null;
        }

        var payload = new WebPushPayload(
            delivery.Title,
            delivery.Body,
            delivery.Url,
            $"delivery:{delivery.Id:N}",
            DeliveryIds.Topic(delivery.Id));

        var result = await transport.SendAsync(device, payload, ct);
        switch (result.Outcome)
        {
            case WebPushSendOutcome.Sent:
                device.LastPushedAt = now;
                session.Store(device);
                return new RecordDeliveryChannelStatus(delivery.Id, WebPushChannel.Id, ChannelDeliveryState.Sent, now);

            case WebPushSendOutcome.Gone:
                session.Delete(device);
                logger.LogInformation("Removed gone push device {DeviceId} after push status {StatusCode}.", device.Id, result.StatusCode);
                return null;

            case WebPushSendOutcome.TransientFailure:
                logger.LogWarning("Transient Web Push failure for delivery {DeliveryId} device {DeviceId}: status {StatusCode}.",
                    delivery.Id, device.Id, result.StatusCode);
                throw new WebPushTransientException(result.StatusCode, result.Reason);

            case WebPushSendOutcome.PermanentFailure:
                logger.LogWarning("Permanent Web Push failure for delivery {DeliveryId} device {DeviceId}: status {StatusCode} ({Reason}).",
                    delivery.Id, device.Id, result.StatusCode, result.Reason);
                return null;

            default:
                return null;
        }
    }
}
