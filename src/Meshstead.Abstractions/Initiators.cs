namespace Meshstead;

/// <summary>
/// Who set a turn going (<see cref="TurnContext.InitiatedBy"/>): a person's message, or a job that acts for its owner. The list is
/// stored on the turn when it starts and read back from there, never rebuilt from what started it.
/// </summary>
public static class Initiators
{
    public static Initiator Person(PersonId person) => new(InitiatorKind.Person, person.ToString());

    public static Initiator Job(Guid job) => new(InitiatorKind.Job, job.ToString());

    public static Initiator Process(string processId) => new(InitiatorKind.Process, processId);

    public static Initiator Subagent(Guid runId) => new(InitiatorKind.Subagent, runId.ToString("N"));

    public static Initiator BoardCard(Guid cardId) => new(InitiatorKind.BoardCard, cardId.ToString("N"));

    public static Initiator Agent(AgentId agent) => new(InitiatorKind.Agent, agent.Value);

    /// <summary>The board card a turn acts for, or null when no board card started it.</summary>
    public static Guid? BoardCardOf(IReadOnlyList<Initiator>? initiatedBy)
    {
        foreach (var initiator in initiatedBy ?? [])
            if (initiator.Kind == InitiatorKind.BoardCard && Guid.TryParse(initiator.Id, out var cardId)) return cardId;
        return null;
    }

    /// <summary>The job a turn acts for, or null when no job started it.</summary>
    public static Guid? JobOf(IReadOnlyList<Initiator>? initiatedBy)
    {
        foreach (var initiator in initiatedBy ?? [])
            if (initiator.Kind == InitiatorKind.Job && Guid.TryParse(initiator.Id, out var job)) return job;
        return null;
    }

    /// <summary>
    /// Whether a job set the turn going: any job initiator, whether or not its id reads as a job's. This, not <see cref="JobOf"/>,
    /// decides what a job's turn is denied (the tools it is not offered, the rules its prompt is given): an initiator that is
    /// malformed still counts as a job, so it can never be offered what only a person's turn has.
    /// </summary>
    public static bool ByJob(IReadOnlyList<Initiator>? initiatedBy) => initiatedBy?.Any(i => i.Kind == InitiatorKind.Job) == true;

    /// <summary>Whether another agent's message set this turn going.</summary>
    public static bool ByAgent(IReadOnlyList<Initiator>? initiatedBy) => initiatedBy?.Any(i => i.Kind == InitiatorKind.Agent) == true;

    /// <summary>Whether a Kanban board card set this turn going.</summary>
    public static bool ByBoardCard(IReadOnlyList<Initiator>? initiatedBy) => initiatedBy?.Any(i => i.Kind == InitiatorKind.BoardCard) == true;

    /// <summary>
    /// Fail-closed interactive allowlist: true only when the turn was initiated by a single <see cref="InitiatorKind.Person"/>.
    /// Null, empty, multi-initiator, or any non-person initiator (Job, BoardCard, Subagent, Agent, Process, unknown) is unattended.
    /// </summary>
    public static bool IsInteractivePerson(IReadOnlyList<Initiator>? initiatedBy) =>
        initiatedBy is [{ Kind: InitiatorKind.Person }];

    /// <summary>True whenever the turn is not a direct single-person interactive turn (fail-closed).</summary>
    public static bool IsUnattended(IReadOnlyList<Initiator>? initiatedBy) => !IsInteractivePerson(initiatedBy);

    /// <summary>
    /// Whether the turn is <paramref name="speaker"/>'s own message: exactly one initiator, that person. A job's run, an agent's turn,
    /// another person's message and a turn with more than one initiator are not. With the speaker's private chat
    /// (<c>JobTools.InPrivateChatBySpeaker</c>), what "the owner's own words" means.
    /// </summary>
    public static bool BySpeaker(IReadOnlyList<Initiator>? initiatedBy, PersonId speaker) =>
        initiatedBy is [var only] && only == Person(speaker);

    /// <summary>
    /// What a turn stored, or, for a turn (or a wire) from before it was stored, what it meant then: its speaker's message.
    /// </summary>
    public static IReadOnlyList<Initiator> StoredOr(IReadOnlyList<Initiator>? stored, PersonId speaker) =>
        stored is { Count: > 0 } ? stored : [Person(speaker)];
}
