namespace Meshstead;

public enum InitiatorKind { Person, Agent, Job, Process, Subagent, BoardCard }

public readonly record struct Initiator(InitiatorKind Kind, string Id);

/// <summary>
/// Immutable context for one agent turn, built from the authenticated envelope. Passed explicitly
/// to everything a turn touches; never stored in ambient state.
/// </summary>
public sealed record TurnContext(
    OrgId Org,
    RoomId Room,
    ThreadId Thread,
    PersonId Speaker,
    IReadOnlySet<PersonId> Audience,
    AgentId Agent,
    AgentId? ActingAgent,
    IReadOnlyList<Initiator> InitiatedBy,
    TurnId Turn,
    string? WorkspaceKeyOverride = null);
