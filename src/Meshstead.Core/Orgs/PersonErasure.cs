namespace Meshstead.Orgs;

/// <summary>
/// Tracks durable person erasure progress and summary counts.
/// Stores opaque IDs, timestamps, and integer counts only — never names, emails, or titles.
/// Keyed by the erased <see cref="Person.Id"/> (<see cref="Id"/>).
/// </summary>
public sealed class PersonErasure
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid RequestedBy { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? ResentAt { get; set; }
    public int PrivateRooms { get; set; }
    public int PersonalApps { get; set; }
    public int PersonalKnowledgeCollections { get; set; }
    public int PersonalBoards { get; set; }
    public int Memories { get; set; }
    public int Jobs { get; set; }
    public int StandingApprovals { get; set; }
    public List<Guid> ErasedRoomIds { get; set; } = [];
}
