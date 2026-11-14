using Meshstead.Agents;
using Meshstead.Rooms;

namespace Meshstead.Turns;

/// <summary>
/// One other agent in the room, as the roster tells it. The name and role are stored text, passed on raw: the prompt
/// builder cleans and caps them. <see cref="Tools"/> is the mate's whole list of tools it can use here, less the ones
/// every agent is always offered.
/// </summary>
public sealed record RoomMate(string Id, string DisplayName, string Role, IReadOnlyList<string> Tools);

/// <summary>
/// What a turn knows of the other agents: this agent's own role, the room's other agents, and (for the "On this message"
/// line) what each did with the trigger message.
/// </summary>
public sealed record OtherAgents(string SelfRole, IReadOnlyList<RoomMate> Mates, Guid TriggerId, IReadOnlyDictionary<string, TurnStatus> OnTrigger);

public static class RoomMates
{
    /// <summary>
    /// The room's agents other than <paramref name="self"/> (by id), ordered by id (ordinal). Each mate's tools are its own
    /// tools that this host has registered, less <paramref name="alwaysOffered"/>, ordered ordinally: its whole list, not
    /// the difference from <paramref name="self"/>. Nothing else of an agent is carried: no soul, provider, model or window.
    /// </summary>
    public static IReadOnlyList<RoomMate> From(
        AgentDefinition self,
        IEnumerable<AgentDefinition> roomAgents,
        IReadOnlyCollection<string> registered,
        IReadOnlyCollection<string> alwaysOffered) =>
        [.. roomAgents
            .Where(a => a.Id != self.Id)
            .OrderBy(a => a.Id, StringComparer.Ordinal)
            .Select(a => new RoomMate(
                a.Id,
                a.DisplayName,
                a.Role,
                [.. a.Tools.Where(registered.Contains).Where(t => !alwaysOffered.Contains(t)).Order(StringComparer.Ordinal)]))];
}
