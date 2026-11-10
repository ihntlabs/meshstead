namespace Porchlight.Circles;

/// <summary>A human in a circle. May exist without a login (for example a child who is only a subject of reminders).</summary>
public sealed class Person
{
    public Guid Id { get; set; }
    public Guid CircleId { get; set; }
    public string DisplayName { get; set; } = "";
    public CircleRole Role { get; set; } = CircleRole.Member;
    public string TimeZone { get; set; } = "America/New_York";
    public bool HasLogin { get; set; }
}
