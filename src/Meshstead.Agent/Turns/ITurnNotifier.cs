using Marten;
using Microsoft.Extensions.Logging;
using Meshstead.Rooms;
using Meshstead.Tools;

namespace Meshstead.Turns;

/// <summary>Live updates for a turn. Implementations must apply the visibility rule themselves.</summary>
public interface ITurnNotifier
{
    /// <summary>
    /// A turn's bubble: at a named turn's start, at a resume, and when a listening (<paramref name="listening"/>) turn's step sends
    /// a call. A client that already shows the turn's bubble ignores it.
    /// </summary>
    Task TurnStarted(TurnContext ctx, bool listening = false);
    Task Delta(TurnContext ctx, string text);
    Task MessagePosted(MessageRecord record);
    Task TurnCompleted(TurnContext ctx);
    /// <summary>
    /// Every failure's plain <paramref name="userMessage"/> goes to the turn's audience; <paramref name="detail"/> is the provider's own
    /// error, and only the admins among them may receive it. A client shows the failure only for a turn it shows a bubble for.
    /// </summary>
    Task TurnFailed(TurnContext ctx, string userMessage, string detail);
    /// <summary>A step's model call failed and will be tried again: whatever it streamed so far is void.</summary>
    Task StepRetrying(TurnContext ctx);
    /// <summary>A tool call was sent to run. Refused calls never start, so they are not announced.</summary>
    Task ToolStarted(TurnContext ctx, string callId, string tool);
    /// <summary>A tool call that was sent to run has its result stored. Says how it ended, never what it returned.</summary>
    Task ToolFinished(TurnContext ctx, string callId, ToolOutcome outcome);
    /// <summary>
    /// A part (a shared file, say) was stored straight after its call's result, at <paramref name="seq"/> in the thread's stream.
    /// Sent only to people who are in the room now and may see <paramref name="part"/> (the final visibility of the result that
    /// carried it), each connection decided on its own.
    /// </summary>
    Task TurnPart(TurnContext ctx, TurnPartAdded part, long seq);
    /// <summary>
    /// A call waits on a person's approval. Sent only to those who may see the card
    /// (<see cref="ApprovalAuthority.CanSeeCard"/>), each with what they themselves may do with it.
    /// <paramref name="listening"/>: the turn is a listening one, whose card offers Send away.
    /// </summary>
    Task ApprovalRequested(TurnContext ctx, PendingApproval approval, bool listening = false);
    /// <summary>
    /// An approval was answered (<paramref name="by"/> is null when time or the owner leaving answered it). Sent to
    /// those who may see the card; when someone other than the owner decided, the owner is told on every connection.
    /// </summary>
    Task ApprovalResolved(TurnContext ctx, PendingApproval approval, bool granted, string reason, Guid? by);
    /// <summary>
    /// Someone other than its owner took back <paramref name="owner"/>'s standing rule <paramref name="ruleId"/>. Sent to every
    /// connection of the owner, with the rule's id only.
    /// </summary>
    Task StandingApprovalTakenBack(Guid owner, Guid ruleId);
    /// <summary>Prompt-cache warm state changed (or cleared on compaction) for a thread.</summary>
    Task PromptCacheChanged(TurnContext ctx, PromptCacheState? state);
    /// <summary>The turn's structured checklist was updated (or cleared when <paramref name="tasks"/> is empty).</summary>
    Task ChecklistUpdated(TurnContext ctx, IReadOnlyList<ChecklistItem> tasks);
}

public sealed class NullTurnNotifier : ITurnNotifier
{
    public Task TurnStarted(TurnContext ctx, bool listening = false) => Task.CompletedTask;
    public Task Delta(TurnContext ctx, string text) => Task.CompletedTask;
    public Task MessagePosted(MessageRecord record) => Task.CompletedTask;
    public Task TurnCompleted(TurnContext ctx) => Task.CompletedTask;
    public Task TurnFailed(TurnContext ctx, string userMessage, string detail) => Task.CompletedTask;
    public Task StepRetrying(TurnContext ctx) => Task.CompletedTask;
    public Task ToolStarted(TurnContext ctx, string callId, string tool) => Task.CompletedTask;
    public Task ToolFinished(TurnContext ctx, string callId, ToolOutcome outcome) => Task.CompletedTask;
    public Task TurnPart(TurnContext ctx, TurnPartAdded part, long seq) => Task.CompletedTask;
    public Task ApprovalRequested(TurnContext ctx, PendingApproval approval, bool listening = false) => Task.CompletedTask;
    public Task ApprovalResolved(TurnContext ctx, PendingApproval approval, bool granted, string reason, Guid? by) => Task.CompletedTask;
    public Task StandingApprovalTakenBack(Guid owner, Guid ruleId) => Task.CompletedTask;
    public Task PromptCacheChanged(TurnContext ctx, PromptCacheState? state) => Task.CompletedTask;
    public Task ChecklistUpdated(TurnContext ctx, IReadOnlyList<ChecklistItem> tasks) => Task.CompletedTask;
}

