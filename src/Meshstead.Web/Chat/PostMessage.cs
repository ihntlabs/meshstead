using Marten;
using Meshstead.Addressing;
using Meshstead.Agents;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record PostMessage(string? Text, IReadOnlyList<string>? AttachmentIds = null, ReasoningEffort? ReasoningEffort = null);
public sealed record MessageAccepted(Guid MessageId);

public static class PostMessageEndpoint
{
    public const string TextTitle = "A message is 1 to 64,000 characters.";

    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue with
    /// the chat's own room for someone in it, otherwise a 404 problem with the fixed RFC body. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>). The chat it hands on is not taken: the post reads it again under the chat's lock.
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// After the gate, in this order: 409 for an archived room (restore it first); 400 for text that is empty (without attachments) or over
    /// <see cref="Messages.MaxLength"/>, or invalid/excess attachment ids. (A post that passed this just before the archive is harmless: no turn it queues will start.)
    /// </summary>
    public static ProblemDetails Validate(PostMessage cmd, [NotBody] Room room, ArtifactSettings artifacts)
    {
        if (room.Archived) return Refusals.Conflict(RoomAccess.ArchivedTitle);
        var hasText = !string.IsNullOrEmpty(cmd.Text);
        var hasAttachments = cmd.AttachmentIds is { Count: > 0 };
        if (!hasText && !hasAttachments) return Refusals.BadRequest(TextTitle);
        if (cmd.Text is { Length: > Messages.MaxLength }) return Refusals.BadRequest(TextTitle);
        if (cmd.AttachmentIds is { } ids)
        {
            if (ids.Count > artifacts.MaxAttachmentsPerMessage)
                return Refusals.BadRequest($"A message may carry at most {artifacts.MaxAttachmentsPerMessage} attachments.");
            if (ids.Any(id => !ArtifactIds.IsValid(id)))
                return Refusals.BadRequest("Invalid attachment id.");
            if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
                return Refusals.BadRequest("Duplicate attachment ids are not allowed.");
        }
        if (cmd.ReasoningEffort is { } effort && !Enum.IsDefined(effort))
            return Refusals.BadRequest("ReasoningEffort must be Low, Medium, or High.");
        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Posts as the authenticated caller. There is no way to name another author. Who answers is
    /// decided here (<see cref="Meshstead.Addressing.Addressing"/>): each planned turn is recorded and cascaded as a
    /// <see cref="RunTurn"/> through the outbox; optional ones wait out the debounce. It takes the session because it locks the
    /// chat's stream (the gate has already decided), and answers a 404 problem if the chat was closed (deleted) while it waited for
    /// the lock. 202 with <see cref="MessageAccepted"/> and the chat's messages as its <c>Location</c>.
    /// </summary>
    [WolverinePost("/api/threads/{threadId}/messages")]
    public static async Task<(IResult, OutgoingMessages)> Post(Guid threadId, PostMessage cmd, [NotBody] Room room, [NotBody] Person caller,
        IDocumentSession session, IOrgSnapshotSource snapshots, TimeProvider clock, EngagementSettings engagement, CancellationToken ct)
    {
        // Several writers share a thread stream (people posting, the turn runner); the exclusive
        // fetch locks it, so appends serialize and the engagement read here is the current one. Locked here, after the gate, not by
        // [WriteAggregate(LoadStyle = Exclusive)]: that loads the stream before Load has decided, so a caller who may not post would take the chat's lock.
        var result = await ThreadPosting.PostWithAttachmentsAsync(
            session, room, threadId, caller, cmd.Text ?? "", cmd.AttachmentIds, snapshots, clock, engagement, ct, cmd.ReasoningEffort);
        return result.Status switch
        {
            ThreadPostStatus.ThreadNotFound => (TypedResults.Problem(Refusals.NotFound()), []),
            ThreadPostStatus.InvalidAttachments => (TypedResults.Problem(Refusals.BadRequest("One or more attachments are invalid or unavailable.")), []),
            _ => (TypedResults.Accepted($"/api/threads/{threadId}/messages", new MessageAccepted(result.MessageId!.Value)), result.Cascade),
        };
    }
}
