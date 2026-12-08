using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record RenameThread(string? Title);

public static class RenameThreadEndpoint
{
    public const string TitleProblem = "A thread title is required (up to 200 characters).";
    public const string MainThreadTitle = "Rename the room to change its main channel name.";

    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue with
    /// the chat's own room for someone in it, otherwise a 404 problem with the fixed RFC body.
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// Refuses archived rooms and shared-room main threads with 409, and blank or over-<see cref="Messages.MaxTitleLength"/>
    /// titles with 400.
    /// </summary>
    public static ProblemDetails Validate(RenameThread? cmd, [NotBody] ConversationThread thread, [NotBody] Room room)
    {
        if (room.Archived) return Refusals.Conflict(RoomAccess.ArchivedTitle);
        if (room.MainThreadId == thread.Id) return Refusals.Conflict(MainThreadTitle);
        var title = cmd?.Title?.Trim();
        if (string.IsNullOrEmpty(title) || title.Length > Messages.MaxTitleLength) return Refusals.BadRequest(TitleProblem);
        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Renames a thread to the trimmed title. Appends <see cref="ThreadRenamed"/> only on a change
    /// and notifies room members (<see cref="LifecycleNotice.ThreadChanged"/>). 204; 404 if closed or membership lost under the lock.
    /// </summary>
    [WolverinePut("/api/threads/{threadId}/title")]
    public static async Task<(IResult, OutgoingMessages)> Put(Guid threadId, RenameThread cmd, [NotBody] Person caller,
        IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var title = cmd.Title!.Trim();
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        if (stream.Aggregate is not { Closed: false } thread) return (TypedResults.Problem(Refusals.NotFound()), []);

        var currentRoom = await session.LoadAsync<Room>(thread.RoomId, ct);
        if (currentRoom is null || currentRoom.Gone || currentRoom.OrgId != caller.OrgId || !currentRoom.People.Contains(caller.Id))
            return (TypedResults.Problem(Refusals.NotFound()), []);
        if (currentRoom.Archived)
            return (TypedResults.Problem(Refusals.Conflict(RoomAccess.ArchivedTitle)), []);
        if (currentRoom.MainThreadId == threadId)
            return (TypedResults.Problem(Refusals.Conflict(MainThreadTitle)), []);
        if (string.Equals(thread.Title, title, StringComparison.Ordinal))
            return (TypedResults.NoContent(), []);

        stream.AppendOne(new ThreadRenamed(title, caller.Id, clock.GetUtcNow()));
        return (TypedResults.NoContent(), [LifecycleNotice.ThreadChanged(currentRoom, threadId)]);
    }
}
