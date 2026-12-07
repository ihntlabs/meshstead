using System.Text.Json.Serialization;

namespace Meshstead.Orgs;

/// <summary>A human in an org. May exist without a login (for example a child who is only a subject of reminders).</summary>
public sealed class Person
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string DisplayName { get; set; } = "";
    public OrgRole Role { get; set; } = OrgRole.Member;
    public string TimeZone { get; set; } = "America/New_York";
    public bool HasLogin { get; set; }
    /// <summary>When the person was added. Null for people from before it was kept, who sort first.</summary>
    public DateTimeOffset? CreatedAt { get; set; }
    /// <summary>When the person was deactivated by an admin, or null if active.</summary>
    public DateTimeOffset? DisabledAt { get; set; }

    [JsonIgnore]
    public bool IsActive => DisabledAt is null;
}
