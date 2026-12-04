namespace Meshstead.Rooms;

/// <summary>
/// Best-effort live notification sink for thread delegation (subagent runs) and background-process activity.
/// Implementations push only the thread id so clients refetch through <c>GET /api/threads/{threadId}/activity</c>.
/// </summary>
public interface IThreadActivityNotifier
{
    Task ActivityChangedAsync(Guid threadId, Guid roomId, CancellationToken ct = default);
}

public sealed class NullThreadActivityNotifier : IThreadActivityNotifier
{
    public Task ActivityChangedAsync(Guid threadId, Guid roomId, CancellationToken ct = default) =>
        Task.CompletedTask;
}
