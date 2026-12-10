using Marten;
using Meshstead.Orgs;
using Meshstead.Tools;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Lists;

public static class GetListEndpoint
{
    public static async Task<(ProblemDetails, SharedListDetailView?)> LoadAsync(
        Guid listId,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var list = await ListStore.LoadForViewerAsync(session, listId, caller.OrgId, new PersonId(caller.Id), org, ct);
        if (list is null) return (Refusals.NotFound(), null);

        var detail = await ListViewSupport.ToDetailAsync(list, session, ct);
        return (WolverineContinue.NoProblems, detail);
    }

    [WolverineGet("/api/lists/{listId:guid}")]
    public static SharedListDetailView Get([NotBody] SharedListDetailView detail) => detail;
}
