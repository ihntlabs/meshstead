using Porchlight.Circles;

namespace Porchlight.Rooms;

/// <summary>
/// The single read path for conversation history. Every caller — HTTP or a turn — reads through
/// this, and it returns only records usable by the whole <paramref name="audience"/>.
/// </summary>
public interface IConversationReader
{
    Task<IReadOnlyList<MessageRecord>> ReadAsync(ThreadId thread, IReadOnlySet<PersonId> audience, CircleSnapshot circle, int last, CancellationToken ct);
}
