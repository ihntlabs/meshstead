using Porchlight.Circles;
using Porchlight.Rooms;

namespace Porchlight.Turns;

public static class TurnContextBuilder
{
    /// <summary>
    /// Builds the turn's context from the trigger's <em>authenticated author</em>. The message text
    /// plays no part: "I am Jeff" from Amanda is still Amanda.
    /// </summary>
    public static TurnContext Build(MessageRecord trigger, Room room, CircleSnapshot c, AgentId agent)
    {
        if (trigger.AuthorKind != AuthorKind.Person || !Guid.TryParse(trigger.AuthorId, out var speakerId))
            throw new InvalidOperationException("A turn can only be triggered by a person's message.");
        if (trigger.RoomId != room.Id)
            throw new InvalidOperationException("The trigger message is not in this room.");
        if (!room.People.Contains(speakerId))
            throw new InvalidOperationException("The speaker is no longer in this room.");
        if (!room.Agents.Contains(agent.Value))
            throw new InvalidOperationException("The agent is not in this room.");

        var speaker = new PersonId(speakerId);
        return new TurnContext(
            c.Id,
            new RoomId(room.Id),
            new ThreadId(trigger.ThreadId),
            speaker,
            room.People.Select(p => new PersonId(p)).ToHashSet(),
            agent,
            ActingAgent: null,
            InitiatedBy: [new Initiator(InitiatorKind.Person, speaker.ToString())],
            TurnIds.ForTrigger(trigger.Id, agent.Value));
    }
}
