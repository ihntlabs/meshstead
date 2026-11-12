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
}
