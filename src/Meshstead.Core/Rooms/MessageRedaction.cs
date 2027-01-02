using JasperFx.Events;

namespace Meshstead.Rooms;

/// <summary>
/// Computed redaction plan for one <c>MessageId</c> within a thread stream.
/// </summary>
public sealed record MessageRedactionPlan(
    bool IsDeleted,
    IReadOnlySet<long> SequencesToMask,
    string? LatestEditedText);

/// <summary>
/// Pure Marten event data masking rules and stream-level redaction planner for deleted and edited chat messages.
/// </summary>
public static class MessageRedaction
{
    /// <summary>
    /// Masks <see cref="MessagePosted.Text"/> to <c>""</c> while preserving <see cref="MessagePosted.Attachments"/>
    /// and all structural/routing metadata so projection rebuilds remain bit-for-bit faithful for edited messages.
    /// </summary>
    public static MessagePosted Mask(MessagePosted posted) => posted with { Text = "" };

    /// <summary>
    /// Masks <see cref="MessageEdited.Text"/> to <c>""</c> while preserving identity and timestamp metadata.
    /// </summary>
    public static MessageEdited Mask(MessageEdited edited) => edited with { Text = "" };

    /// <summary>
    /// Masks model text, reasoning, advisor guidance, and tool call arguments while preserving billing/usage and structural metadata.
    /// </summary>
    public static TurnStepDecided Mask(TurnStepDecided decided) => decided with
    {
        Text = null,
        UnpostedText = null,
        Reasoning = null,
        ReasoningItems = null,
        AdvisorGuidance = null,
        Calls = decided.Calls is { Count: > 0 }
            ? [.. decided.Calls.Select(c => c with { ArgumentsJson = "{}" })]
            : [],
    };

    /// <summary>
    /// Masks tool call output text and image references while preserving outcome, scope, and timing metadata.
    /// </summary>
    public static ToolCallCompleted Mask(ToolCallCompleted completed) => completed with
    {
        Content = "",
        Images = null,
    };

    /// <summary>
    /// Masks turn part summary and payload JSON while preserving envelope identity and timestamp metadata.
    /// </summary>
    public static TurnPartAdded Mask(TurnPartAdded part) => part with
    {
        Summary = "",
        DataJson = "",
    };

    /// <summary>
    /// Masks mid-turn steering note text while preserving identity and timestamp metadata.
    /// </summary>
    public static TurnSteered Mask(TurnSteered steered) => steered with { Text = "" };

    /// <summary>
    /// Masks checklist task titles and items while preserving identity and timestamp metadata.
    /// </summary>
    public static TurnChecklistUpdated Mask(TurnChecklistUpdated updated) => updated with { Tasks = [] };

    /// <summary>
    /// Masks approval request arguments, target, reason, and labels while preserving identity and decision metadata.
    /// </summary>
    public static ApprovalRequested Mask(ApprovalRequested requested) => requested with
    {
        ArgumentsJson = "{}",
        Target = "",
        Reason = "",
        StandingLabel = null,
        TurnLabel = null,
    };

    /// <summary>
    /// Masks turn failure reason text while preserving turn identity.
    /// </summary>
    public static TurnFailed Mask(TurnFailed failed) => failed with { Reason = "" };

    /// <summary>
    /// Masks step retry reason text while preserving turn/step/attempt identity.
    /// </summary>
    public static TurnStepRetried Mask(TurnStepRetried retried) => retried with { Reason = "" };

    /// <summary>
    /// Masks compaction summary text, archived outputs, and active checklist while preserving billing/usage metadata.
    /// </summary>
    public static ThreadCompacted Mask(ThreadCompacted compacted) => compacted with
    {
        Text = "",
        ArchivedOutputs = null,
        ActiveChecklist = null,
    };

    /// <summary>
    /// Masks continuation handoff summary text and checklists while preserving identity and timestamp metadata.
    /// </summary>
    public static ThreadContinuedFrom Mask(ThreadContinuedFrom continued) => continued with
    {
        SummaryText = "",
        ActiveChecklist = null,
        ActiveChecklists = null,
    };

