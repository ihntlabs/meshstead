using Marten;

namespace Meshstead.Rooms;

/// <summary>Reads the thread's committed snapshot (<see cref="ConversationThread"/>), which a close updates in the same transaction as its events.</summary>
public sealed class MartenThreadStatus(IQuerySession session) : IThreadStatus
{
    public async Task<bool> IsOpenAsync(Guid threadId, CancellationToken ct) =>
        await session.LoadAsync<ConversationThread>(threadId, ct) is { Closed: false };
}
