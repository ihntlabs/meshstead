namespace Meshstead.Orgs;

/// <summary>
/// A team or department within an organization, used for fine-grained access control over agents, rooms, and boards.
/// </summary>
public sealed class OrgGroup
{
    public const int MaxNameLength = 100;
    public const int MaxSlugLength = 100;
    public const int MaxDescriptionLength = 500;
    public const int MaxExternalClaimLength = 200;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string Name { get; set; } = "";
    public string Slug { get; set; } = "";
    public string Description { get; set; } = "";
    public List<Guid> Members { get; set; } = [];
    public List<Guid> Managers { get; set; } = [];

    /// <summary>Optional OIDC <c>groups</c> claim value that auto-syncs membership on sign-in.</summary>
    public string? ExternalClaim { get; set; }

    /// <summary>Subset of <see cref="Members"/> added via OIDC group sync so stale IdP memberships can be removed without affecting manual memberships.</summary>
    public List<Guid> ExternalMembers { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public bool IsMember(Guid personId) => Members.Contains(personId);
    public bool IsManager(Guid personId) => Managers.Contains(personId);
}