    /// <summary>
    /// Computes the idempotent set of event sequence numbers in <paramref name="events"/> that still carry unmasked
    /// content belonging to the retention batch (<paramref name="messageIds"/>, <paramref name="turnIds"/>, <paramref name="summaryIds"/>).
    /// </summary>
    public static IReadOnlySet<long> PlanRetentionBatch(
        IReadOnlyList<IEvent> events,
        IReadOnlySet<Guid> messageIds,
        IReadOnlySet<Guid> turnIds,
        IReadOnlySet<Guid> summaryIds)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(messageIds);
        ArgumentNullException.ThrowIfNull(turnIds);
        ArgumentNullException.ThrowIfNull(summaryIds);

        var sequences = new HashSet<long>();
        if (events.Count == 0 || (messageIds.Count == 0 && turnIds.Count == 0 && summaryIds.Count == 0))
            return sequences;

        for (var i = 0; i < events.Count; i++)
        {
            var ev = events[i];
            switch (ev.Data)
            {
                case MessagePosted p when messageIds.Contains(p.MessageId) && !string.IsNullOrEmpty(p.Text):
                    sequences.Add(ev.Sequence);
                    break;
                case MessageEdited ed when messageIds.Contains(ed.MessageId) && !string.IsNullOrEmpty(ed.Text):
                    sequences.Add(ev.Sequence);
                    break;
                case TurnStepDecided d when turnIds.Contains(d.TurnId)
                    && (!string.IsNullOrEmpty(d.Text)
                        || !string.IsNullOrEmpty(d.UnpostedText)
                        || !string.IsNullOrEmpty(d.Reasoning)
                        || d.ReasoningItems is { Count: > 0 }
                        || !string.IsNullOrEmpty(d.AdvisorGuidance)
                        || (d.Calls is { Count: > 0 } && d.Calls.Any(c => !string.IsNullOrEmpty(c.ArgumentsJson) && c.ArgumentsJson != "{}"))):
                    sequences.Add(ev.Sequence);
                    break;
                case ToolCallCompleted c when turnIds.Contains(c.TurnId)
                    && (!string.IsNullOrEmpty(c.Content) || c.Images is { Count: > 0 }):
                    sequences.Add(ev.Sequence);
                    break;
                case TurnPartAdded p when turnIds.Contains(p.TurnId)
                    && (!string.IsNullOrEmpty(p.Summary) || !string.IsNullOrEmpty(p.DataJson)):
                    sequences.Add(ev.Sequence);
                    break;
                case TurnSteered s when turnIds.Contains(s.TurnId) && !string.IsNullOrEmpty(s.Text):
                    sequences.Add(ev.Sequence);
                    break;
                case TurnChecklistUpdated u when turnIds.Contains(u.TurnId) && u.Tasks is { Count: > 0 }:
                    sequences.Add(ev.Sequence);
                    break;
                case ApprovalRequested r when turnIds.Contains(r.TurnId)
                    && ((!string.IsNullOrEmpty(r.ArgumentsJson) && r.ArgumentsJson != "{}")
                        || !string.IsNullOrEmpty(r.Target)
                        || !string.IsNullOrEmpty(r.Reason)
                        || !string.IsNullOrEmpty(r.StandingLabel)
                        || !string.IsNullOrEmpty(r.TurnLabel)):
                    sequences.Add(ev.Sequence);
                    break;
                case TurnFailed f when turnIds.Contains(f.TurnId) && !string.IsNullOrEmpty(f.Reason):
                    sequences.Add(ev.Sequence);
                    break;
                case TurnStepRetried r when turnIds.Contains(r.TurnId) && !string.IsNullOrEmpty(r.Reason):
                    sequences.Add(ev.Sequence);
                    break;
                case ThreadCompacted c when (summaryIds.Contains(c.SummaryId) || turnIds.Contains(c.TurnId))
                    && (!string.IsNullOrEmpty(c.Text)
                        || c.ArchivedOutputs is { Count: > 0 }
                        || c.ActiveChecklist is { Count: > 0 }):
                    sequences.Add(ev.Sequence);
                    break;
                case ThreadContinuedFrom c when summaryIds.Contains(c.SummaryId)
                    && (!string.IsNullOrEmpty(c.SummaryText)
                        || c.ActiveChecklist is { Count: > 0 }
                        || c.ActiveChecklists is { Count: > 0 }):
                    sequences.Add(ev.Sequence);
                    break;
            }
        }

