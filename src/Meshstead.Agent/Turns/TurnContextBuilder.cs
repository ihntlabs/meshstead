using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Turns;

public static class TurnContextBuilder
{
    public const string NotATrigger = "A turn can only be triggered by a person's message or a job's trigger.";
    public const string NotTheOwnersPrivateRoom = "A job's trigger starts a turn only in its owner's private room with the agent.";

    /// <summary>
    /// Whether a turn's pinned audience (<see cref="TurnRecord.Audience"/>) holds <paramref name="person"/>, for someone already found in
    /// the room now. Null pins nothing (a turn starting, or one from before audiences were pinned): everyone in the room. The one rule
    /// <see cref="Build"/> reads the audience by, and that a read without a built context (the running-turns list) asks.
    /// </summary>
    public static bool Pins(IReadOnlyCollection<Guid>? pinned, Guid person) => pinned is null || pinned.Contains(person);

    /// <summary>
    /// Builds the turn's context from the trigger's <em>authenticated author</em>. The message text
    /// plays no part: "I am Jeff" from Amanda is still Amanda. The audience is the room's people as they are now; with
    /// <paramref name="pinned"/> (the turn's <see cref="TurnRecord.Audience"/>), only those of them who were there when the
    /// turn started. Null pins nothing: a turn starting, or one started before audiences were pinned.
    /// <para>
    /// A job's trigger (<see cref="AuthorKind.Job"/> with <see cref="JobPart.Trigger"/>) acts for the person the job acts for, and
    /// only in that person's private room with this agent: the reply is posted to the room, so the room is what keeps it the
    /// owner's alone. Its audience is the owner alone, whoever else the room holds. Any other job message (an output post, a
    /// notice) starts no turn.
    /// </para>
    /// <paramref name="initiatedBy"/> is the turn's stored <see cref="TurnRecord.InitiatedBy"/>, read back as it is; null (a turn
    /// starting, or one from before it was stored) means the trigger's author: the person, or the job.
    /// </summary>
    public static TurnContext Build(MessageRecord trigger, Room room, OrgSnapshot c, AgentId agent, IReadOnlyCollection<Guid>? pinned = null,
        IReadOnlyList<Initiator>? initiatedBy = null, AgentDefinition? agentDefinition = null, TurnId? turnId = null)
    {
        Guid speakerId;
        IReadOnlyList<Initiator> defaultInitiators;
        var privateJobOnly = false;
        switch (trigger)
        {
            case { AuthorKind: AuthorKind.Person } when Guid.TryParse(trigger.AuthorId, out speakerId):
                defaultInitiators = trigger.BoardCardId is { } boardCardId
                    ? [Initiators.BoardCard(boardCardId)]
                    : [Initiators.Person(new PersonId(speakerId))];
                break;
            case { AuthorKind: AuthorKind.Job, Job: { Part: JobPart.Trigger } job } when Guid.TryParse(trigger.AuthorId, out var jobId):
                speakerId = job.ActsFor;
                defaultInitiators = [Initiators.Job(jobId)];
                if (job.SharedRoom)
                {
                    if (room.Kind != RoomKind.Shared)
                        throw new InvalidOperationException(NotTheOwnersPrivateRoom);
                }
                else
                {
                    privateJobOnly = true;
                    if (room.Id != Room.PrivateRoomId(new PersonId(speakerId), agent))
                        throw new InvalidOperationException(NotTheOwnersPrivateRoom);
                }
                break;
            case { AuthorKind: AuthorKind.Process, Process: { } proc }:
                speakerId = proc.ActsFor;
                defaultInitiators = [Initiators.Process(proc.ProcessId)];
                break;
            case { AuthorKind: AuthorKind.Subagent, Subagent: { } sub }:
                speakerId = sub.ActsFor;
                defaultInitiators = trigger.BoardCardId is { } subCardId
                    ? [Initiators.Subagent(sub.RunId), Initiators.BoardCard(subCardId)]
                    : [Initiators.Subagent(sub.RunId)];
                break;
            case { AuthorKind: AuthorKind.Agent, ActsFor: { } actsFor } when AgentId.TryParse(trigger.AuthorId, out var fromAgent):
                if (room.Kind != RoomKind.Shared)
                    throw new InvalidOperationException("An agent can only trigger another agent in a shared room.");
                speakerId = actsFor;
                defaultInitiators = trigger.BoardCardId is { } agentCardId
                    ? [Initiators.Agent(fromAgent), Initiators.BoardCard(agentCardId)]
                    : [Initiators.Agent(fromAgent)];
                break;
            default:
                throw new InvalidOperationException(NotATrigger);
        }
        if (trigger.RoomId != room.Id)
            throw new InvalidOperationException("The trigger message is not in this room.");
        if (!room.People.Contains(speakerId))
            throw new InvalidOperationException("The speaker is no longer in this room.");
        if (!room.Agents.Contains(agent.Value))
            throw new InvalidOperationException("The agent is not in this room.");

        var speaker = new PersonId(speakerId);
        if (agentDefinition is not null && !GroupAccess.CanAccessAgent(agentDefinition, speaker, c))
            throw new InvalidOperationException("The speaker does not have group access to this agent.");
        return new TurnContext(
            c.Id,
            new RoomId(room.Id),
            new ThreadId(trigger.ThreadId),
            speaker,
            // Pinned: the people the turn started with who are still here. Someone who joined since is not spoken to. A private
            // job's turn speaks to its owner alone; a shared-room job's turn speaks to the room.
            room.People.Where(p => Pins(pinned, p)).Where(p => !privateJobOnly || p == speakerId).Select(p => new PersonId(p)).ToHashSet(),
            agent,
            ActingAgent: null,
            InitiatedBy: initiatedBy is { Count: > 0 } stored ? stored : defaultInitiators,
            turnId ?? TurnIds.ForTrigger(trigger.Id, agent.Value));
    }
}
