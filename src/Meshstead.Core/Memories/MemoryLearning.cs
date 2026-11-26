namespace Meshstead.Memories;

/// <summary>
/// Per-(thread, agent) claim and cursor for the background memory learning pass.
/// </summary>
public sealed class MemoryLearning
{
    public const string Running = "running";
    public const string Done = "done";
    public const string Stopped = "stopped";
    public const string Failed = "failed";

    public string Id { get; set; } = "";
    public Guid ThreadId { get; set; }
    public string Agent { get; set; } = "";
    public long UpToVersion { get; set; }
    public string Outcome { get; set; } = "";
    public DateTimeOffset? RunningSince { get; set; }
    public Guid? Attempt { get; set; }
    public int Learned { get; set; }
    public int? MaxBatchChars { get; set; }

    public static string IdFor(Guid thread, string agent) => $"{thread:N}:{agent}";
}
