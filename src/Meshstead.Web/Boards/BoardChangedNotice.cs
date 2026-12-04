using Meshstead.Boards;
using Meshstead.Messages;

namespace Meshstead.Web.Boards;

public static class BoardChangedNoticeHandler
{
    public static Task Handle(BoardChangedNotice notice, IBoardChangeNotifier notifier, CancellationToken ct) =>
        notifier.BoardChangedAsync(notice.OrgId, notice.BoardId, notice.Kind, notice.CardId, ct);
}
