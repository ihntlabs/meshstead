using Meshstead.Circles;
using Meshstead.Rooms;

namespace Meshstead.Turns;

public static class TurnContextBuilder
{
    /// <summary>
    /// Builds the turn's context from the trigger's <em>authenticated author</em>. The message text
    /// plays no part: "I am Jeff" from Amanda is still Amanda. The audience is the room's people as they are now; with
    /// <paramref name="pinned"/> (the turn's <see cref="TurnRecord.Audience"/>), only those of them who were there when the
    /// turn started. Null pins nothing: a turn starting, or one started before audiences were pinned.
    /// </summary>
    public static TurnContext Build(MessageRecord trigger, Room room, CircleSnapshot c, AgentId agent, IReadOnlyCollection<Guid>? pinned = null)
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
            // Pinned: the people the turn started with who are still here. Someone who joined since is not spoken to.
            room.People.Where(p => pinned is null || pinned.Contains(p)).Select(p => new PersonId(p)).ToHashSet(),
            agent,
            ActingAgent: null,
            InitiatedBy: [new Initiator(InitiatorKind.Person, speaker.ToString())],
            TurnIds.ForTrigger(trigger.Id, agent.Value));
    }
}
