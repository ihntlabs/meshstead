using JasperFx.Events;
using Marten.Events.Projections;

namespace Porchlight.Rooms;

/// <summary>Inline: one <see cref="MessageRecord"/> per <see cref="MessagePosted"/>.</summary>
public sealed partial class MessageRecordProjection : EventProjection
{
    public MessageRecord Create(IEvent<MessagePosted> e) => new()
    {
        Id = e.Data.MessageId,
        ThreadId = e.Data.ThreadId,
        RoomId = e.Data.RoomId,
        CircleId = e.Data.CircleId,
        AuthorKind = e.Data.AuthorKind,
        AuthorId = e.Data.AuthorId,
        Text = e.Data.Text,
        Scope = e.Data.Scope,
        Tags = [.. e.Data.Tags],
        SharedWith = [.. e.Data.SharedWith],
        GuestVisible = e.Data.GuestVisible,
        At = e.Data.At,
        TurnId = e.Data.TurnId,
        InReplyTo = e.Data.InReplyTo,
        Version = e.Version,
    };
}
