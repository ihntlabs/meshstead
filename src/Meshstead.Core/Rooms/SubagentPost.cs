namespace Meshstead.Rooms;

/// <summary>
/// Metadata on a <see cref="AuthorKind.Subagent"/> message posted when a delegated subagent run completes.
/// </summary>
public sealed record SubagentPost(
    Guid RunId,
    string TargetAgentId,
    string TargetAgentName,
    string Status,
    int Depth,
    int StepsUsed,
    string TaskSummary,
    Guid ActsFor);

public static class SubagentPosts
{
    public static string Label(SubagentPost? post) =>
        string.IsNullOrWhiteSpace(post?.TargetAgentName)
            ? $"Subagent · {post?.TargetAgentId ?? "task"}"
            : $"Subagent · {post.TargetAgentName.Trim()}";
}
