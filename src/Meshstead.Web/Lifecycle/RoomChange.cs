using Marten;
using Meshstead.Rooms;
using Wolverine.Marten;

namespace Meshstead.Web.Lifecycle;

/// <summary>
/// One change to a room, returned by an endpoint and executed by Wolverine in the session that loaded the room: the room
/// document, then each <see cref="RoomAudit"/> and <see cref="RoomNotice"/> it leaves, saved in the endpoint's one commit.
/// The room is stored (<see cref="Of"/>) in the session that loaded it, and that is what keeps the optimistic version check:
/// a stale save still fails. <see cref="NoteOnly"/> leaves the room document as it is.
/// </summary>
public sealed class RoomChange : IMartenOp
{
    private readonly List<RoomAudit> _audits = [];
    private readonly List<RoomNotice> _notices = [];

    private readonly bool _stores;

    private RoomChange(Room room, bool isNew, bool stores = true)
    {
        Room = room;
        IsNew = isNew;
        _stores = stores;
    }

    /// <summary>A change to a room that exists: <see cref="IDocumentSession.Store{T}(T[])"/>.</summary>
    public static RoomChange Of(Room room) => new(room, isNew: false);

    /// <summary>A change to a room that writes neither an audit entry nor a room notice (e.g. private 1:1 settings).</summary>
    public static RoomChange Quiet(Room room) => new(room, isNew: false);

    /// <summary>A room that is being created: <see cref="IDocumentSession.Insert{T}(T[])"/>, which fails if it exists.</summary>
    public static RoomChange Created(Room room) => new(room, isNew: true);

    /// <summary>Something that happened to a room and changes nothing in it: only the records, so no one else's change can fail it.</summary>
    public static RoomChange NoteOnly(Room room) => new(room, isNew: false, stores: false);

    public Room Room { get; }
    public bool IsNew { get; }
    public IReadOnlyList<RoomAudit> Audits => _audits;
    public IReadOnlyList<RoomNotice> Notices => _notices;

    /// <summary>Adds what <see cref="RoomRecords.For"/> builds for this change: an audit, and a notice for the announced kinds.</summary>
    public RoomChange Noted(RoomEventKind kind, Guid actor, Guid? subject, DateTimeOffset at, int? retentionDays = null)
    {
        var (audit, notice) = RoomRecords.For(Room, kind, actor, subject, at, retentionDays);
        _audits.Add(audit);
        if (notice is not null) _notices.Add(notice);
        return this;
    }

    /// <summary>Adds only a member-visible <see cref="RoomNotice"/> without writing an admin <see cref="RoomAudit"/> (preserves DM privacy).</summary>
    public RoomChange AnnouncedOnly(RoomEventKind kind, Guid actor, Guid? subject, DateTimeOffset at, int? retentionDays = null)
    {
        _notices.Add(new RoomNotice
        {
            Id = Guid.NewGuid(),
            RoomId = Room.Id,
            At = at,
            Kind = kind,
            Actor = actor,
            Subject = subject,
            RetentionDays = retentionDays,
        });
        return this;
    }

    public void Execute(IDocumentSession session)
    {
        if (IsNew) session.Insert(Room);
        else if (_stores) session.Store(Room);
        foreach (var audit in _audits) session.Insert(audit);
        foreach (var notice in _notices) session.Insert(notice);
    }
}
