using JasperFx.Events;
using Marten;

namespace Meshstead.Rooms;

/// <summary>
/// Closes a thread: ends everything still running in it and records that it is closed, so that nothing writes to it
/// again (every writer checks <see cref="ConversationThread.Closed"/> under the thread's lock).
/// </summary>
public static class ThreadCloser
{
    /// <summary>The reason every turn ended by a close carries.</summary>
    public const string Reason = "chat-deleted";

    /// <summary>
    /// Under the caller's exclusive lock on <paramref name="stream"/>, appends in order: <see cref="TurnFailed"/> for the
    /// active turn and for every other turn that is parked (named by a pending approval, or waiting to be resumed: it
    /// has run, so it ends as a turn that ran and its workspace is still settled), then <see cref="TurnSkipped"/> for
    /// each turn still waiting to start, then <see cref="ThreadClosed"/>. Returns false, appending nothing, when the
    /// thread does not exist or is already closed.
    /// </summary>
    public static bool Close(IEventStream<ConversationThread> stream, Guid by, DateTimeOffset at)
    {
        if (stream.Aggregate is not { Closed: false } thread) return false;

        var failed = new List<Guid>();
        if (thread.ActiveTurn is { } active) failed.Add(active);
        foreach (var approval in thread.PendingApprovals.Values)
            if (!failed.Contains(approval.TurnId)) failed.Add(approval.TurnId);
        foreach (var waiting in thread.Waiting.Where(w => w.Resume))
            if (!failed.Contains(waiting.TurnId)) failed.Add(waiting.TurnId);

        foreach (var turn in failed) stream.AppendOne(new TurnFailed(turn, Reason));
        // A failed turn leaves the line by itself, so only the turns that never started are skipped.
        foreach (var waiting in thread.Waiting.Where(w => !failed.Contains(w.TurnId)))
            stream.AppendOne(new TurnSkipped(waiting.TurnId, waiting.Agent, waiting.TriggerMessageId, Reason));
        stream.AppendOne(new ThreadClosed(by, at));
        return true;
    }
}

/// <summary>Who started a thread.</summary>
public static class ThreadStarter
{
    /// <summary>
    /// <see cref="ConversationThread.StartedBy"/>, or, for a snapshot stored before it existed, the person named by the
    /// stream's first event (<see cref="ThreadStarted"/>). Null when neither says.
    /// </summary>
    public static async Task<Guid?> OfAsync(IQuerySession session, ConversationThread thread, CancellationToken ct)
    {
        if (thread.StartedBy is { } known) return known;
        var first = await session.Events.FetchStreamAsync(thread.Id, version: 1, token: ct);
        return first.FirstOrDefault()?.Data is ThreadStarted started ? started.StartedBy : null;
    }
}
