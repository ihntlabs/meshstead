using Marten;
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
/// </summary>
public static class ToolExecutedHandler
{
    public static async Task Handle(ToolExecuted msg, IDocumentStore store, TurnWriter writer, ITurnNotifier notifier,
        TimeProvider clock, ILogger<ToolExecuted> logger, CancellationToken ct)
    {
        var completed = new ToolCallCompleted(msg.TurnId, msg.Step, msg.CallId, msg.Outcome, msg.Content, msg.Scope,
            [.. msg.Tags], [.. msg.SharedWith], msg.GuestVisible, msg.Truncated, clock.GetUtcNow());
        await ToolReplies.CompleteAsync(msg.ThreadId, msg.TurnId, msg.Step, msg.CallId, _ => completed, store, writer, notifier, clock, logger, ct);
    }
}

/// <summary>The one way a tool call's end is written, whatever reply brought it, and the one way a turn moves on after it.</summary>
internal static class ToolReplies
{
    /// <summary>
    /// Appends the call's completion under the thread lock, when the call is still open (and not waiting for an
    /// approval) at the step it was asked in, on a turn that is running or parked. What happens next is decided from
    /// the state after this write: the same status, and the open calls without this one. Returns false, having
    /// written nothing, when the guard fails.
    /// </summary>
    public static async Task<bool> CompleteAsync(Guid threadId, Guid turnId, int step, string callId,
        Func<ConversationThread, ToolCallCompleted> completion, IDocumentStore store, TurnWriter writer, ITurnNotifier notifier,
        TimeProvider clock, ILogger logger, CancellationToken ct)
    {
        bool Open(TurnRecord? r) => r is { Status: TurnStatus.Started or TurnStatus.AwaitingApproval }
            && r.OpenCalls.Any(o => o.CallId == callId && o.Step == step && !o.AwaitingApproval);

        TurnRecord? record = null;
        ToolCallCompleted? written = null;
        var wrote = await writer.WriteAsync(threadId, turnId, Open, async w =>
        {
            record = w.Record!;
            written = completion(w.Stream.Aggregate!);
            w.Stream.AppendOne(written);
            await MoveOnAsync(w, threadId, record, record.OpenCalls.Where(o => o.CallId != callId).ToList(), clock.GetUtcNow());
        }, ct);

        if (!wrote)
        {
            logger.LogInformation("Result for call {CallId} of turn {TurnId} came when the call was not open; dropping it.", callId, turnId);
            return false;
        }

        await TurnNotices.NotifyAsync(logger, async () =>
        {
            if (await TurnLoader.NoticeContextAsync(store, record!, CancellationToken.None) is { } ctx)
                await notifier.ToolFinished(ctx, callId, written!.Outcome);
        });
        return true;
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
