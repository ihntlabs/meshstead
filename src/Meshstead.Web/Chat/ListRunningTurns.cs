using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

/// <summary>
/// One running turn as the people it speaks to see it: who is working, whether it is a listening turn, since when,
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

        // Open calls are kept in the order they were decided (by step, then position), so the latest is the last.
        var tool = r.OpenCalls.LastOrDefault(c => !c.AwaitingApproval)?.Tool;
        return new RunningTurnView(r.Id, r.Agent, listening, startedAt, r.Step, tool);
    }

    /// <summary>The lines for <paramref name="records"/> (in any order): those <see cref="For"/> says are running, oldest start first.</summary>
    public static IReadOnlyList<RunningTurnView> Running(IEnumerable<TurnRecord> records, TurnSettings settings, DateTimeOffset now) =>
        records.Select(r => For(r, settings, now)).OfType<RunningTurnView>().OrderBy(v => v.StartedAt).ToList();
}

public static class ListRunningTurnsEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue with
    /// the chat (open: a closed one is refused as gone) for someone in its room, otherwise a 404 problem with the fixed RFC body. It
    /// reads no turn. The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// The chat's running turns, oldest first, that speak to the caller: the turn holding the chat and the turns parked on a
    /// card, each read from its <see cref="TurnRecord"/> and judged by <see cref="RunningTurnView.For"/>. Never arguments (the
    /// cards carry those, for the people who may see a card), never words. A 404 problem (from <see cref="LoadAsync"/>) unless the
    /// caller is in the room. The chat is the gate's own read (plan 2026-11-16-idiom-cleanup-2, Task 1.2): it is not read again.
    /// <para>
    /// A turn is listed only to its audience (<see cref="SpeaksTo"/>), as its hub events are sent (<c>HubTurnNotifier</c>): someone
    /// added to the room while it runs is shown no bubble and no tool for it, and so is left with no bubble that its end, which
    /// they are not sent, would have to clear.
    /// </para>
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/turns/running")]
    public static async Task<IReadOnlyList<RunningTurnView>> Get([NotBody] ConversationThread thread, [NotBody] Person caller, IQuerySession session,
        TurnSettings settings, TimeProvider clock, CancellationToken ct)
    {
        var ids = (thread.ActiveTurn is { } active ? new[] { active } : []).Concat(thread.PendingApprovals.Values.Select(a => a.TurnId)).Distinct().ToList();
        if (ids.Count == 0) return [];
        var now = clock.GetUtcNow();
        var records = await session.LoadManyAsync<TurnRecord>(ct, ids);
        return RunningTurnView.Running(records.Where(r => SpeaksTo(r, caller.Id)), settings, now);
    }

    /// <summary>
    /// Whether the turn's audience holds <paramref name="person"/>, who the gate has already found in the room now: the audience
    /// pinned when it started (<see cref="TurnRecord.Audience"/>), read as <c>TurnContextBuilder.Build</c> reads it for the turn's
    /// prompt (the pinned people still in the room; nothing pinned, a turn from before pinning, is the room's people now).
    /// </summary>
    private static bool SpeaksTo(TurnRecord record, Guid person) => record.Audience is not { } pinned || pinned.Contains(person);
}
