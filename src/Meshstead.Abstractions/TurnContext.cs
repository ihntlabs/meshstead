namespace Meshstead;

public enum InitiatorKind { Person, Agent, Job, Process, Subagent, BoardCard }

public readonly record struct Initiator(InitiatorKind Kind, string Id);

/// <summary>
/// Immutable context for one agent turn, built from the authenticated envelope. Passed explicitly
/// to everything a turn touches; never stored in ambient state.
/// <para>
/// <see cref="WorkspaceSubdir"/> is workspace organization (e.g. <c>.meshstead/worktrees/&lt;runId&gt;</c> for a Git
/// worktree subagent), not a security isolation wall: shell commands run in the same sandbox workspace and can <c>cd ..</c>.
/// </para>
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
    string? WorkspaceKeyOverride = null,
    string? WorkspaceSubdir = null);
