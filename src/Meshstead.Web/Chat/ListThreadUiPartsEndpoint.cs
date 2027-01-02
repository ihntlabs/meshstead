using Marten;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.UiCards;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

/// <summary>
/// Lists visible structured UI cards (<see cref="TurnPartKinds.UiCard"/> v1) and interactive MCP Apps
/// (<see cref="TurnPartKinds.McpApp"/> v1) for a thread, ordered by event stream version.
/// </summary>
public static class ListThreadUiPartsEndpoint
{
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(
        Guid threadId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    [WolverineGet("/api/threads/{threadId}/ui-parts")]
    public static async Task<IReadOnlyList<TurnPartView>> Get(
        Guid threadId,
        [NotBody] ConversationThread thread,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var person = new PersonId(caller.Id);
        var eventTypeName = ((Marten.Events.EventGraph)session.DocumentStore.Options.Events)
            .EventMappingFor(typeof(TurnPartAdded)).EventTypeName;
        var events = await session.Events.QueryAllRawEvents()
            .Where(e => e.StreamId == threadId && e.EventTypeName == eventTypeName)
            .OrderBy(e => e.Version)
            .ToListAsync(ct);

        var views = new List<TurnPartView>();
        foreach (var e in events)
        {
            if (e.Data is not TurnPartAdded part) continue;
            if (thread.RetiredTurns.Contains(part.TurnId)) continue;

            var recognized = part switch
            {
                { Kind: TurnPartKinds.UiCard, KindVersion: TurnPartKinds.UiCardVersion } =>
                    UiCardPartData.TryParse(part.DataJson) is not null,
                { Kind: TurnPartKinds.McpApp, KindVersion: TurnPartKinds.McpAppVersion } =>
                    McpAppPartData.TryParse(part.DataJson) is not null,
                _ => false,
            };

            if (recognized && VisibilityPolicy.CanSee(person, RecordVisibility.From(part.Scope), org))
            {
                views.Add(TurnPartView.From(threadId, part, e.Version));
            }
        }

        return views;
    }
}
