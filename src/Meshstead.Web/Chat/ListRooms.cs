using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ListRoomsEndpoint
{
    /// <summary>The rooms the caller is in, by name. The caller is the caller middleware's (<c>[NotBody] Person caller</c>).</summary>
    [WolverineGet("/api/rooms")]
    public static async Task<IReadOnlyList<RoomView>> Get([NotBody] Person caller, IQuerySession session, TimeProvider clock, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var batch = session.CreateBatchQuery();
        var roomsRead = batch.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.People.Contains(caller.Id) && r.DeletingAt == null)
            .OrderBy(r => r.Name)
            .ToList();
        var threadsRead = batch.Query<ConversationThread>()
            .Where(t => t.OrgId == caller.OrgId && t.ClosedAt == null)
            .ToList();
        var cursorsRead = batch.Query<ThreadReadCursor>()
            .Where(c => c.PersonId == caller.Id)
            .ToList();
        var hiddenRead = batch.Query<HiddenThread>()
            .Where(h => h.PersonId == caller.Id)
            .Select(h => h.ThreadId)
            .ToList();
        var prefsRead = batch.Query<RoomNotificationPref>()
            .Where(p => p.PersonId == caller.Id)
            .ToList();
        var peopleRead = batch.Query<Person>()
            .Where(p => p.OrgId == caller.OrgId)
            .ToList();
        var agentsRead = batch.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId)
            .ToList();
        var chatOrgRead = batch.Load<PersonChatOrganization>(caller.Id);
        await batch.Execute(ct);

        var rooms = await roomsRead;
        var threads = await threadsRead;
        var cursors = (await cursorsRead).ToDictionary(c => c.ThreadId);
        var hidden = (await hiddenRead).ToHashSet();
        var prefs = (await prefsRead).ToDictionary(p => p.RoomId);
        var people = (await peopleRead).ToDictionary(p => p.Id, p => p.DisplayName);
        var agents = (await agentsRead).ToDictionary(a => a.Id, a => a.DisplayName, StringComparer.Ordinal);
        var chatOrg = await chatOrgRead;
        var foldersById = chatOrg?.Folders.ToDictionary(f => f.Id, f => f.Name) ?? [];

        var unreadByRoom = new Dictionary<Guid, int>();
        var lastActivityByRoom = new Dictionary<Guid, DateTimeOffset>();
        foreach (var thread in threads)
        {
            if (hidden.Contains(thread.Id)) continue;
            var activityAt = thread.LastMessageAt ?? thread.StartedAt;
            if (!lastActivityByRoom.TryGetValue(thread.RoomId, out var existing) || activityAt > existing)
                lastActivityByRoom[thread.RoomId] = activityAt;
            cursors.TryGetValue(thread.Id, out var cursor);
            if (ThreadReadCursor.IsUnread(thread, cursor))
                unreadByRoom[thread.RoomId] = unreadByRoom.GetValueOrDefault(thread.RoomId) + 1;
        }

        return rooms.Select(r =>
        {
            string? displayName = null;
            if (r.Kind == RoomKind.Direct)
            {
                var otherId = r.People.FirstOrDefault(p => p != caller.Id);
                if (otherId != Guid.Empty && people.TryGetValue(otherId, out var otherName))
                    displayName = otherName;
            }
            else if (r.Kind == RoomKind.Private && r.Agents.Count == 1
                && agents.TryGetValue(r.Agents[0], out var agentName)
                && !string.IsNullOrWhiteSpace(agentName))
            {
                displayName = agentName;
            }
            var unreadCount = unreadByRoom.GetValueOrDefault(r.Id);
            var (level, mutedUntil) = prefs.TryGetValue(r.Id, out var pref)
                ? pref.EffectiveAt(now)
                : (NotificationLevel.All, (DateTimeOffset?)null);
            DateTimeOffset? lastActivityAt = lastActivityByRoom.TryGetValue(r.Id, out var ts) ? ts : null;
            DateTimeOffset? pinnedAt = chatOrg is not null && chatOrg.PinnedRooms.TryGetValue(r.Id, out var pAt) ? pAt : null;
            Guid? folderId = null;
            string? folderName = null;
            if (chatOrg is not null
                && chatOrg.RoomFolders.TryGetValue(r.Id, out var fId)
                && foldersById.TryGetValue(fId, out var fName))
            {
                folderId = fId;
                folderName = fName;
            }
            return RoomView.For(r, caller, displayName, unreadCount, level, mutedUntil, lastActivityAt, pinnedAt, folderId, folderName);
        })
        .OrderByDescending(v => v.LastActivityAt.HasValue)
        .ThenByDescending(v => v.LastActivityAt)
        .ThenBy(v => v.Name, StringComparer.Ordinal)
        .ToList();
    }
}
