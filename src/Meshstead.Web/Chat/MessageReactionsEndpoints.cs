using JasperFx.Events;
using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record AddMessageReaction(string? Emoji);

public sealed record MessageReactionsResult(Guid MessageId, Guid ThreadId, IReadOnlyList<MessageReactionGroupView> Reactions);

internal static class MessageReactionEndpointHelpers
{
    public const string InvalidEmojiTitle = "Invalid emoji reaction.";
    public const string TooManyReactionsTitle = "Too many distinct reactions on this message.";

    public static async Task<(ProblemDetails? Error, IEventStream<ConversationThread>? Stream, Room? Room, MessageRecord? Message, AuthorNames? Names)>
        LoadForMutationAsync(Guid threadId, Guid messageId, Person caller, IDocumentSession session, IOrgSnapshotSource snapshots, CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var names = await AuthorNames.LoadAsync(session, caller.OrgId, ct);

        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        if (stream.Aggregate is not { Closed: false } thread)
            return (Refusals.NotFound(), null, null, null, null);

        var batch = session.CreateBatchQuery();
        var roomRead = batch.Load<Room>(thread.RoomId);
        var messageRead = batch.Load<MessageRecord>(messageId);
        var callerRead = batch.Load<Person>(caller.Id);
        await batch.Execute(ct);

        var currentCaller = await callerRead;
        if (currentCaller is not { DisabledAt: null } || !Enum.IsDefined(currentCaller.Role) || currentCaller.OrgId != caller.OrgId)
            return (Refusals.NotFound(), null, null, null, null);

        var currentRoom = await roomRead;
        if (currentRoom is null || currentRoom.Gone || currentRoom.DeletingAt is not null || currentRoom.OrgId != caller.OrgId || !currentRoom.People.Contains(caller.Id))
            return (Refusals.NotFound(), null, null, null, null);
        if (currentRoom.Archived)
            return (Refusals.Conflict(RoomAccess.ArchivedTitle), null, null, null, null);

        var message = await messageRead;
        if (message is null || message.ThreadId != threadId)
            return (Refusals.NotFound(), null, null, null, null);

        var visibility = message.ToVisibility();
        if (!VisibilityPolicy.CanSee(new PersonId(caller.Id), visibility, org))
            return (Refusals.NotFound(), null, null, null, null);

        if (visibility.Scope.Kind == ScopeKind.Room
            && Guid.TryParse(visibility.Scope.Id, out var scopedRoomId)
            && scopedRoomId != currentRoom.Id)
        {
            var scopedRoom = await session.LoadAsync<Room>(scopedRoomId, ct);
            if (scopedRoom is null || scopedRoom.Gone || scopedRoom.DeletingAt is not null || scopedRoom.OrgId != caller.OrgId || !scopedRoom.People.Contains(caller.Id))
                return (Refusals.NotFound(), null, null, null, null);
        }

        return (null, stream, currentRoom, message, names);
    }

    public static bool MatchesPerson(MessageReaction r, string emoji, string personId) =>
        string.Equals(r.Emoji, emoji, StringComparison.Ordinal)
        && r.ReactorKind == AuthorKind.Person
        && string.Equals(r.ReactorId, personId, StringComparison.OrdinalIgnoreCase);
}

public static class AddMessageReactionEndpoint
{
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    public static ProblemDetails Validate(AddMessageReaction? cmd, [NotBody] ConversationThread thread, [NotBody] Room room)
    {
        if (room.Archived) return Refusals.Conflict(RoomAccess.ArchivedTitle);
        if (!EmojiReactions.TryNormalize(cmd?.Emoji, out _)) return Refusals.BadRequest(MessageReactionEndpointHelpers.InvalidEmojiTitle);
        return WolverineContinue.NoProblems;
    }

