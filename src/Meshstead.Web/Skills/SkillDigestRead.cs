namespace Meshstead.Web.Skills;

/// <summary>
/// When a person last read one agent's recent skill changes: what is after it counts as unread (on the Skills page and the sidebar's
/// badge). One per person and agent (<see cref="IdFor"/>). It holds no skill content, only the time, so it is read directly (no
/// <c>ReadPathTests</c> row); Task 13 writes it when the page is read.
/// </summary>
public sealed class SkillDigestRead
{
    public string Id { get; set; } = "";
    public Guid PersonId { get; set; }
    /// <summary>The <see cref="Meshstead.AgentId"/> of the agent.</summary>
    public string Agent { get; set; } = "";
    public DateTimeOffset SeenAt { get; set; }

    public static string IdFor(Guid person, string agent) => $"{person:N}:{agent}";
}
