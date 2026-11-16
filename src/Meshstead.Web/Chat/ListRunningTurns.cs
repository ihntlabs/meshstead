using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

/// <summary>
/// One running turn as every current member of the room sees it: who is working, whether it is a listening turn, since when,
/// at which step, and on which tool. Nothing else: no arguments, no words, no audience, no result. <see cref="Tool"/> is the
/// latest open call that is not waiting for approval (by step, then position), or null (a parked turn has none).
/// </summary>
public sealed record RunningTurnView(Guid TurnId, string Agent, bool Listening, DateTimeOffset StartedAt, int Step, string? Tool)
{
    /// <summary>
    /// The line for <paramref name="r"/>, or null when it is not running. Running is a parked turn (its card's expiry ends it), or
    /// a started turn whose lease has not run out (<see cref="TurnLease.End"/>), so a turn the watchdog has not yet closed is not
    /// listed forever. Not running either: a turn with no start time, and a listening turn before its first call (an engaged
    /// agent deciding whether to speak shows nothing, as it never showed a bubble).
    /// </summary>
    public static RunningTurnView? For(TurnRecord r, TurnSettings settings, DateTimeOffset now)
    {
        if (r.StartedAt is not { } startedAt) return null;
        var running = r.Status == TurnStatus.AwaitingApproval
            || (r.Status == TurnStatus.Started && TurnLease.End(r, settings) is { } end && end > now);
        if (!running) return null;
        var listening = r.Mode == TurnMode.Optional;
        if (listening && r.CallIds.Count == 0) return null;

        var tool = r.OpenCalls
            .Select((call, position) => (call, position))
            .Where(c => !c.call.AwaitingApproval)
            .OrderBy(c => c.call.Step).ThenBy(c => c.position)
            .Select(c => c.call.Tool)
            .LastOrDefault();
        return new RunningTurnView(r.Id, r.Agent, listening, startedAt, r.Step, tool);
    }

    /// <summary>The lines for <paramref name="records"/> (in any order): those <see cref="For"/> says are running, oldest start first.</summary>
    public static IReadOnlyList<RunningTurnView> Running(IEnumerable<TurnRecord> records, TurnSettings settings, DateTimeOffset now) =>
        records.Select(r => For(r, settings, now)).OfType<RunningTurnView>().OrderBy(v => v.StartedAt).ToList();
}

public static class ListRunningTurnsEndpoint
{
    /// <summary>The member gate (<see cref="RoomAccess.MemberOfThreadAsync"/>): a continue for someone in the chat's room, otherwise an empty 404. It reads no turn.</summary>
    public static Task<(IResult, Room?, Person)> LoadAsync(Guid threadId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, user, ct);

    /// <summary>
    /// The chat's running turns, oldest first, for anyone in its room now: the turn holding the chat and the turns parked on a
    /// card, each read from its <see cref="TurnRecord"/> and judged by <see cref="RunningTurnView.For"/>. Never arguments (the
    /// cards carry those, for the people who may see a card), never words. 404 unless the caller is in the room.
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/turns/running")]
    public static async Task<IReadOnlyList<RunningTurnView>?> Get(Guid threadId, IQuerySession session, TurnSettings settings,
        TimeProvider clock, CancellationToken ct)
    {
        // The gate decided on the chat a moment ago; one that was closed since answers as one that is gone.
        if (await session.LoadAsync<ConversationThread>(threadId, ct) is not { Closed: false } thread) return null;

        var ids = (thread.ActiveTurn is { } active ? new[] { active } : []).Concat(thread.PendingApprovals.Values.Select(a => a.TurnId)).Distinct().ToList();
        if (ids.Count == 0) return [];
        var now = clock.GetUtcNow();
        return RunningTurnView.Running(await session.LoadManyAsync<TurnRecord>(ct, ids), settings, now);
    }
}
