namespace Meshstead.Messages;

/// <summary>A message about one thread. All of them share that thread's queue partition.</summary>
public interface IThreadMessage
{
    Guid ThreadId { get; }
}
