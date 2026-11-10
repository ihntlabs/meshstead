using Porchlight.Addressing;
using Porchlight.Rooms;

namespace Porchlight.Web.Chat;

/// <summary>An agent listening in a thread, until <see cref="ExpiresAt"/> unless named again or it posts.</summary>
public sealed record Listening(string Agent, DateTimeOffset ExpiresAt);

public static class ListeningView
{
    /// <summary>
    /// The agents listening now: in the room, not idle, and not drifted past (a drifted agent gets
    /// no more turns, so it isn't shown as listening even before the next message closes it).
    /// </summary>
    public static IReadOnlyList<Listening> For(ConversationThread thread, Room room, EngagementSettings settings, DateTimeOffset now) =>
        thread.Engaged
            .Where(kv => room.Agents.Contains(kv.Key) && kv.Value.PeopleMessagesSince < settings.DriftMessages)
            .Select(kv => new Listening(kv.Key, kv.Value.LastActivity + settings.Idle))
            .Where(l => l.ExpiresAt > now)
            .OrderBy(l => l.Agent, StringComparer.Ordinal)
            .ToList();
}
