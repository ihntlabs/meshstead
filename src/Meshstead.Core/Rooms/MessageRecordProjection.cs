using JasperFx.Events;
using Marten.Events.Projections;

namespace Meshstead.Rooms;

/// <summary>Inline multi-stream projection: one <see cref="MessageRecord"/> per <see cref="IMessageEvent"/>.</summary>
public sealed partial class MessageRecordProjection : MultiStreamProjection<MessageRecord, Guid>
{
    public MessageRecordProjection() => Identity<IMessageEvent>(e => e.MessageId);

    public override MessageRecord? Evolve(MessageRecord? snapshot, Guid id, IEvent e)
    {
        switch (e.Data)
        {
            case MessagePosted p:
                return new MessageRecord
                {
                    Id = p.MessageId,
                    ThreadId = p.ThreadId,
                    RoomId = p.RoomId,
                    OrgId = p.OrgId,
                    AuthorKind = p.AuthorKind,
                    AuthorId = p.AuthorId,
                    Text = p.Text,
                    Scope = Canonical(p.Scope),
                    At = p.At,
                    TurnId = p.TurnId,
                    InReplyTo = p.InReplyTo,
                    Job = p.Job,
                    Process = p.Process,
                    Subagent = p.Subagent,
                    Version = e.Version,
                    OffRecord = p.OffRecord,
                    Fallback = p.Fallback,
                    RoutingNote = p.RoutingNote,
                    Attachments = p.Attachments,
                    BoardCardId = p.BoardCardId,
                    ActsFor = p.ActsFor,
                    AgentHop = p.AgentHop,
                    ReasoningEffort = p.ReasoningEffort,
                };

            case MessageEdited ed when snapshot is not null && snapshot.SupersededKind != SupersedeKind.EditResend:
                snapshot.Text = ed.Text;
                snapshot.EditedAt = ed.EditedAt;
                return snapshot;

            case MessageSuperseded s when snapshot is not null:
                if (snapshot.SupersededKind == SupersedeKind.EditResend && s.Kind != SupersedeKind.EditResend)
                    return snapshot;
                snapshot.SupersededAt = s.SupersededAt;
                snapshot.SupersededKind = s.Kind;
                if (s.Kind == SupersedeKind.EditResend)
                    snapshot.Text = "";
                return snapshot;

            case MessageDeleted:
                return null;

            case MessageReactionAdded a when snapshot is not null:
                snapshot.Reactions ??= [];
                if (!snapshot.Reactions.Any(r => Matches(r, a.Emoji, a.ReactorKind, a.ReactorId)))
                    snapshot.Reactions.Add(new MessageReaction(a.Emoji, a.ReactorKind, a.ReactorId, a.At));
                return snapshot;

            case MessageReactionRemoved r when snapshot is not null:
                if (snapshot.Reactions is not null)
                {
                    snapshot.Reactions.RemoveAll(existing => Matches(existing, r.Emoji, r.ReactorKind, r.ReactorId));
                    if (snapshot.Reactions.Count == 0)
                        snapshot.Reactions = null;
                }
                return snapshot;

            default:
                return snapshot;
        }
    }

    private static bool Matches(MessageReaction r, string emoji, AuthorKind kind, string reactorId)
    {
        if (!string.Equals(r.Emoji, emoji, StringComparison.Ordinal)) return false;
        if (r.ReactorKind != kind) return false;
        var comparison = kind == AuthorKind.Person ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(r.ReactorId, reactorId, comparison);
    }

    /// <summary>
    /// The scope as <see cref="Meshstead.Scope.ToString"/> spells it when it parses (the reader's SQL
    /// pre-filter matches that spelling exactly); an unparseable scope is kept as written and stays
    /// visible to nobody.
    /// </summary>
    public static string Canonical(string scope) =>
        Meshstead.Scope.TryParse(scope, out var parsed) ? parsed.ToString() : scope;
}
