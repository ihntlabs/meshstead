namespace Meshstead.Messages;

/// <summary>
/// Marker for SignalR broadcast messages partitioned by <see cref="ThreadId"/> on the <c>broadcast</c> queues
/// so all thread updates (new message, edit, delete, reactions) arrive in commit order.
/// </summary>
public interface IThreadBroadcast
{
    Guid ThreadId { get; }
}
