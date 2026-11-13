namespace Meshstead.Web.Lifecycle;

/// <summary>
/// An erase or sweep of a deleted chat failed and will be tried again. Fixed text and the thread's id only, with no inner
/// exception: what failed underneath (a file path, a statement's text) must not reach the logs or the error queue.
/// </summary>
public sealed class ThreadEraseFailedException(Guid threadId)
    : Exception($"Erasing deleted thread {threadId} failed; it will be tried again.")
{
    public Guid ThreadId { get; } = threadId;
}
