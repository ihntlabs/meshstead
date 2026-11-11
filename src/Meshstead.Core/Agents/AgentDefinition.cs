namespace Meshstead.Agents;

/// <summary>A persona. The id is its <see cref="AgentId"/> slug. Never holds credentials.</summary>
public sealed class AgentDefinition
{
    public string Id { get; set; } = "";
    public Guid CircleId { get; set; }
    public string DisplayName { get; set; } = "";
    /// <summary>The persona file (SOUL.md), as markdown.</summary>
    public string Soul { get; set; } = "";
    /// <summary>The name of a provider under <c>Meshstead:Providers</c>.</summary>
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    /// <summary>
    /// The names of the tools this agent may call, distinct and in ordinal order. Empty until an admin ticks some:
    /// an agent has no tools by default. Agents stored before tool lists existed load with an empty list.
    /// </summary>
    public List<string> Tools { get; set; } = [];
    /// <summary>How many tokens of conversation the agent is given, or null to use the default.</summary>
    public int? ContextWindow { get; set; }
}
