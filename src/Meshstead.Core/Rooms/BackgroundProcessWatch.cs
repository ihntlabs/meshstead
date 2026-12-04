namespace Meshstead.Rooms;

public static class BackgroundProcessWatchStatus
{
    public const string Watching = "watching";
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";
}

/// <summary>
/// Tracks a sandbox background process started with <c>notify_on_complete: true</c> so Wolverine
/// polls its status and surfaces completion back into the originating thread.
/// </summary>
public sealed class BackgroundProcessWatch
{
    public static string IdFor(string workspaceKey, string processId) => $"{workspaceKey}:{processId}";

    public string Id { get; set; } = "";
    public string ProcessId { get; set; } = "";
    public string WorkspaceKey { get; set; } = "";
    public string? Name { get; set; }
    public string CommandSummary { get; set; } = "";
    public Guid OrgId { get; set; }
    public Guid RoomId { get; set; }
    public Guid ThreadId { get; set; }
    public string AgentId { get; set; } = "";
    public Guid SpeakerId { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public int? ExitCode { get; set; }
    public string Status { get; set; } = BackgroundProcessWatchStatus.Watching;
    public int PollCount { get; set; }
}
