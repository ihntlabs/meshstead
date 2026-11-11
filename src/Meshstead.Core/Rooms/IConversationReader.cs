using Meshstead.Circles;

namespace Meshstead.Rooms;

/// <summary>
/// The single read path for conversation history. Every caller — HTTP or a turn — reads through
/// this, and it returns only records usable by the whole <paramref name="audience"/>.
/// </summary>
public interface IConversationReader
{
    Task<IReadOnlyList<MessageRecord>> ReadAsync(ThreadId thread, IReadOnlySet<PersonId> audience, CircleSnapshot circle, int last, CancellationToken ct);

    /// <summary>
    /// What a turn may put in its prompt: the newest <see cref="ConversationContext.HistoryLimit"/> messages,
    /// exactly as <see cref="ReadAsync"/> returns them, and the tool steps that reply to one of them. A step
    /// comes back only when the whole audience may see the thread's room. Each call's result comes back only
    /// when the whole audience may see that result; otherwise its content is cleared and it is marked withheld.
    /// </summary>
    Task<ConversationContext> ReadContextAsync(ThreadId thread, IReadOnlySet<PersonId> audience, CircleSnapshot circle, CancellationToken ct);
}

/// <summary>
/// Messages oldest first, and the steps that reply to them in the order they were decided. Every call
/// result a step carries is either readable by the whole audience or withheld (no content, <see cref="StepCall.Withheld"/>).
/// </summary>
public sealed record ConversationContext(IReadOnlyList<MessageRecord> Messages, IReadOnlyList<TurnStepRecord> Steps)
{
    /// <summary>How many messages a turn's prompt holds at most.</summary>
    public const int HistoryLimit = 50;
}
