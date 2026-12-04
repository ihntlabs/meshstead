using Meshstead.Boards;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.SignalR;

namespace Meshstead.Web.Boards;

/// <summary>
/// Broadcasts org-scoped Kanban board/card change events to SignalR org groups.
/// Carries only ids and event kind; clients refetch via visibility-gated board endpoints.
/// </summary>
public sealed class HubBoardChangeNotifier(
    IHubContext<ChatHub> hub,
    ILogger<HubBoardChangeNotifier> logger) : IBoardChangeNotifier
{
    public const string BoardChanged = "boardChanged";

    public async Task BoardChangedAsync(Guid orgId, Guid boardId, string kind, Guid? cardId = null, CancellationToken ct = default)
    {
        try
        {
            await hub.Clients.Group(ChatHub.OrgGroup(orgId)).SendAsync(
                BoardChanged,
                new { boardId, cardId, kind },
                ct);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Board change notification could not be sent for board {BoardId}.", boardId);
        }
    }
}
