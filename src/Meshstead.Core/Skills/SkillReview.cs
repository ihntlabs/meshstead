namespace Meshstead.Skills;

/// <summary>
/// An agent's last review of one conversation: what is claimed before a review runs, so it runs once, and how far it read. Ids, times and
/// counts only. Version-checked; erased with its chat and its room.
/// </summary>
public sealed class SkillReview
{
    public const string Running = "running";
    public const string Done = "done";
    /// <summary>A shared room whose conversation holds something narrower than the room: nothing was asked and nothing written.</summary>
    public const string ReadPrivate = "read-private";
    /// <summary>The conversation, its room, its people or the agent's settings changed while it ran.</summary>
    public const string Stopped = "stopped";
    public const string Failed = "failed";

    public string Id { get; set; } = "";
    public Guid ThreadId { get; set; }
    public Guid RoomId { get; set; }
    public string Agent { get; set; } = "";
    public DateTimeOffset LastRunAt { get; set; }
    /// <summary>The turn whose message claimed the last review.</summary>
    public Guid ReviewedTurn { get; set; }
    /// <summary>The highest stream version of a message or step the agent has been shown in a finished review; 0 before the first.</summary>
    public long UpToVersion { get; set; }
    public string Outcome { get; set; } = Running;
    /// <summary>How many changes the last review made.</summary>
    public int Changes { get; set; }

    public static string IdFor(Guid thread, string agent) => $"{thread:N}:{agent}";
}
