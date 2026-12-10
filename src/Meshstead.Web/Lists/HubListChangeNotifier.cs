using Meshstead.Tools;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.SignalR;

namespace Meshstead.Web.Lists;

/// <summary>
/// Broadcasts org-scoped SharedList change events to SignalR org groups.
/// Carries only ids and event kind; clients refetch via visibility-gated list endpoints.
/// </summary>
public sealed class HubListChangeNotifier(
    IHubContext<ChatHub> hub,
    ILogger<HubListChangeNotifier> logger) : IListChangeNotifier
{
    public const string ListChanged = "listChanged";

    public async Task ListChangedAsync(Guid orgId, Guid listId, string kind, CancellationToken ct = default)
    {
        try
        {
            await hub.Clients.Group(ChatHub.OrgGroup(orgId)).SendAsync(
                ListChanged,
                new { listId, kind },
                ct);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "List change notification could not be sent for list {ListId}.", listId);
        }
    }
}
