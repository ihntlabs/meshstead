using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Memories;

/// <summary>
/// One thing remembered in a chat, for its line there: a note (<c>note</c>) or a learned fact (<c>learned</c>). <see cref="CanMark"/>:
/// the caller is its person and may flip <see cref="Basic"/> (<c>PUT /api/me/known/{id}/basic</c>). <see cref="Basic"/> is null for anything
/// else (a room's memory, someone else's, and everything under "Everyone here"): it is neither shared in someone's rooms nor private.
/// </summary>
public sealed record RememberedView(string Kind, Guid Id, string Agent, string Text, bool? Basic, DateTimeOffset At, bool CanMark);

public static class ListRememberedEndpoint
{
    public const int Max = 50;

    /// <summary>The member gate (<c>RoomAccess.MemberOfThreadAsync</c>): a private chat's lines are its person's alone; a closed chat has none.</summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// What was remembered in this chat that the caller may read, through the stores' usual admission: the newest <see cref="Max"/>,
    /// oldest first, as lines under the conversation. Nothing here that the Settings list would not show them.
    /// </summary>
    [NonTransactional]
    [WolverineGet("/api/threads/{threadId}/remembered")]
    public static async Task<IReadOnlyList<RememberedView>> Get([NotBody] ConversationThread thread, [NotBody] Person caller, MemoryStore notes,
        LearnedStore learned, IOrgSnapshotSource snapshots, CancellationToken ct)
    {
        var org = new OrgId(caller.OrgId);
        var person = new PersonId(caller.Id);
        // Basic memories are "Where it was said"'s alone: under "Everyone here" there is nothing to flip.
        var marks = !(await snapshots.GetAsync(org, ct)).MemoryReachEveryone;
        static RememberedView View(string kind, Guid id, string agent, string text, bool basic, DateTimeOffset at, bool markable) =>
            new(kind, id, agent, text, markable ? basic : null, at, markable);
        var views = (await notes.AddedInThreadAsync(org, person, thread.Id, Max, ct))
            .Select(m => View("note", m.Id, m.Agent, m.Text, m.Basic, m.At, marks && MemoryStore.IsMarkableBy(m, person)))
            .Concat((await learned.AddedInThreadAsync(org, person, thread.Id, Max, ct))
                .Select(m => View("learned", m.Id, m.Agent, m.Text, m.Basic, m.At, marks && LearnedStore.IsMarkableBy(m, person))));
        return [.. views.OrderByDescending(v => v.At).ThenByDescending(v => v.Id.ToString(), StringComparer.Ordinal).Take(Max).Reverse()];
    }
}
