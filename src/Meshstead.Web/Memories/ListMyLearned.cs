using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Memories;

/// <summary>Where a learned memory came from: a private chat or a named shared room, linking back to its chat.</summary>
public sealed record LearnedFromView(string Kind, Guid RoomId, string RoomName, Guid ThreadId);

/// <summary>One learned fact agents may recall for the caller, newest first.</summary>
public sealed record LearnedMemoryView(Guid Id, string Text, string Agent, DateTimeOffset At, LearnedFromView From);

public static class ListMyLearnedEndpoint
{
    public static async Task<IReadOnlyList<LearnedMemoryView>> LoadAsync([NotBody] Person caller, LearnedStore learned,
        IQuerySession session, CancellationToken ct)
    {
        var items = await learned.ListForAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), ct);
        return await ViewsAsync(items, session, caller.Id, ct);
    }

    /// <summary>Each memory with where it came from, in the order given; one whose chat or room is gone shows only when it was kept.</summary>
    /// A chat <paramref name="viewer"/> is not in (memory reach "Everyone here") is not named or linked: the fact is theirs, where it was said is not.
    public static async Task<IReadOnlyList<LearnedMemoryView>> ViewsAsync(IReadOnlyList<LearnedMemory> items, IQuerySession session, Guid viewer, CancellationToken ct)
    {
        if (items.Count == 0) return [];

        var threadIds = items.Select(m => m.ThreadId).Distinct().ToArray();
        var threads = (await session.LoadManyAsync<ConversationThread>(ct, threadIds)).ToDictionary(t => t.Id);
        var roomIds = threads.Values.Select(t => t.RoomId).Distinct().ToArray();
        var rooms = roomIds.Length == 0
            ? new Dictionary<Guid, Room>()
            : (await session.LoadManyAsync<Room>(ct, roomIds)).ToDictionary(r => r.Id);

        var views = new List<LearnedMemoryView>(items.Count);
        foreach (var item in items)
        {
            if (!threads.TryGetValue(item.ThreadId, out var thread) || !rooms.TryGetValue(thread.RoomId, out var room))
            {
                // Kept from a deleted chat: no chat to link to.
                if (item.KnownTo is not null)
                    views.Add(new LearnedMemoryView(item.Id, item.Text, item.Agent, item.At, new LearnedFromView("deleted", Guid.Empty, "", Guid.Empty)));
                continue;
            }
            var from = !room.People.Contains(viewer) ? new LearnedFromView("elsewhere", Guid.Empty, "", Guid.Empty)
                : new LearnedFromView(room.Kind == RoomKind.Private ? "private" : "room", room.Id, room.Name, item.ThreadId);
            views.Add(new LearnedMemoryView(item.Id, item.Text, item.Agent, item.At, from));
        }
        return views;
    }

    /// <summary>What agents learned from chats the caller may read, newest first, with superseded rows hidden.</summary>
    [NonTransactional]
    [WolverineGet("/api/me/learned")]
    public static IReadOnlyList<LearnedMemoryView> Get([NotBody] IReadOnlyList<LearnedMemoryView> views) => views;
}