    [WolverinePut("/api/threads/{threadId}/messages/{messageId}/reactions")]
    public static async Task<(IResult, OutgoingMessages)> Put(
        Guid threadId,
        Guid messageId,
        AddMessageReaction cmd,
        [NotBody] Person caller,
        IDocumentSession session,
        IOrgSnapshotSource snapshots,
        TimeProvider clock,
        CancellationToken ct)
    {
        EmojiReactions.TryNormalize(cmd.Emoji, out var emoji);

        var (error, stream, currentRoom, message, names) = await MessageReactionEndpointHelpers.LoadForMutationAsync(
            threadId, messageId, caller, session, snapshots, ct);
        if (error is not null) return (TypedResults.Problem(error), []);

        var reactorId = caller.Id.ToString();
        var existing = message!.Reactions ?? [];

        if (existing.Any(r => MessageReactionEndpointHelpers.MatchesPerson(r, emoji, reactorId)))
        {
            return (TypedResults.Ok(new MessageReactionsResult(messageId, threadId, MessageReactionGroupView.ListOf(existing, names!) ?? [])), []);
        }

        var distinctEmojis = existing.Select(r => r.Emoji).Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        if (!distinctEmojis.Contains(emoji) && distinctEmojis.Count >= EmojiReactions.MaxDistinctPerMessage)
            return (TypedResults.Problem(Refusals.Conflict(MessageReactionEndpointHelpers.TooManyReactionsTitle)), []);

        var now = clock.GetUtcNow();
        stream!.AppendOne(new MessageReactionAdded(messageId, threadId, currentRoom!.Id, currentRoom.OrgId, emoji, AuthorKind.Person, reactorId, now));

        List<MessageReaction> updated = [.. existing, new MessageReaction(emoji, AuthorKind.Person, reactorId, now)];
        return (TypedResults.Ok(new MessageReactionsResult(messageId, threadId, MessageReactionGroupView.ListOf(updated, names!) ?? [])), [new BroadcastMessageReactionsChanged(messageId, threadId)]);
    }
}

public static class RemoveMessageReactionEndpoint
{
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    public static ProblemDetails Validate(string? emoji, [NotBody] ConversationThread thread, [NotBody] Room room)
    {
        if (room.Archived) return Refusals.Conflict(RoomAccess.ArchivedTitle);
        if (!EmojiReactions.TryNormalize(emoji, out _)) return Refusals.BadRequest(MessageReactionEndpointHelpers.InvalidEmojiTitle);
        return WolverineContinue.NoProblems;
    }

    [WolverineDelete("/api/threads/{threadId}/messages/{messageId}/reactions")]
    public static async Task<(IResult, OutgoingMessages)> Delete(
        Guid threadId,
        Guid messageId,
        string? emoji,
        [NotBody] Person caller,
        IDocumentSession session,
        IOrgSnapshotSource snapshots,
        TimeProvider clock,
        CancellationToken ct)
    {
        EmojiReactions.TryNormalize(emoji, out var normalized);

        var (error, stream, currentRoom, message, names) = await MessageReactionEndpointHelpers.LoadForMutationAsync(
            threadId, messageId, caller, session, snapshots, ct);
        if (error is not null) return (TypedResults.Problem(error), []);

        var reactorId = caller.Id.ToString();
        var existing = message!.Reactions ?? [];

        if (!existing.Any(r => MessageReactionEndpointHelpers.MatchesPerson(r, normalized, reactorId)))
        {
            return (TypedResults.Ok(new MessageReactionsResult(messageId, threadId, MessageReactionGroupView.ListOf(existing, names!) ?? [])), []);
        }

        var now = clock.GetUtcNow();
        stream!.AppendOne(new MessageReactionRemoved(messageId, threadId, currentRoom!.Id, currentRoom.OrgId, normalized, AuthorKind.Person, reactorId, now));

        var updated = existing.Where(r => !MessageReactionEndpointHelpers.MatchesPerson(r, normalized, reactorId)).ToList();
        return (TypedResults.Ok(new MessageReactionsResult(messageId, threadId, MessageReactionGroupView.ListOf(updated, names!) ?? [])), [new BroadcastMessageReactionsChanged(messageId, threadId)]);
    }
}
