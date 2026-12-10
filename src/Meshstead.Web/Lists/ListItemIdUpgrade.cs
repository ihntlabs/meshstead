using Marten;
using Marten.Schema;
using Meshstead.Tools;

namespace Meshstead.Web.Lists;

public sealed class ListItemIdUpgradeInitialData : IInitialData
{
    public Task Populate(IDocumentStore store, CancellationToken cancellation) =>
        ListStore.BackfillItemIdsAsync(store, cancellation);
}
