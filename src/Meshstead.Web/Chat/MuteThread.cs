using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Chat;

public sealed record SetMuteRequest(NotificationLevel? Level = null, int? DurationMinutes = null);

public static class MuteThreadEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync"/>): continues for someone in the thread's room,
    /// otherwise returns 404.
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(
        Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    public static ProblemDetails Validate(SetMuteRequest? cmd)
    {
        if (cmd?.Level is null || !Enum.IsDefined(cmd.Level.Value))
            return Refusals.BadRequest("A valid notification level is required.");
        if (cmd.DurationMinutes is <= 0)
            return Refusals.BadRequest("Duration must be positive.");
        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Sets the caller's per-thread notification preference (All, MentionsOnly, or Muted with optional duration).
    /// </summary>
    [WolverinePut("/api/threads/{threadId}/mute"), EmptyResponse]
    public static Store<ThreadNotificationPref> Put(
        Guid threadId,
        SetMuteRequest cmd,
        [NotBody] ConversationThread thread,
        [NotBody] Room room,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var level = cmd.Level!.Value;
        DateTimeOffset? mutedUntil = level != NotificationLevel.All && cmd.DurationMinutes is { } mins
            ? clock.GetUtcNow().AddMinutes(mins)
            : null;

        return Storage.Store(new ThreadNotificationPref
        {
            Id = ThreadNotificationPref.IdFor(caller.Id, thread.Id),
            PersonId = caller.Id,
            ThreadId = thread.Id,
            RoomId = room.Id,
            Level = level,
            MutedUntil = mutedUntil,
        });
    }
}
