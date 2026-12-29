using JasperFx.Events;
using Marten;
using Meshstead.Artifacts;
using Microsoft.Extensions.Logging;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using Wolverine;

namespace Meshstead.Turns;

/// <summary>
/// Stores a tool call's result on its thread. Runs only while the call is open and not waiting on a person, on a
/// turn that is running or parked (a parked turn's granted call runs while it waits): a late or repeated reply, or
/// one for a turn that has ended, writes nothing. What the turn does next is decided in the same write.
/// The parts the result carries (<see cref="ToolExecuted.Parts"/>) are appended straight after its completion, in that
/// same write, so a part never exists without the result it belongs to.
/// </summary>
public static class ToolExecutedHandler
{
    /// <summary>The longest summary a part keeps, in characters.</summary>
    public const int MaxSummaryChars = 500;

    public static async Task Handle(ToolExecuted msg, IDocumentStore store, TurnWriter writer, ITurnNotifier notifier,
        TimeProvider clock, ILogger<ToolExecuted> logger, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var completed = new ToolCallCompleted(msg.TurnId, msg.Step, msg.CallId, msg.Outcome, msg.Content, msg.Scope,
            msg.Truncated, now,
            Images: msg.Outcome == ToolOutcome.Succeeded && msg.Images is { Count: > 0 } ? msg.Images : null,
            ContentId: msg.ContentId,
            ContentLength: msg.ContentLength,
            CutAtChars: msg.CutAtChars);
        await ToolReplies.CompleteAsync(msg.ThreadId, msg.TurnId, msg.Step, msg.CallId, _ => completed, store, writer, notifier, clock, logger, ct,
            PartsOf(msg, now));
    }

    /// <summary>
    /// The parts of <paramref name="msg"/> as events, in order: each for exactly the result's final visibility (never wider
    /// than its result), one with no id or the id of one before
    /// it skipped, and each summary cut to <see cref="MaxSummaryChars"/>. Only a result that succeeded shows anything: the tools
    /// module sends none otherwise, and parts on any other outcome are dropped here too.
    /// </summary>
    internal static List<TurnPartAdded> PartsOf(ToolExecuted msg, DateTimeOffset now)
    {
        var parts = new List<TurnPartAdded>();
        if (msg.Outcome != ToolOutcome.Succeeded) return parts;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in msg.Parts ?? [])
        {
            // A part with no id names nothing; a repeated id is the same part.
            if (p is not { PartId: { Length: > 0 } id } || !seen.Add(id)) continue;
            var summary = p.Summary ?? "";
            if (summary.Length > MaxSummaryChars) summary = summary[..TextCuts.End(summary, MaxSummaryChars)];
            parts.Add(new TurnPartAdded(msg.TurnId, msg.Step, id, p.Kind, p.KindVersion, msg.CallId, summary, p.DataJson,
                msg.Scope, now));
        }

        return parts;
    }
}

/// <summary>A part appended with a call's completion, and the stream version it was given.</summary>
public sealed record AppendedPart(TurnPartAdded Part, long Version);

