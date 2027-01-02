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
