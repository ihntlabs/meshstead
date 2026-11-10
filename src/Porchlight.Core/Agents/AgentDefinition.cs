namespace Porchlight.Agents;

/// <summary>A persona. The id is its <see cref="AgentId"/> slug. Never holds credentials.</summary>
public sealed class AgentDefinition
{
    public string Id { get; set; } = "";
    public Guid CircleId { get; set; }
    public string DisplayName { get; set; } = "";
    /// <summary>The persona file (SOUL.md), as markdown.</summary>
    public string Soul { get; set; } = "";
    /// <summary>The name of a provider under <c>Porchlight:Providers</c>.</summary>
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
}
