using Microsoft.Extensions.Logging;
using Meshstead.Rooms;
using Meshstead.Tools;

namespace Meshstead.Turns;

/// <summary>Live updates for a turn. Implementations must apply the visibility rule themselves.</summary>
public interface ITurnNotifier
{
    Task TurnStarted(TurnContext ctx);
    Task Delta(TurnContext ctx, string text);
    Task MessagePosted(MessageRecord record);
    Task TurnCompleted(TurnContext ctx);
    /// <summary>
    /// <paramref name="detail"/> is the provider's own error; only admins may receive it. With
    /// <paramref name="everyone"/> false, nobody but admins hears of the failure at all.
    /// </summary>
    Task TurnFailed(TurnContext ctx, string userMessage, string detail, bool everyone = true);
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
    /// </summary>
    Task ApprovalRequested(TurnContext ctx, PendingApproval approval);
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
}

public sealed class NullTurnNotifier : ITurnNotifier
{
    public Task TurnStarted(TurnContext ctx) => Task.CompletedTask;
    public Task Delta(TurnContext ctx, string text) => Task.CompletedTask;
    public Task MessagePosted(MessageRecord record) => Task.CompletedTask;
    public Task TurnCompleted(TurnContext ctx) => Task.CompletedTask;
    public Task TurnFailed(TurnContext ctx, string userMessage, string detail, bool everyone = true) => Task.CompletedTask;
    public Task StepRetrying(TurnContext ctx) => Task.CompletedTask;
    public Task ToolStarted(TurnContext ctx, string callId, string tool) => Task.CompletedTask;
    public Task ToolFinished(TurnContext ctx, string callId, ToolOutcome outcome) => Task.CompletedTask;
    public Task TurnPart(TurnContext ctx, TurnPartAdded part, long seq) => Task.CompletedTask;
    public Task ApprovalRequested(TurnContext ctx, PendingApproval approval) => Task.CompletedTask;
    public Task ApprovalResolved(TurnContext ctx, PendingApproval approval, bool granted, string reason, Guid? by) => Task.CompletedTask;
    public Task StandingApprovalTakenBack(Guid owner, Guid ruleId) => Task.CompletedTask;
}

/// <summary>How the turn handlers send live updates: best-effort, and in the same words everywhere.</summary>
public static class TurnNotices
{
    /// <summary>What people are told when an agent's turn fails.</summary>
    public static string FailureMessage(string agentName) => $"{agentName} couldn't answer just now — try again.";

    /// <summary>Live updates are best-effort: a notification failure never fails or reopens a turn.</summary>
    public static async Task NotifyAsync(ILogger logger, Func<Task> send)
    {
        try { await send(); }
        catch (Exception e) { logger.LogWarning(e, "A live update could not be sent."); }
    }

    /// <summary>
    /// Announces turns closed as interrupted. An optional turn's failure reaches admins only; so does one
    /// whose mode is unknown. <paramref name="contextFor"/> gives the context to announce each one in.
    /// </summary>
    public static async Task InterruptedAsync(ITurnNotifier notifier, ILogger logger, IEnumerable<InterruptedTurn> closed,
        Func<InterruptedTurn, TurnContext> contextFor, IReadOnlyDictionary<string, string> agentNames)
    {
        foreach (var turn in closed)
        {
            var who = agentNames.TryGetValue(turn.Agent ?? "", out var name) ? name : "The agent";
            await NotifyAsync(logger, () => notifier.TurnFailed(contextFor(turn), FailureMessage(who), "interrupted",
                everyone: turn.Mode == TurnMode.Required));
        }
    }
}
