using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record SetRecording(bool? OffRecord);

public static class SetRecordingEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue with
    /// the chat's own room for someone in it, otherwise a 404 problem with the fixed RFC body.
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>Refuses archived rooms with 409, and bodies that do not say whether recording is off with 400.</summary>
    public static ProblemDetails Validate(SetRecording? cmd, [NotBody] Room room) =>
        room.Archived ? Refusals.Conflict(RoomAccess.ArchivedTitle)
        : cmd?.OffRecord is null ? Refusals.BadRequest("Say whether recording is off.")
        : WolverineContinue.NoProblems;

    /// <summary>
    /// Sets whether messages posted in this chat are off the record. Appends <see cref="RecordingChanged"/> only on a change
    /// and notifies room members (<see cref="LifecycleNotice.ThreadChanged"/>). 204; 404 if closed or membership lost under the lock.
    /// </summary>
    // Idiom deviation: FetchForExclusiveWriting runs inside Post rather than via [WriteAggregate] so LoadAsync's
    // MemberOfThreadAsync gate rejects unauthorized callers before acquiring the stream lock; closed-under-lock
    // returns ProblemDetails matching LoadAsync while success returns 204.
    [WolverinePost("/api/threads/{threadId}/record")]
    public static async Task<(IResult, OutgoingMessages)> Post(Guid threadId, SetRecording cmd, [NotBody] Person caller,
        IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var offRecord = cmd.OffRecord!.Value;
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        if (stream.Aggregate is not { Closed: false } thread) return (TypedResults.Problem(Refusals.NotFound()), []);

        // Re-check membership and archived state under the stream lock so a caller removed mid-request cannot toggle recording.
        var currentRoom = await session.LoadAsync<Room>(thread.RoomId, ct);
        if (currentRoom is null || currentRoom.Gone || currentRoom.OrgId != caller.OrgId || !currentRoom.People.Contains(caller.Id))
            return (TypedResults.Problem(Refusals.NotFound()), []);
        if (currentRoom.Archived)
            return (TypedResults.Problem(Refusals.Conflict(RoomAccess.ArchivedTitle)), []);
        if (thread.OffRecord == offRecord) return (TypedResults.NoContent(), []);

        stream.AppendOne(new RecordingChanged(offRecord, caller.Id, clock.GetUtcNow()));
        return (TypedResults.NoContent(), [LifecycleNotice.ThreadChanged(currentRoom, threadId)]);
    }
}
