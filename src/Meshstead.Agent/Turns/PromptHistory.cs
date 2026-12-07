using Meshstead.Rooms;

namespace Meshstead.Turns;

/// <summary>One entry of a prompt's history: a message or a tool step, never both.</summary>
public sealed record PromptEntry(MessageRecord? Message, TurnStepRecord? Step);

public static class PromptHistory
{
    /// <summary>
    /// Arranges already-filtered history so a turn answers its own trigger: each agent reply sits
    /// directly after the message it answered, and the trigger comes last, followed by any other
    /// agent's answer to it (two agents named in one message: the second sees the first's reply).
    /// A required turn leaves out people's messages that arrived after the trigger (they get their
    /// own turn). An optional turn (<paramref name="includeLater"/>) keeps in place the later messages
    /// of the trigger's own author (a "stop" or "also..." in words), and agents' messages; another
    /// person's later message is left out: it is theirs, starts its own turn, and never steers this one,
    /// which acts on its speaker's authority. A job's message is placed by version as a person's is: one that came after the
    /// trigger is left out (another job's trigger gets its own turn), and a job's turn answers its own trigger, last.
    /// </summary>
    public static IReadOnlyList<MessageRecord> Arrange(IReadOnlyList<MessageRecord> history, MessageRecord trigger, bool includeLater = false)
    {
        var ordered = history.OrderBy(m => m.Version).ToList();
        var present = ordered.Select(m => m.Id).ToHashSet();
        var repliesTo = ordered
            .Where(m => m.AuthorKind == AuthorKind.Agent && m.InReplyTo is { } q && present.Contains(q) && (includeLater || m.Id != trigger.Id))
            .ToLookup(m => m.InReplyTo!.Value);

        var arranged = new List<MessageRecord>(ordered.Count);
        foreach (var m in ordered)
        {
            if (m.Id == trigger.Id && !includeLater) continue;
            if (m.AuthorKind == AuthorKind.Agent && m.InReplyTo is { } q && present.Contains(q)) continue; // placed after its question
            if ((m.AuthorKind is AuthorKind.Person or AuthorKind.Job or AuthorKind.Process or AuthorKind.Subagent) && m.Version > trigger.Version && (!includeLater || m.AuthorId != trigger.AuthorId))
                continue; // a later turn's message: anyone's for a named turn, another person's (or a job's) for a listening one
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

    /// <summary>
    /// Puts each turn's tool steps, in step order, into history already arranged by <see cref="Arrange"/>.
    /// A turn whose reply is in the history has its steps straight before that reply, which itself sits
    /// after the message it answered. A turn with no reply yet (still running) has its steps after the
    /// message it answers and after any replies to that message already shown, since it is still working
    /// after them. Steps answering a message that is not in the history are left out.
    /// </summary>
    public static IReadOnlyList<PromptEntry> Weave(IReadOnlyList<MessageRecord> arranged, IReadOnlyList<TurnStepRecord> steps)
    {
        var present = arranged.Select(m => m.Id).ToHashSet();
        var turns = steps
            .Where(s => present.Contains(s.InReplyTo))
            .GroupBy(s => s.TurnId)
            .Select(g => g.OrderBy(s => s.Step).ToList())
            .OrderBy(t => t[0].Version).ThenBy(t => t[0].TurnId)
            .ToList();

        // A turn's reply: the agent message that turn posted, answering the message the steps answer.
        var before = new Dictionary<Guid, List<TurnStepRecord>>(); // reply id → the steps that go before it
        var after = new Dictionary<Guid, List<TurnStepRecord>>();  // message id → steps of turns with no reply yet
        foreach (var turn in turns)
        {
            var first = turn[0];
            var reply = arranged.FirstOrDefault(m =>
                m.AuthorKind == AuthorKind.Agent && m.TurnId == first.TurnId && m.InReplyTo == first.InReplyTo);
            if (reply is not null) Add(before, reply.Id, turn);
            else Add(after, first.InReplyTo, turn);
        }

        var woven = new List<PromptEntry>(arranged.Count + steps.Count);
        for (var i = 0; i < arranged.Count; i++)
        {
            var m = arranged[i];
            if (before.TryGetValue(m.Id, out var leading)) woven.AddRange(leading.Select(s => new PromptEntry(null, s)));
            woven.Add(new PromptEntry(m, null));
            if (!after.TryGetValue(m.Id, out var running)) continue;

            // Keep the replies to this message that follow it together, then the still-running turns' steps.
            while (i + 1 < arranged.Count && arranged[i + 1] is { AuthorKind: AuthorKind.Agent } next && next.InReplyTo == m.Id)
            {
                i++;
                if (before.TryGetValue(next.Id, out var theirs)) woven.AddRange(theirs.Select(s => new PromptEntry(null, s)));
                woven.Add(new PromptEntry(next, null));
            }
            woven.AddRange(running.Select(s => new PromptEntry(null, s)));
        }
        return woven;

        static void Add(Dictionary<Guid, List<TurnStepRecord>> into, Guid key, List<TurnStepRecord> turn)
        {
            if (!into.TryGetValue(key, out var list)) into[key] = list = [];
            list.AddRange(turn);
        }
    }

    /// <summary>
    /// Selects the newest attachments from <paramref name="arranged"/> to include inline as <c>DataContent</c>,
    /// bounded by both <paramref name="maxAttachments"/> and <paramref name="maxTotalBytes"/> so older or oversized
    /// attachments degrade cleanly to text placeholders.
    /// </summary>
    public static HashSet<string> SelectInlineAttachments(IReadOnlyList<MessageRecord> arranged, int maxAttachments, long maxTotalBytes)
    {
        var selected = new HashSet<string>(StringComparer.Ordinal);
        if (maxAttachments <= 0 || maxTotalBytes <= 0 || arranged.Count == 0)
            return selected;

        long usedBytes = 0;
        for (var i = arranged.Count - 1; i >= 0; i--)
        {
            var attachments = arranged[i].Attachments;
            if (attachments is not { Count: > 0 }) continue;

            for (var j = attachments.Count - 1; j >= 0; j--)
            {
                var att = attachments[j];
                if (selected.Contains(att.AttachmentId)) continue;
                if (att.Size <= 0 || usedBytes + att.Size > maxTotalBytes) continue;
                selected.Add(att.AttachmentId);
                usedBytes += att.Size;
                if (selected.Count >= maxAttachments)
                    return selected;
            }
        }
        return selected;
    }
}
