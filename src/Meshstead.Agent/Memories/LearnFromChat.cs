using Wolverine.Attributes;

namespace Meshstead.Memories;

/// <summary>
/// Look back over a quiet conversation and extract lasting facts worth remembering for the agent whose turn
/// <paramref name="TurnId"/> ended.
/// </summary>
[MessageIdentity("meshstead.memory.learn.v1")]
public sealed record LearnFromChat(Guid ThreadId, Guid TurnId);

/// <summary>Settings controlling background memory learning.</summary>
public sealed class MemoryLearningSettings
{
    public const string Queue = "memory";

    /// <summary>How long a chat must stay quiet before learning runs (<c>Meshstead:Memory:LearnQuietMinutes</c>).</summary>
    public TimeSpan Quiet { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The longest a message waits to be learned from in a chat that never goes quiet (<c>Meshstead:Memory:LearnMaxWaitMinutes</c>).</summary>
    public TimeSpan MaxWait { get; set; } = TimeSpan.FromHours(1);

    public static TimeSpan ExecutionLimit(TimeSpan turnTimeout) => turnTimeout + TimeSpan.FromSeconds(40);
}
