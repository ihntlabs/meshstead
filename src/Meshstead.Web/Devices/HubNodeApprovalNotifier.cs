using Meshstead.Devices;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.SignalR;

namespace Meshstead.Web.Devices;

/// <summary>
/// Direct SignalR broadcaster for paired-device live status events over <see cref="ChatHub"/>:
/// <list type="bullet">
/// <item><c>nodeApprovalStatus</c>: sent strictly to the private-room owner's connections currently viewing the thread;</item>
/// <item><c>devicesChanged</c>: sent to all of the owner's browser connections so the Chat Header HUD and Settings → Devices stay in sync.</item>
/// </list>
/// </summary>
public sealed class HubNodeApprovalNotifier(
    ConnectionRegistry chatConnections,
    IHubContext<ChatHub> chatHub,
    ILogger<HubNodeApprovalNotifier> logger) : INodeApprovalNotifier
{
    public const string NodeApprovalStatusEvent = "nodeApprovalStatus";
    public const string DevicesChangedEvent = "devicesChanged";

    public async Task NotifyAsync(NodeApprovalBanner status, CancellationToken ct = default)
    {
        try
        {
            var recipients = chatConnections
                .InThread(status.ThreadId)
                .Where(c => c.Person.Value == status.PersonId)
                .Select(c => c.ConnectionId)
                .ToList();

            if (recipients.Count == 0) return;

            var payload = new NodeApprovalBannerView(
                status.ThreadId,
                status.TurnId,
                status.DeviceId,
                status.DeviceName,
                status.CallKey,
                status.Tool,
                status.Summary,
                status.State,
                status.ApprovalId);

            await chatHub.Clients.Clients(recipients)
                .SendAsync(NodeApprovalStatusEvent, payload, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not push node approval status for call {CallKey}.", status.CallKey);
        }
    }

    public async Task NotifyDevicesChangedAsync(Guid personId, CancellationToken ct = default)
    {
        try
        {
            var recipients = chatConnections.ConnectionsOf(new PersonId(personId));
            if (recipients.Count == 0) return;
            await chatHub.Clients.Clients(recipients)
                .SendAsync(DevicesChangedEvent, new { }, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not push devicesChanged notice for person {PersonId}.", personId);
        }
    }
}

public sealed record NodeApprovalBannerView(
    Guid ThreadId,
    Guid TurnId,
    Guid DeviceId,
    string DeviceName,
    string CallKey,
    string Tool,
    string Summary,
    string State,
    string? ApprovalId);
