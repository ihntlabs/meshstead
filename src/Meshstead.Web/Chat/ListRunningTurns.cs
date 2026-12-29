using System.Text.Json.Serialization;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

/// <summary>A mid-turn steering note attached to a running turn.</summary>
public sealed record SteeringNoteView(Guid By, string ByName, string Text, DateTimeOffset At);

/// <summary>
/// One running turn as the people it speaks to see it: who is working, whether it is a listening turn, since when,
/// at which step, and on which tool. Nothing else: no arguments, no words, no audience, no result. <see cref="Tool"/> is the
/// latest open call that is not waiting for approval (by step, then position), or null (a parked turn has none).
/// </summary>
public sealed record RunningTurnView(
    Guid TurnId,
    string Agent,
    bool Listening,
    DateTimeOffset StartedAt,
    int Step,
    string? Tool,
    IReadOnlyList<SteeringNoteView>? Steering = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<ChecklistItem>? Checklist = null)
{
    /// <summary>
    /// The line for <paramref name="r"/>, or null when it is not running. Running is a parked turn (its card's expiry ends it), or
    /// a started turn whose lease has not run out (<see cref="TurnLease.End"/>), so a turn the watchdog has not yet closed is not
    /// listed forever. Not running either: a turn with no start time, and a listening turn before its first call (an engaged
    /// agent deciding whether to speak shows nothing, as it never showed a bubble).
    /// </summary>
    public static RunningTurnView? For(
        TurnRecord r,
        TurnSettings settings,
        DateTimeOffset now,
        IReadOnlyDictionary<Guid, string>? personNames = null,
        IReadOnlyDictionary<string, ActiveChecklist>? activeChecklists = null,
        TurnLeaseRecord? lease = null)
    {
        if (r.StartedAt is not { } startedAt) return null;
        var running = r.Status == TurnStatus.AwaitingApproval
            || (r.Status == TurnStatus.Started && TurnLease.End(r, settings, lease) is { } end && end > now);
        if (!running) return null;
        var listening = r.Mode == TurnMode.Optional;
        if (listening && r.CallIds.Count == 0) return null;

        // Open calls are kept in the order they were decided (by step, then position), so the latest is the last.
        var tool = r.OpenCalls.LastOrDefault(c => !c.AwaitingApproval)?.Tool;
        IReadOnlyList<SteeringNoteView>? steering = r.SteeringNotes.Count > 0
            ? r.SteeringNotes.Select(n => new SteeringNoteView(
                n.By,
                personNames is not null && personNames.TryGetValue(n.By, out var name) ? name : "Someone",
                n.Text,
                n.At)).ToList()
            : null;
        IReadOnlyList<ChecklistItem>? checklist = r.ChecklistTouched
            ? (r.Checklist.Count > 0 ? r.Checklist : null)
            : (activeChecklists is not null
                && activeChecklists.TryGetValue(r.Agent, out var inherited)
                && inherited.Tasks.Count > 0
                && inherited.UsableFor(r.Audience)
                ? inherited.Tasks
                : null);
        return new RunningTurnView(r.Id, r.Agent, listening, startedAt, r.Step, tool, steering, checklist);
    }

    /// <summary>The lines for <paramref name="records"/> (in any order): those <see cref="For"/> says are running, oldest start first.</summary>
    public static IReadOnlyList<RunningTurnView> Running(
        IEnumerable<TurnRecord> records,
        TurnSettings settings,
        DateTimeOffset now,
        IReadOnlyDictionary<Guid, string>? personNames = null,
        IReadOnlyDictionary<string, ActiveChecklist>? activeChecklists = null,
        IReadOnlyDictionary<Guid, TurnLeaseRecord>? leases = null) =>
        records.Select(r => For(r, settings, now, personNames, activeChecklists, leases is not null && leases.TryGetValue(r.Id, out var lease) ? lease : null))
            .OfType<RunningTurnView>()
            .OrderBy(v => v.StartedAt)
            .ToList();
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
    /// caller is in the room. The chat is the gate's own read: it is not read again.
    /// <para>
    /// A turn is listed only to its audience (<see cref="TurnContextBuilder.Pins"/>), as its hub events are sent (<c>HubTurnNotifier</c>): someone
    /// added to the room while it runs is shown no bubble and no tool for it, and so is left with no bubble that its end, which
    /// they are not sent, would have to clear.
    /// </para>
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/turns/running")]
    public static async Task<IReadOnlyList<RunningTurnView>> Get([NotBody] ConversationThread thread, [NotBody] Person caller, IQuerySession session,
        TurnSettings settings, TimeProvider clock, CancellationToken ct)
    {
        var ids = (thread.ActiveTurn is { } active ? new[] { active } : []).Concat(thread.PendingApprovals.Values.Select(a => a.TurnId)).Distinct().ToArray();
        if (ids.Length == 0) return [];
        var now = clock.GetUtcNow();
        var batch = session.CreateBatchQuery();
        var recordsRead = batch.LoadMany<TurnRecord>().ById<Guid>(ids);
        var leasesRead = batch.LoadMany<TurnLeaseRecord>().ById<Guid>(ids);
        await batch.Execute(ct);
        var records = await recordsRead;
        var leases = (await leasesRead).ToDictionary(l => l.Id);
        // The gate has found the caller in the room now; the turn's pin is read by the rule its prompt is built with.
        var visible = records.Where(r => TurnContextBuilder.Pins(r.Audience, caller.Id)).ToList();
        var steerers = visible.SelectMany(r => r.SteeringNotes).Select(n => n.By).Distinct().ToList();
        IReadOnlyDictionary<Guid, string>? personNames = null;
        if (steerers.Count > 0)
        {
            var people = await session.LoadManyAsync<Person>(ct, steerers);
            personNames = people.ToDictionary(p => p.Id, p => p.DisplayName);
        }
        return RunningTurnView.Running(visible, settings, now, personNames, thread.ActiveChecklists, leases);
    }
}
