using Marten;
using Microsoft.Extensions.Logging;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using Wolverine;

namespace Meshstead.Turns;

/// <summary>
/// Stores a tool call's result on its thread. Runs only while the call is open on a running turn: a late or
/// repeated reply, or one for a turn that has ended, writes nothing. When this was the last open call, the
/// next step is sent in the same write.
/// </summary>
public static class ToolExecutedHandler
{
    public static async Task Handle(ToolExecuted msg, IDocumentStore store, TurnWriter writer, ITurnNotifier notifier,
        TimeProvider clock, ILogger<ToolExecuted> logger, CancellationToken ct)
    {
        var completed = new ToolCallCompleted(msg.TurnId, msg.Step, msg.CallId, msg.Outcome, msg.Content, msg.Scope,
            [.. msg.Tags], [.. msg.SharedWith], msg.GuestVisible, msg.Truncated, clock.GetUtcNow());
        await ToolReplies.CompleteAsync(msg.ThreadId, msg.TurnId, msg.Step, msg.CallId, _ => completed, store, writer, notifier, logger, ct);
    }
}

/// <summary>
/// A call that must be approved first. Until approvals exist it is denied: stored as a <see cref="ToolOutcome.Denied"/>
/// result, and the turn goes on as it does after any other result.
/// </summary>
public static class ToolApprovalNeededHandler
{
    public const string NotAvailable = "This needs approval, which isn't available yet.";

    public static async Task Handle(ToolApprovalNeeded msg, IDocumentStore store, TurnWriter writer, ITurnNotifier notifier,
        TimeProvider clock, ILogger<ToolApprovalNeeded> logger, CancellationToken ct)
    {
        var at = clock.GetUtcNow();
        // The denial is the agent's own words, so it is as visible as the room.
        await ToolReplies.CompleteAsync(msg.ThreadId, msg.TurnId, msg.Step, msg.CallId,
            thread => new ToolCallCompleted(msg.TurnId, msg.Step, msg.CallId, ToolOutcome.Denied, NotAvailable,
                Scope.Room(new RoomId(thread.RoomId)).ToString(), [], [], false, false, at),
            store, writer, notifier, logger, ct);
    }
}

/// <summary>The one way a tool call's end is written, whatever reply brought it.</summary>
internal static class ToolReplies
{
    /// <summary>
    /// Appends the call's completion under the thread lock, when the call is still open (and not waiting for an
    /// approval) on a running turn, at the step it was asked in. What happens next is decided from the state after
    /// this write: the same status, and the open calls without this one. Returns false, having written nothing,
    /// when the guard fails.
    /// </summary>
    public static async Task<bool> CompleteAsync(Guid threadId, Guid turnId, int step, string callId,
        Func<ConversationThread, ToolCallCompleted> completion, IDocumentStore store, TurnWriter writer, ITurnNotifier notifier,
        ILogger logger, CancellationToken ct)
    {
        bool Open(TurnRecord? r) => r is { Status: TurnStatus.Started }
            && r.OpenCalls.Any(o => o.CallId == callId && o.Step == step && !o.AwaitingApproval);

        TurnRecord? record = null;
        ToolCallCompleted? written = null;
        var wrote = await writer.WriteAsync(threadId, turnId, Open, async w =>
        {
            record = w.Record!;
            written = completion(w.Stream.Aggregate!);
            w.Stream.AppendOne(written);

            var after = record.OpenCalls.Where(o => o.CallId != callId).ToList();
            switch (TurnProgress.After(record.Status, after))
            {
                case NextMove.Decide:
                    await w.Outbox.PublishAsync(new DecideNext(threadId, turnId, record.Step + 1));
                    break;
                case NextMove.Wait:
                    break;
                // Park and Resume need approvals, which nothing asks for yet: no open call can be waiting on one.
            }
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
}
