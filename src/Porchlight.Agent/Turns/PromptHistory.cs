using Porchlight.Rooms;

namespace Porchlight.Turns;

public static class PromptHistory
{
    /// <summary>
    /// Arranges already-filtered history so a turn answers its own trigger:
    /// people's messages that arrived after the trigger are left out (they get their own turn),
    /// each agent reply sits directly after the message it answered, and the trigger comes last.
    /// </summary>
    public static IReadOnlyList<MessageRecord> Arrange(IReadOnlyList<MessageRecord> history, MessageRecord trigger)
    {
        var ordered = history.OrderBy(m => m.Version).ToList();
        var present = ordered.Select(m => m.Id).ToHashSet();
        var repliesTo = ordered
            .Where(m => m.AuthorKind == AuthorKind.Agent && m.InReplyTo is { } q && present.Contains(q))
            .ToLookup(m => m.InReplyTo!.Value);

        var arranged = new List<MessageRecord>(ordered.Count);
        foreach (var m in ordered)
        {
            if (m.Id == trigger.Id) continue;
            if (m.AuthorKind == AuthorKind.Agent && m.InReplyTo is { } q && present.Contains(q)) continue; // placed after its question
            if (m.AuthorKind == AuthorKind.Person && m.Version > trigger.Version) continue;                 // a later turn's message
            arranged.Add(m);
            arranged.AddRange(repliesTo[m.Id]);
        }

        if (present.Contains(trigger.Id)) arranged.Add(ordered.First(m => m.Id == trigger.Id));
        return arranged;
    }
}
