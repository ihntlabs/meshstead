using Marten;
using Meshstead.Rooms;
using Wolverine.Marten;

namespace Meshstead.Web.Lifecycle;

/// <summary>
/// One change to a room, returned by an endpoint and executed by Wolverine in the session that loaded the room: the room
/// document, then each <see cref="RoomAudit"/> and <see cref="RoomNotice"/> it leaves, saved in the endpoint's one commit.
/// The room is stored (<see cref="Of"/>), not updated, as the endpoints did before: a stale save still fails, because it is
/// the same session that loaded the room that stores it.
/// </summary>
public sealed class RoomChange : IMartenOp
{
    private readonly List<RoomAudit> _audits = [];
    private readonly List<RoomNotice> _notices = [];

    private RoomChange(Room room, bool isNew)
    {
        Room = room;
        IsNew = isNew;
    }

    /// <summary>A change to a room that exists: <see cref="IDocumentSession.Store{T}(T[])"/>.</summary>
    public static RoomChange Of(Room room) => new(room, isNew: false);

    /// <summary>A room that is being created: <see cref="IDocumentSession.Insert{T}(T[])"/>, which fails if it exists.</summary>
    public static RoomChange Created(Room room) => new(room, isNew: true);

    public Room Room { get; }
    public bool IsNew { get; }
    public IReadOnlyList<RoomAudit> Audits => _audits;
    public IReadOnlyList<RoomNotice> Notices => _notices;

    /// <summary>Adds what <see cref="RoomRecords.For"/> builds for this change: an audit, and a notice for the announced kinds.</summary>
    public RoomChange Noted(RoomEventKind kind, Guid actor, Guid? subject, DateTimeOffset at)
    {
        var (audit, notice) = RoomRecords.For(Room, kind, actor, subject, at);
        _audits.Add(audit);
        if (notice is not null) _notices.Add(notice);
        return this;
    }

    public void Execute(IDocumentSession session)
    {
        if (IsNew) session.Insert(Room);
        else session.Store(Room);
        foreach (var audit in _audits) session.Insert(audit);
        foreach (var notice in _notices) session.Insert(notice);
    }
}