/// <summary>The one way a tool call's end is written, whatever reply brought it, and the one way a turn moves on after it.</summary>
internal static class ToolReplies
{
    /// <summary>
    /// Appends the call's completion under the thread lock, when the call is still open (and not waiting for an
    /// approval) at the step it was asked in, on a turn that is running or parked, and then <paramref name="parts"/>,
    /// straight after it in the same write (only ever there: a part appended to a turn with no record would start one).
    /// What happens next is decided from the state after this write: the same status, and the open calls without this
    /// one. Returns the parts appended, each with its stream version; null, having written nothing, when the guard fails.
    /// </summary>
    public static async Task<IReadOnlyList<AppendedPart>?> CompleteAsync(Guid threadId, Guid turnId, int step, string callId,
        Func<ConversationThread, ToolCallCompleted> completion, IDocumentStore store, TurnWriter writer, ITurnNotifier notifier,
        TimeProvider clock, ILogger logger, CancellationToken ct, IReadOnlyList<TurnPartAdded>? parts = null)
    {
        bool Open(TurnRecord? r) => r is { Status: TurnStatus.Started or TurnStatus.AwaitingApproval }
            && r.OpenCalls.Any(o => o.CallId == callId && o.Step == step && !o.AwaitingApproval);

        TurnRecord? record = null;
        ToolCallCompleted? written = null;
        List<IEvent> appended = [];
        IReadOnlyList<ChecklistItem>? updatedChecklist = null;
        var wrote = await writer.WriteAsync(threadId, turnId, Open, async w =>
        {
            record = w.Record!;
            written = completion(w.Stream.Aggregate!);
            w.Stream.AppendOne(written);
            // This attempt's events only: a retried write starts again from a fresh stream.
            appended = [];
            updatedChecklist = null;
            if (written.Outcome == ToolOutcome.Succeeded
                && record.OpenCalls.Find(o => o.CallId == callId && o.Step == step) is { } openCall
                && string.Equals(openCall.Tool, TurnScratchpad.ToolName, StringComparison.Ordinal)
                && TurnScratchpad.TryParseStructuredCall(openCall.ArgumentsJson, out var scratchCall))
            {
                IReadOnlyList<ChecklistItem> currentTasks = record.ChecklistTouched
                    ? record.Checklist
                    : (w.Stream.Aggregate!.ActiveChecklists.TryGetValue(record.Agent, out var existing)
                        && existing.UsableFor(record.Audience)
                        ? existing.Tasks
                        : []);
                var (nextState, err) = TurnScratchpad.Apply(new TurnScratchpadState(null, currentTasks), scratchCall);
                if (err is null && !TurnScratchpad.TasksEqual(currentTasks, nextState.Tasks))
                {
                    var nextTasks = nextState.Tasks.ToList();
                    var audience = record.Audience is { Count: > 0 } ? record.Audience.ToList() : null;
                    w.Stream.AppendOne(new TurnChecklistUpdated(turnId, record.Agent, nextTasks, clock.GetUtcNow(), audience));
                    updatedChecklist = nextTasks;
                }
            }
            foreach (var part in await UnclaimedAsync(parts, store, ct))
            {
                w.Stream.AppendOne(part);
                appended.Add(w.Stream.Events[^1]);
            }
            await MoveOnAsync(w, threadId, record, record.OpenCalls.Where(o => o.CallId != callId).ToList(), clock.GetUtcNow());
        }, ct);

        if (!wrote)
        {
            logger.LogInformation("Result for call {CallId} of turn {TurnId} came when the call was not open; dropping it.", callId, turnId);
            return null;
        }

        TurnContext? notice = null;
        await TurnNotices.NotifyAsync(logger, async () =>
        {
            notice = await TurnLoader.NoticeContextAsync(store, record!, CancellationToken.None);
            if (notice is { } ctx) await notifier.ToolFinished(ctx, callId, written!.Outcome);
        });
        // Read after the commit, when every appended event has its version.
        var result = appended.Select(e => new AppendedPart((TurnPartAdded)e.Data, e.Version)).ToList();
        // After ToolFinished, one notice each: a part that could not be announced does not stop the next.
        if (notice is { } partsCtx)
        {
            if (updatedChecklist is not null)
                await TurnNotices.NotifyAsync(logger, () => notifier.ChecklistUpdated(partsCtx, updatedChecklist));
            foreach (var (part, version) in result)
                await TurnNotices.NotifyAsync(logger, () => notifier.TurnPart(partsCtx, part, version));
        }
        return result;
    }

    /// <summary>
    /// <paramref name="parts"/> without any whose id already names a file (defence in depth: the tools module does not show
    /// those either). Read under the thread lock, so a part another reply in this thread committed first is seen. When it
    /// can't be read, the write fails and is retried as any write is.
    /// </summary>
    private static async Task<IReadOnlyList<TurnPartAdded>> UnclaimedAsync(IReadOnlyList<TurnPartAdded>? parts, IDocumentStore store, CancellationToken ct)
    {
        if (parts is not { Count: > 0 }) return [];
        await using var query = store.QuerySession();
        var claimed = await new ChatArtifactStore(query).ClaimedAsync(parts.Select(p => p.PartId), ct);
        return [.. parts.Where(p => !claimed.Contains(p.PartId))];
    }

    /// <summary>
    /// What the turn does once this write's events apply, in the same write. <paramref name="after"/> is the turn's
    /// open calls as they will be then; the status is the record's own, which nothing here changes. All results in on
    /// a running turn: the next step. Everything left waits on a person: park, letting go of the thread. All answered
    /// on a parked turn: resume. Otherwise nothing, since another reply will move the turn.
    /// </summary>
    public static async Task MoveOnAsync(TurnWrite w, Guid threadId, TurnRecord record, IReadOnlyCollection<OpenCall> after, DateTimeOffset now)
    {
        switch (TurnProgress.After(record.Status, after))
        {
            case NextMove.Decide:
                await w.Outbox.PublishAsync(new DecideNext(threadId, record.Id, record.Step + 1));
                break;
            case NextMove.Park:
                w.Stream.AppendOne(new TurnParked(record.Id, now));
                break;
            case NextMove.Resume:
                await w.Outbox.PublishAsync(new ResumeTurn(threadId, record.Id));
                break;
            case NextMove.Wait:
                break;
        }
    }
}
