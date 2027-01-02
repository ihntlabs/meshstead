using Marten;
using Meshstead.Knowledge;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Knowledge;

public static class ListThreadCitationsEndpoint
{
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller,
        IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    [WolverineGet("/api/threads/{threadId}/citations")]
    public static async Task<IReadOnlyList<TurnPartView>> Get(Guid threadId, [NotBody] ConversationThread thread, [NotBody] Person caller,
        IQuerySession session, IOrgSnapshotSource snapshots, CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var person = new PersonId(caller.Id);
        var eventTypeName = ((Marten.Events.EventGraph)session.DocumentStore.Options.Events).EventMappingFor(typeof(TurnPartAdded)).EventTypeName;
        var events = await session.Events.QueryAllRawEvents()
            .Where(e => e.StreamId == threadId && e.EventTypeName == eventTypeName)
            .OrderBy(e => e.Version)
            .ToListAsync(ct);
        var views = new List<TurnPartView>();
        foreach (var e in events)
        {
            if (e.Data is TurnPartAdded { Kind: TurnPartKinds.KnowledgeCitation, KindVersion: TurnPartKinds.KnowledgeCitationVersion } part
                && !thread.RetiredTurns.Contains(part.TurnId)
                && KnowledgeCitationPartData.TryParse(part.DataJson) is not null
                && VisibilityPolicy.CanSee(person, RecordVisibility.From(part.Scope), org))
            {
                views.Add(TurnPartView.From(threadId, part, e.Version));
            }
        }
        return views;
    }
}
