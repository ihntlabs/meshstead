using Porchlight.Rooms;

namespace Porchlight.Turns;

public static class PromptHistory
{
    /// <summary>
    /// Arranges already-filtered history so a turn answers its own trigger: each agent reply sits
    /// directly after the message it answered, and the trigger comes last, followed by any other
    /// agent's answer to it (two agents named in one message: the second sees the first's reply).
    /// A required turn leaves out people's messages that arrived after the trigger (they get their
    /// own turn). An optional turn (<paramref name="includeLater"/>) keeps them in place: a later
    /// message that would have given this agent a turn superseded it, so whatever is left is
    /// conversation it should see before deciding to speak.
    /// </summary>
    public static IReadOnlyList<MessageRecord> Arrange(IReadOnlyList<MessageRecord> history, MessageRecord trigger, bool includeLater = false)
    {
        var ordered = history.OrderBy(m => m.Version).ToList();
        var present = ordered.Select(m => m.Id).ToHashSet();
        var repliesTo = ordered
            .Where(m => m.AuthorKind == AuthorKind.Agent && m.InReplyTo is { } q && present.Contains(q))
            .ToLookup(m => m.InReplyTo!.Value);

        var arranged = new List<MessageRecord>(ordered.Count);
        foreach (var m in ordered)
        {
            if (m.Id == trigger.Id && !includeLater) continue;
            if (m.AuthorKind == AuthorKind.Agent && m.InReplyTo is { } q && present.Contains(q)) continue; // placed after its question
            if (!includeLater && m.AuthorKind == AuthorKind.Person && m.Version > trigger.Version) continue; // a later turn's message
            arranged.Add(m);
            arranged.AddRange(repliesTo[m.Id]);
        }

        if (!includeLater && present.Contains(trigger.Id))
        {
            arranged.Add(ordered.First(m => m.Id == trigger.Id));
            arranged.AddRange(repliesTo[trigger.Id]);
        }
        return arranged;
    }
}
