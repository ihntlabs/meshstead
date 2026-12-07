namespace Meshstead.Agents;

/// <summary>
/// What an admin did to one agent's setting. Members are only ever appended: the kind is stored as a number.
/// <see cref="ContainersOn"/> and <see cref="ContainersOff"/> are what the admin set <see cref="AgentDefinition.MachineContainers"/> to.
/// <see cref="Created"/> and <see cref="Updated"/> record when an agent was created or updated via the <c>admin_manage_agent</c> tool.
/// </summary>
public enum AgentAuditKind { ContainersOn, ContainersOff, Created, Updated }

/// <summary>
/// One admin act on an agent, for admins to read: containers inside its machine turned on or off. Ids only, never a name or text; kept
/// after a person leaves and after the agent is changed. Its own record, not an <see cref="Meshstead.Orgs.OrgAudit"/> row, by that
/// record's rule: it needs another id (the agent's), so it does not add a nullable column there.
/// <para>
/// Rule for later kinds: a later kind is about this one agent and adds no more nullable columns. A kind that needs other ids gets its
/// own record.
/// </para>
/// </summary>
public sealed class AgentAudit
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string AgentId { get; set; } = "";
    public AgentAuditKind Kind { get; set; }
    public Guid Actor { get; set; }
    public DateTimeOffset At { get; set; }

    /// <summary>One audit record, built and not stored, with a fresh id (as <see cref="Meshstead.Orgs.OrgAudit.Of"/> builds one).</summary>
    public static AgentAudit Of(Guid orgId, string agentId, AgentAuditKind kind, Guid actor, DateTimeOffset at) =>
        new() { Id = Guid.NewGuid(), OrgId = orgId, AgentId = agentId, Kind = kind, Actor = actor, At = at };
}
