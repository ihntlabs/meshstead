namespace Meshstead.Boards;

/// <summary>
/// Standalone comment document for a <see cref="WorkCard"/> (extracted from the legacy embedded
/// <see cref="WorkCard.Comments"/> list so commenting on active cards does not rewrite the full card array).
/// </summary>
public sealed class WorkCardCommentRecord
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid BoardId { get; set; }
    public Guid CardId { get; set; }
    public string AuthorKind { get; set; } = "";
    public string AuthorId { get; set; } = "";
    public string AuthorName { get; set; } = "";
    public string Body { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}