        return sequences;
    }

    /// <summary>
    /// Derives the idempotent, race-safe set of event sequence numbers to mask for <paramref name="messageId"/>:
    /// <list type="bullet">
    ///   <item>If a <see cref="MessageDeleted"/> or <see cref="MessageSuperseded"/> (<see cref="SupersedeKind.EditResend"/>) event exists for <paramref name="messageId"/>, masks <see cref="MessagePosted"/> and every <see cref="MessageEdited"/> for that message whose <c>Text</c> is non-empty.</item>
    ///   <item>Otherwise, if one or more <see cref="MessageEdited"/> events exist for <paramref name="messageId"/>, preserves the <see cref="MessageEdited"/> with the highest <see cref="IEvent.Sequence"/> and masks <see cref="MessagePosted"/> plus all earlier <see cref="MessageEdited"/> events (<c>Sequence &lt; latestSequence</c>) whose <c>Text</c> is non-empty.</item>
    /// </list>
    /// </summary>
    public static MessageRedactionPlan Plan(IReadOnlyList<IEvent> streamEvents, Guid messageId)
    {
        ArgumentNullException.ThrowIfNull(streamEvents);

        var isDeleted = false;
        for (var i = 0; i < streamEvents.Count; i++)
        {
            if ((streamEvents[i].Data is MessageDeleted d && d.MessageId == messageId)
                || (streamEvents[i].Data is MessageSuperseded { Kind: SupersedeKind.EditResend } ms && ms.MessageId == messageId))
            {
                isDeleted = true;
                break;
            }
        }

        if (isDeleted)
        {
            var deletedSequences = new HashSet<long>();
            for (var i = 0; i < streamEvents.Count; i++)
            {
                var ev = streamEvents[i];
                switch (ev.Data)
                {
                    case MessagePosted p when p.MessageId == messageId && !string.IsNullOrEmpty(p.Text):
                        deletedSequences.Add(ev.Sequence);
                        break;
                    case MessageEdited ed when ed.MessageId == messageId && !string.IsNullOrEmpty(ed.Text):
                        deletedSequences.Add(ev.Sequence);
                        break;
                }
            }

            return new MessageRedactionPlan(IsDeleted: true, deletedSequences, LatestEditedText: null);
        }

        IEvent? latestEdit = null;
        for (var i = 0; i < streamEvents.Count; i++)
        {
            var ev = streamEvents[i];
            if (ev.Data is MessageEdited ed && ed.MessageId == messageId)
            {
                if (latestEdit is null || ev.Sequence > latestEdit.Sequence)
                    latestEdit = ev;
            }
        }

        if (latestEdit is null)
            return new MessageRedactionPlan(IsDeleted: false, new HashSet<long>(), LatestEditedText: null);

        var keepSeq = latestEdit.Sequence;
        var latestText = ((MessageEdited)latestEdit.Data).Text;
        var editedSequences = new HashSet<long>();

        for (var i = 0; i < streamEvents.Count; i++)
        {
            var ev = streamEvents[i];
            switch (ev.Data)
            {
                case MessagePosted p when p.MessageId == messageId && !string.IsNullOrEmpty(p.Text):
                    editedSequences.Add(ev.Sequence);
                    break;
                case MessageEdited ed when ed.MessageId == messageId && ev.Sequence < keepSeq && !string.IsNullOrEmpty(ed.Text):
                    editedSequences.Add(ev.Sequence);
                    break;
            }
        }

        return new MessageRedactionPlan(IsDeleted: false, editedSequences, LatestEditedText: latestText);
    }
}
