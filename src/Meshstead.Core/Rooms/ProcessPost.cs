namespace Meshstead.Rooms;

/// <summary>
/// Metadata on a <see cref="AuthorKind.Process"/> message posted when a watched background process completes.
/// </summary>
public sealed record ProcessPost(
    string ProcessId,
    string? Name,
    string CommandSummary,
    int? ExitCode,
    string Status,
    Guid ActsFor);

public static class ProcessPosts
{
    public static string Label(ProcessPost? post) =>
        string.IsNullOrWhiteSpace(post?.Name)
            ? $"Process · {post?.ProcessId ?? "background"}"
            : $"Process · {post.Name.Trim()}";
}
