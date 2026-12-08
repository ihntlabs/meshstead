using JasperFx.Events;
using Marten;
using Marten.Events.Projections;
using Marten.Patching;

namespace Meshstead.Rooms;

/// <summary>Inline: one <see cref="MessageRecord"/> per <see cref="MessagePosted"/>.</summary>
public sealed partial class MessageRecordProjection : EventProjection
{
    public MessageRecord Create(IEvent<MessagePosted> e) => new()
    {
        Id = e.Data.MessageId,
        ThreadId = e.Data.ThreadId,
        RoomId = e.Data.RoomId,
        OrgId = e.Data.OrgId,
        AuthorKind = e.Data.AuthorKind,
        AuthorId = e.Data.AuthorId,
        Text = e.Data.Text,
        Scope = Canonical(e.Data.Scope),
        At = e.Data.At,
        TurnId = e.Data.TurnId,
        InReplyTo = e.Data.InReplyTo,
        Job = e.Data.Job,
        Process = e.Data.Process,
        Subagent = e.Data.Subagent,
        Version = e.Version,
        OffRecord = e.Data.OffRecord,
        Fallback = e.Data.Fallback,
        Attachments = e.Data.Attachments,
        BoardCardId = e.Data.BoardCardId,
        ActsFor = e.Data.ActsFor,
        AgentHop = e.Data.AgentHop,
    };

    /// <summary>Updates the stored message text and edit timestamp when an author edits their message.</summary>
    public void Project(IEvent<MessageEdited> e, IDocumentOperations ops)
    {
        ops.Patch<MessageRecord>(e.Data.MessageId)
            .Set(x => x.Text, e.Data.Text)
            .Set(x => x.EditedAt, e.Data.EditedAt);
    }

    /// <summary>Removes the stored message completely when deleted by its author or an org admin.</summary>
    public void Project(IEvent<MessageDeleted> e, IDocumentOperations ops) =>
        ops.Delete<MessageRecord>(e.Data.MessageId);

    /// <summary>
    /// The scope as <see cref="Meshstead.Scope.ToString"/> spells it when it parses (the reader's SQL
    /// pre-filter matches that spelling exactly); an unparseable scope is kept as written and stays
    /// visible to nobody.
    /// </summary>
    public static string Canonical(string scope) =>
        Meshstead.Scope.TryParse(scope, out var parsed) ? parsed.ToString() : scope;
}
