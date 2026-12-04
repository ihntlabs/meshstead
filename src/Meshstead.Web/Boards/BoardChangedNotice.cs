using Meshstead.Boards;
using Wolverine.Attributes;

namespace Meshstead.Web.Boards;

/// <summary>
/// Published via Wolverine's outbox when a Kanban board or card changes so org clients refresh after commit.
/// </summary>
[MessageIdentity("meshstead.board.changed.v1")]
public sealed record BoardChangedNotice(Guid OrgId, Guid BoardId, string Kind, Guid? CardId = null);

public static class BoardChangedNoticeHandler
{
    public static Task Handle(BoardChangedNotice notice, IBoardChangeNotifier notifier, CancellationToken ct) =>
        notifier.BoardChangedAsync(notice.OrgId, notice.BoardId, notice.Kind, notice.CardId, ct);
}
