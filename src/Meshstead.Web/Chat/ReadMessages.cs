using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ReadMessagesEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue for
    /// someone in the chat's room, otherwise a 404 problem with the fixed RFC body. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// History as the caller may see it: audience = {caller}, through the single read path. A 404 problem (from
    /// <see cref="LoadAsync"/>) unless the caller is in the chat's room now.
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/messages")]
    public static async Task<IReadOnlyList<MessageView>> Get(Guid threadId, [NotBody] Person caller, IQuerySession session,
        IConversationReader reader, IOrgSnapshotSource snapshots, CancellationToken ct, int last = 100, long? beforeVersion = null)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var records = await reader.ReadAsync(new ThreadId(threadId), new HashSet<PersonId> { new(caller.Id) }, org, last, ct, beforeVersion);
        var names = await AuthorNames.LoadAsync(session, caller.OrgId, ct);
        return records.Select(r => new MessageView(r.Id, r.ThreadId, r.AuthorKind, r.AuthorId, names.For(r), r.Text, r.At, r.TurnId,
            MessageJob.Of(r), r.Fallback, MessageAttachmentView.ListOf(r), r.InReplyTo, r.AgentHop, r.EditedAt,
            MessageReactionGroupView.ListOf(r, names), Version: r.Version, RoutingNote: r.RoutingNote)).ToList();
    }
}
