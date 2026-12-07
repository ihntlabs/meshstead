using System.Text.RegularExpressions;
using Meshstead.Rooms;

namespace Meshstead.Addressing;

public sealed record RoomAgent(string Id, string DisplayName);
public sealed record PlannedTurn(string Agent, TurnMode Mode, bool NamedPlainly);
public sealed record Ending(string Agent, DisengageReason Reason, DateTimeOffset At);
public sealed record AddressingDecision(IReadOnlyList<Ending> Ended, IReadOnlyList<string> Engage, IReadOnlyList<PlannedTurn> Turns);

/// <summary>
/// Who answers a person's message. Private rooms: the room's agent, always. Shared rooms: an agent
/// answers when named (<c>@id</c> must answer; a bare display name may pass), or, while listening
/// in the thread, may answer a message that names nobody else. Listening ends when idle or drifted.
/// When the speaker is the only person in a shared room and names no agent, every agent in the room gets a turn
/// and starts listening in the thread (an optional turn runs only while its agent is listening; one already
/// listening is left as it is). Nobody else is there for the message to be meant for, and the agents settle between
/// themselves who answers. With exactly one agent due a turn, that turn is required. An agent a person sent away
/// is left out of this until someone names it again.
/// </summary>
public static class Addressing
{
    private static readonly AddressingDecision Nothing = new([], [], []);

    public static AddressingDecision Decide(string text, RoomKind kind, IReadOnlyList<RoomAgent> agents, IReadOnlyCollection<string> otherPeopleNames,
        IReadOnlyDictionary<string, Engagement> engaged, DateTimeOffset now, EngagementSettings settings,
        IReadOnlyCollection<string>? dismissed = null)
    {
        if (kind == RoomKind.Private)
            return agents.Count == 0 ? Nothing : new([], [], [new PlannedTurn(agents[0].Id, TurnMode.Required, false)]);

        var named = new List<(RoomAgent Agent, int Position, bool At)>();
        foreach (var agent in agents)
        {
            var at = FindMention(text, agent.Id);
            // A bare name shared with a person in the room is ambiguous: only @id addresses the agent then.
            var bare = otherPeopleNames.Contains(agent.DisplayName, StringComparer.OrdinalIgnoreCase) ? null : FindWord(text, agent.DisplayName);
            if (at is { } a) named.Add((agent, Math.Min(a, bare ?? a), true));
            else if (bare is { } b) named.Add((agent, b, false));
        }

        // Writing "@Name" of a person names that person too (the bare name always did); it never starts an agent turn.
        var personNamed = otherPeopleNames.Any(n => FindWord(text, n) is not null || IsPersonMentioned(text, n, agents, otherPeopleNames));
        bool IsNamed(string id) => named.Any(n => n.Agent.Id == id);

        var ended = new List<Ending>();
        var listening = new List<string>();
        foreach (var (id, e) in engaged.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!agents.Any(a => a.Id == id)) continue; // no longer in the room
            if (now - e.LastActivity >= settings.Idle) ended.Add(new Ending(id, DisengageReason.Idle, e.LastActivity + settings.Idle));
            else if (!IsNamed(id) && e.PeopleMessagesSince >= settings.DriftMessages) ended.Add(new Ending(id, DisengageReason.Drift, now));
            else listening.Add(id);
        }

        var ordered = named.OrderBy(n => n.Position).ToList();
        var turns = ordered.Where(n => n.At).Select(n => new PlannedTurn(n.Agent.Id, TurnMode.Required, false))
            .Concat(ordered.Where(n => !n.At).Select(n => new PlannedTurn(n.Agent.Id, TurnMode.Optional, true)))
            .Concat(listening
                .Where(id => !IsNamed(id) && !personNamed && named.Count == 0) // addressed to someone else → stay out
                .Select(id => new PlannedTurn(id, TurnMode.Optional, false)))
            .ToList();

