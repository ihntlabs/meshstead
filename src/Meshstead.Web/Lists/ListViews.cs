using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;

namespace Meshstead.Web.Lists;

public sealed record SharedListSummaryView(
    Guid Id,
    string Name,
    string ScopeKind,
    Guid? RoomId,
    string? RoomName,
    bool RoomArchived,
    int TotalCount,
    int DoneCount,
    DateTimeOffset UpdatedAt);

public sealed record SharedListItemView(
    Guid Id,
    string Text,
    bool Done,
    DateTimeOffset AddedAt,
    Guid AddedBy,
    string AddedByName);

public sealed record SharedListDetailView(
    Guid Id,
    string Name,
    string ScopeKind,
    Guid? RoomId,
    string? RoomName,
    bool RoomArchived,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<SharedListItemView> Items);

internal static class ListViewSupport
{
    public static (string ScopeKind, Guid? RoomId) ParseScope(SharedList list)
    {
        var scope = ListStore.ScopeOf(list);
        return scope.Kind == ScopeKind.Room && Guid.TryParse(scope.Id, out var roomId)
            ? ("room", roomId)
            : ("person", null);
    }

    public static SharedListSummaryView ToSummary(SharedList list, IReadOnlyDictionary<Guid, Room> rooms)
    {
        var (kind, roomId) = ParseScope(list);
        var room = roomId is { } rid && rooms.TryGetValue(rid, out var r) && !r.Gone ? r : null;
        return new SharedListSummaryView(
            list.Id,
            list.Name,
            kind,
            roomId,
            room?.Name,
            room?.Archived ?? false,
            list.Items.Count,
            list.Items.Count(i => i.Done),
            list.UpdatedAt);
    }

    public static async Task<SharedListDetailView> ToDetailAsync(
        SharedList list,
        IQuerySession session,
        CancellationToken ct)
    {
        var (kind, roomId) = ParseScope(list);
        Room? room = null;
        if (roomId is { } rid)
        {
            var loaded = await session.LoadAsync<Room>(rid, ct);
            if (loaded is { Gone: false }) room = loaded;
        }

        var authorIds = list.Items.Select(i => i.AddedBy).Where(id => id != Guid.Empty).Distinct().ToArray();
        var authors = authorIds.Length > 0
            ? (await session.LoadManyAsync<Person>(ct, authorIds)).ToDictionary(p => p.Id, p => p.DisplayName)
            : new Dictionary<Guid, string>();

        return ToDetail(list, kind, roomId, room, authors);
    }

    public static SharedListDetailView ToDetail(
        SharedList list,
        Room? room,
        IReadOnlyDictionary<Guid, string> authors)
    {
        var (kind, roomId) = ParseScope(list);
        return ToDetail(list, kind, roomId, room, authors);
    }

    private static SharedListDetailView ToDetail(
        SharedList list,
        string kind,
        Guid? roomId,
        Room? room,
        IReadOnlyDictionary<Guid, string> authors)
    {
        var items = list.Items
            .Select(i => new SharedListItemView(
                i.Id,
                i.Text,
                i.Done,
                i.AddedAt,
                i.AddedBy,
                authors.GetValueOrDefault(i.AddedBy, "Someone")))
            .ToList();

        return new SharedListDetailView(
            list.Id,
            list.Name,
            kind,
            roomId,
            room?.Name,
            room?.Archived ?? false,
            list.UpdatedAt,
            items);
    }
}
