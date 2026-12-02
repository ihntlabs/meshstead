using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Memories;

/// <summary>One thing remembered in a chat, for its line there: a note (<c>note</c>) or a learned fact (<c>learned</c>).</summary>
public sealed record RememberedView(string Kind, Guid Id, string Agent, string Text, DateTimeOffset At);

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
        LearnedStore learned, CancellationToken ct)
    {
        var org = new OrgId(caller.OrgId);
        var person = new PersonId(caller.Id);
        var views = (await notes.AddedInThreadAsync(org, person, thread.Id, Max, ct))
            .Select(m => new RememberedView("note", m.Id, m.Agent, m.Text, m.At))
            .Concat((await learned.AddedInThreadAsync(org, person, thread.Id, Max, ct))
                .Select(m => new RememberedView("learned", m.Id, m.Agent, m.Text, m.At)));
        return [.. views.OrderByDescending(v => v.At).ThenByDescending(v => v.Id.ToString(), StringComparer.Ordinal).Take(Max).Reverse()];
    }
}
