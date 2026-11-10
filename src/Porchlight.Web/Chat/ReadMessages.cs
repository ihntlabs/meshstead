using System.Security.Claims;
using Marten;
using Porchlight.Circles;
using Porchlight.Rooms;
using Porchlight.Web.Auth;
using Wolverine.Http;

namespace Porchlight.Web.Chat;

public static class ReadMessagesEndpoint
{
    /// <summary>History as the caller may see it: audience = {caller}, through the single read path.</summary>
    [WolverineGet("/api/threads/{threadId}/messages")]
    public static async Task<IReadOnlyList<MessageView>?> Get(Guid threadId, ClaimsPrincipal user, IQuerySession session,
        IConversationReader reader, ICircleSnapshotSource snapshots, CancellationToken ct, int last = 100)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberThreadAsync(threadId, caller, ct) is null) return null;

        var circle = await snapshots.GetAsync(new CircleId(caller.CircleId), ct);
        var records = await reader.ReadAsync(new ThreadId(threadId), new HashSet<PersonId> { new(caller.Id) }, circle, last, ct);
        var names = await AuthorNames.LoadAsync(session, caller.CircleId, ct);
        return records.Select(r => new MessageView(r.Id, r.ThreadId, r.AuthorKind, r.AuthorId, names.For(r), r.Text, r.At, r.TurnId)).ToList();
    }
}