        // Alone in the room and naming no agent: the message is for the agents, so each one gets a turn, once, in id order,
        // and starts listening, since an optional turn only runs for a listener. One still listening is not engaged again
        // (that would reset its clocks); one whose listening ended on this very message is engaged anew.
        var engage = ordered.Select(n => n.Agent.Id).ToList();
        if (otherPeopleNames.Count == 0 && named.Count == 0 && agents.Count > 0)
        {
            // Room.Agents holds each id once (both writers de-duplicate). A sent-away agent stays out until someone names it.
            var everyone = agents.Select(a => a.Id).Where(id => dismissed?.Contains(id) != true).Order(StringComparer.Ordinal).ToList();
            turns = everyone.Select(id => new PlannedTurn(id, TurnMode.Optional, false)).ToList();
            engage = everyone.Where(id => !listening.Contains(id)).ToList();
        }

        // Alone in the room with one agent due a turn: the message can only be for that agent, so it must answer.
        // With two people (or two agents due a turn) who it was meant for is open, and the turn stays as planned.
        if (otherPeopleNames.Count == 0 && turns.Count == 1 && turns[0].Mode != TurnMode.Required)
            turns[0] = turns[0] with { Mode = TurnMode.Required };

        return new AddressingDecision(ended, engage, turns);
    }

    /// <summary>
    /// Returns true if <paramref name="text"/> explicitly <c>@mentions</c> <paramref name="personDisplayName"/>
    /// (by full display name or unambiguous first word).
    /// </summary>
    public static bool IsPersonMentioned(string text, string personDisplayName,
        IReadOnlyList<RoomAgent> agents, IReadOnlyCollection<string> otherPeopleNames) =>
        PersonAtNames(personDisplayName, agents, otherPeopleNames).Any(at => FindMention(text, at) is not null);

    /// <summary>
    /// Finds other agents in the room explicitly <c>@id</c>-mentioned by an agent's reply,
    /// ignoring fenced code blocks and inline code spans. Ordered by first occurrence and deduplicated.
    /// </summary>
    public static IReadOnlyList<RoomAgent> FindMentionedAgents(string text, string authorAgentId, IReadOnlyList<RoomAgent> roomAgents)
    {
        if (string.IsNullOrEmpty(text) || roomAgents.Count == 0) return [];
        var stripped = Regex.Replace(text, @"```[\s\S]*?```|~~~[\s\S]*?~~~", " ");
        stripped = Regex.Replace(stripped, @"`[^`]*`", " ");

        var found = new List<(RoomAgent Agent, int Position)>();
        foreach (var agent in roomAgents)
        {
            if (string.Equals(agent.Id, authorAgentId, StringComparison.OrdinalIgnoreCase)) continue;
            if (FindMention(stripped, agent.Id) is { } pos)
                found.Add((agent, pos));
        }

        return found
            .OrderBy(x => x.Position)
            .Select(x => x.Agent)
            .DistinctBy(a => a.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary><c>@id</c> (or <c>@Name</c> of a person) as its own token: not inside a word, an email address or a path.</summary>
    private static int? FindMention(string text, string id)
    {
        var m = Regex.Match(text, $@"(?<![\w@./-])@{Regex.Escape(id)}(?![\w-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return m.Success ? m.Index : null;
    }

    /// <summary>
    /// What <c>@</c> may be followed by to name this person: the whole display name, and its first word when no other
    /// person or agent in the room shares that first word.
    /// </summary>
    private static IEnumerable<string> PersonAtNames(string displayName, IReadOnlyList<RoomAgent> agents, IReadOnlyCollection<string> people)
    {
        var name = displayName.Trim();
        if (name.Length == 0) yield break;
        yield return name;
        var first = FirstWord(name);
        if (first.Length == name.Length) yield break;
        bool Same(string other) => string.Equals(other, first, StringComparison.OrdinalIgnoreCase);
        if (people.Count(p => Same(FirstWord(p))) == 1 && !agents.Any(a => Same(FirstWord(a.DisplayName))))
            yield return first;
    }

    private static string FirstWord(string name) => name.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";

    /// <summary>
    /// A name as a whole word, any case; "Carlos's" counts, "Carloss" doesn't. A name that is part of
    /// an address or path (<c>jeff@carlos.com</c>, <c>x.io/@carlos</c>) doesn't count either.
    /// </summary>
    private static int? FindWord(string text, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var m = Regex.Match(text, $@"(?<![\w@/.-]){Regex.Escape(name.Trim())}(?!\w|[.@/-]\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return m.Success ? m.Index : null;
    }
}
