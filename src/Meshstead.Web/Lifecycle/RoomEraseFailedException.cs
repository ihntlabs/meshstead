namespace Meshstead.Web.Lifecycle;

/// <summary>
/// A room's erase failed and will be tried again. Fixed text and the room's id only, with no inner exception: what failed
/// underneath (a file path, a statement's text) must not reach the logs or the error queue.
/// </summary>
public sealed class RoomEraseFailedException(Guid roomId)
    : Exception($"Erasing deleted room {roomId} failed; it will be tried again.")
{
    public Guid RoomId { get; } = roomId;
}
