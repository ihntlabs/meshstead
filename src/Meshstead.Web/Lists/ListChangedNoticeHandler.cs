using Meshstead.Messages;
using Meshstead.Tools;

namespace Meshstead.Web.Lists;

public static class ListChangedNoticeHandler
{
    public static Task Handle(ListChangedNotice notice, IListChangeNotifier notifier, CancellationToken ct) =>
        notifier.ListChangedAsync(notice.OrgId, notice.ListId, notice.Kind, ct);
}
