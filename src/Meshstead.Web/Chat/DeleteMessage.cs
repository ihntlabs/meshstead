using Marten;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class DeleteMessageEndpoint
{
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    public static ProblemDetails Validate([NotBody] Room room) =>
        room.Archived ? Refusals.Conflict(RoomAccess.ArchivedTitle) : WolverineContinue.NoProblems;

    [WolverineDelete("/api/threads/{threadId}/messages/{messageId}")]
    public static async Task<(IResult, OutgoingMessages)> Delete(Guid threadId, Guid messageId, [NotBody] Person caller,
        IDocumentSession session, ChatArtifactStore artifactStore, TimeProvider clock, CancellationToken ct)
    {
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        if (stream.Aggregate is not { Closed: false } thread) return (TypedResults.Problem(Refusals.NotFound()), []);

        var currentRoom = await session.LoadAsync<Room>(thread.RoomId, ct);
        if (currentRoom is null || currentRoom.Gone || currentRoom.OrgId != caller.OrgId || !currentRoom.People.Contains(caller.Id))
            return (TypedResults.Problem(Refusals.NotFound()), []);
        if (currentRoom.Archived)
            return (TypedResults.Problem(Refusals.Conflict(RoomAccess.ArchivedTitle)), []);

        var message = await session.LoadAsync<MessageRecord>(messageId, ct);
        if (message is null || message.ThreadId != threadId)
            return (TypedResults.Problem(Refusals.NotFound()), []);

        var isAuthor = message.AuthorKind == AuthorKind.Person && string.Equals(message.AuthorId, caller.Id.ToString(), StringComparison.OrdinalIgnoreCase);
        var isAdmin = caller.Role == OrgRole.Admin;
        if (!isAuthor && !isAdmin)
            return (TypedResults.Problem(Refusals.Forbidden()), []);

        var now = clock.GetUtcNow();
        if (message.AuthorKind == AuthorKind.Agent)
        {
            var reader = new MartenConversationReader(session);
            IReadOnlyList<AttemptRetirementTarget> targets;
            var turnIds = new HashSet<Guid>();

            if (message.InReplyTo is { } trigId)
            {
                targets = await reader.ReadAttemptGroupForRetirementAsync(new ThreadId(threadId), trigId, message.AuthorId, ct);
                var groupTurns = await session.Query<TurnRecord>()
                    .Where(t => t.ThreadId == threadId && t.TriggerMessageId == trigId && t.Agent == message.AuthorId)
                    .Select(t => t.Id)
                    .ToListAsync(ct);
                turnIds.UnionWith(groupTurns);
            }
            else
            {
                targets =
                [
                    new AttemptRetirementTarget(
                        message.Id,
                        message.TurnId,
                        message.AuthorId,
                        message.Scope,
                        message.SupersededAt is not null,
                        message.Attachments?.Select(a => a.AttachmentId).ToList()),
                ];
            }

            if (targets.All(t => t.MessageId != message.Id))
            {
                targets =
                [
                    .. targets,
                    new AttemptRetirementTarget(
                        message.Id,
                        message.TurnId,
                        message.AuthorId,
                        message.Scope,
                        message.SupersededAt is not null,
                        message.Attachments?.Select(a => a.AttachmentId).ToList()),
                ];
            }

            foreach (var target in targets)
            {
                if (target.TurnId is { } tid)
                    turnIds.Add(tid);
            }

            var targetMessageIds = targets.Select(t => t.MessageId).Distinct().ToArray();
            session.DeleteWhere<ChatAttachment>(a => a.ThreadId == threadId && a.MessageId != null && targetMessageIds.Contains(a.MessageId.Value));
            session.DeleteWhere<Meshstead.Delivery.Delivery>(d => d.ThreadId == threadId && d.MessageId != null && targetMessageIds.Contains(d.MessageId.Value));

            var retiredArtifacts = await artifactStore.ListForTurnsForRetirementAsync(threadId, turnIds, ct);
            foreach (var artifact in retiredArtifacts)
                session.Delete(artifact);

            if (turnIds.Count > 0)
            {
                var turnIdArray = turnIds.ToArray();
                session.DeleteWhere<TurnStepRecord>(s => s.ThreadId == threadId && turnIdArray.Contains(s.TurnId));
                foreach (var tid in turnIds)
                {
                    if (!thread.RetiredTurns.Contains(tid))
                    {
                        stream.AppendOne(new TurnSuperseded(
                            tid, threadId, currentRoom.Id, currentRoom.OrgId, caller.Id, now, SupersedeKind.EditResend));
                    }
                }
            }

            var allBlobIds = targets
                .SelectMany(t => t.AttachmentIds ?? [])
                .Concat(retiredArtifacts.Select(a => a.Id))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var outgoing = new OutgoingMessages();
            for (var i = 0; i < targets.Count; i++)
            {
                var target = targets[i];
                stream.AppendOne(new MessageDeleted(target.MessageId, threadId, currentRoom.Id, currentRoom.OrgId, caller.Id, now));
                outgoing.Add(new BroadcastMessageDeleted(
                    target.MessageId,
                    threadId,
                    currentRoom.Id,
                    currentRoom.OrgId,
                    target.Scope,
                    i == 0 && allBlobIds.Count > 0 ? allBlobIds : null));
                outgoing.Add(new RedactMessage(threadId, target.MessageId));
            }

            return (TypedResults.NoContent(), outgoing);
        }

        var attachmentIds = message.Attachments?.Select(a => a.AttachmentId).ToList();
        if (attachmentIds is { Count: > 0 })
            session.DeleteWhere<ChatAttachment>(a => a.ThreadId == threadId && a.MessageId == messageId);

        session.DeleteWhere<Meshstead.Delivery.Delivery>(d => d.ThreadId == threadId && d.MessageId == messageId);

        stream.AppendOne(new MessageDeleted(messageId, threadId, currentRoom.Id, currentRoom.OrgId, caller.Id, now));
        return (
            TypedResults.NoContent(),
            [
                new BroadcastMessageDeleted(messageId, threadId, currentRoom.Id, currentRoom.OrgId, message.Scope, attachmentIds),
                new RedactMessage(threadId, messageId),
            ]);
    }
}
