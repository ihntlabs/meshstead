using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ReadMessagesEndpoint
{
    /// <summary>History as the caller may see it: audience = {caller}, through the single read path.</summary>
    [WolverineGet("/api/threads/{threadId}/messages")]
    public static async Task<IReadOnlyList<MessageView>?> Get(Guid threadId, ClaimsPrincipal user, IQuerySession session,
        IConversationReader reader, IOrgSnapshotSource snapshots, CancellationToken ct, int last = 100)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberThreadAsync(threadId, caller, ct) is null) return null;

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var records = await reader.ReadAsync(new ThreadId(threadId), new HashSet<PersonId> { new(caller.Id) }, org, last, ct);
        var names = await AuthorNames.LoadAsync(session, caller.OrgId, ct);
        return records.Select(r => new MessageView(r.Id, r.ThreadId, r.AuthorKind, r.AuthorId, names.For(r), r.Text, r.At, r.TurnId)).ToList();
    }
}