/// <summary>How the turn handlers send live updates: best-effort, and in the same words everywhere.</summary>
public static class TurnNotices
{
    /// <summary>What people are told when an agent's turn fails.</summary>
    public static string FailureMessage(string agentName) => $"{agentName} couldn't answer just now — try again.";

    /// <summary>
    /// What people are told when a turn used every step it was allowed and still gave no answer: what happened, and that saying
    /// so carries on (the next turn reads the steps already taken).
    /// </summary>
    public static string StepLimitMessage(string agentName, int steps) =>
        $"{agentName} used up its {steps} {(steps == 1 ? "step" : "steps")} on this and stopped before giving an answer. Say \"continue\" and it will carry on from there.";

    /// <summary>What people are told when a turn hits its wall-clock time guard before giving an answer.</summary>
    public static string TimeLimitMessage(string agentName, TimeSpan duration) =>
        $"{agentName} reached the {FormatDuration(duration)} time limit on this and stopped before giving an answer. Say \"continue\" and it will carry on from there.";

    /// <summary>What people are told when a turn hits its cumulative token budget before giving an answer.</summary>
    public static string TokenLimitMessage(string agentName, long maxTokens) =>
        $"{agentName} reached its {maxTokens.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)}-token budget on this and stopped before giving an answer. Say \"continue\" and it will carry on from there.";

    private static string FormatDuration(TimeSpan duration) =>
        duration.TotalMinutes >= 1 && duration.TotalSeconds % 60 == 0
            ? $"{(int)duration.TotalMinutes} {((int)duration.TotalMinutes == 1 ? "minute" : "minutes")}"
            : $"{duration.TotalSeconds:0.#} {(Math.Abs(duration.TotalSeconds - 1) < 0.001 ? "second" : "seconds")}";

    /// <summary>
    /// What people are told when the turn's own steps no longer fit the model's window, even after the thread was summarized. Saying
    /// "continue" helps: the next turn reads the stopped steps, and past the window it summarizes them (they then sit before its trigger). The summary keeps what was done, not what was read, hence the wording.
    /// </summary>
    public static string ContextFullMessage(string agentName) =>
        $"{agentName} ran out of room for this conversation before giving an answer. Say \"continue\" and it will carry on from a summary of what it has done so far.";

    /// <summary>Live updates are best-effort: a notification failure never fails or reopens a turn.</summary>
    public static async Task NotifyAsync(ILogger logger, Func<Task> send)
    {
        try { await send(); }
        catch (Exception e) { logger.LogWarning(e, "A live update could not be sent."); }
    }

    /// <summary>
    /// Announces turns closed as interrupted, as every failure is, each from its own record: to its pinned audience still in the
    /// room (<see cref="TurnLoader.NoticeContextAsync"/>), never to the audience of the turn that closed it. A turn with no record,
    /// or with none pinned (from before audiences were pinned), is announced to nobody.
    /// </summary>
    public static async Task InterruptedAsync(IDocumentStore store, ITurnNotifier notifier, ILogger logger, IEnumerable<InterruptedTurn> closed,
        IReadOnlyDictionary<string, string> agentNames, CancellationToken ct)
    {
        foreach (var turn in closed)
        {
            var who = agentNames.TryGetValue(turn.Agent ?? "", out var name) ? name : "The agent";
            await NotifyAsync(logger, async () =>
            {
                TurnRecord? record;
                await using (var q = store.QuerySession()) record = await q.LoadAsync<TurnRecord>(turn.TurnId, ct);
                if (record is null || await TurnLoader.NoticeContextAsync(store, record, ct) is not { } ctx) return;
                await notifier.TurnFailed(ctx, FailureMessage(who), "interrupted");
            });
        }
    }
}
