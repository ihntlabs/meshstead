using Marten;
using Meshstead.Addressing;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Lifecycle;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ListThreadsEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue with the room
    /// for someone in it, otherwise a 404 problem with the fixed RFC body. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, Room?)> LoadAsync(Guid roomId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberAsync(roomId, caller, ct);

    /// <summary>
    /// The room's open chats, newest first. The caller's hidden chats are left out; <c>?hidden=true</c> answers only those. A 404
    /// problem (from <see cref="LoadAsync"/>) unless the caller is in the room.
    /// </summary>
    [WolverineGet("/api/rooms/{roomId}/threads")]
    public static async Task<IReadOnlyList<ThreadView>> Get(Guid roomId, [NotBody] Room room, [NotBody] Person caller, IQuerySession session,
        EngagementSettings engagement, TimeProvider clock, CancellationToken ct, bool hidden = false)
    {
        var now = clock.GetUtcNow();
        var batch = session.CreateBatchQuery();
        // A closed chat is being deleted: it is gone to everyone.
        var threadsRead = batch.Query<ConversationThread>()
            .Where(t => t.RoomId == roomId && t.ClosedAt == null)
            .ToList();
        // Hiding is per person: only the caller's own preferences keep a chat out of the list.
        var hiddenRead = batch.Query<HiddenThread>()
            .Where(h => h.PersonId == caller.Id)
            .Select(h => h.ThreadId)
            .ToList();
        var cursorsRead = batch.Query<ThreadReadCursor>()
            .Where(c => c.PersonId == caller.Id && c.RoomId == roomId)
            .ToList();
        var prefsRead = batch.Query<ThreadNotificationPref>()
            .Where(p => p.PersonId == caller.Id && p.RoomId == roomId)
            .ToList();
        var chatOrgRead = batch.Load<PersonChatOrganization>(caller.Id);
        await batch.Execute(ct);
        var threads = (await threadsRead)
            .OrderByDescending(t => t.LastMessageAt ?? t.StartedAt)
            .ToList();
        var openById = threads.ToDictionary(t => t.Id);
        var hiddenSet = (await hiddenRead).ToHashSet();
        var cursors = (await cursorsRead).ToDictionary(c => c.ThreadId);
        var prefs = (await prefsRead).ToDictionary(p => p.ThreadId);
        var chatOrg = await chatOrgRead;
        var roomMembers = room.People.ToHashSet();
        var views = new List<ThreadView>(threads.Count);
        foreach (var t in threads)
        {
            if (hidden != hiddenSet.Contains(t.Id)) continue;
            var yolo = t.YoloUntil
                .Where(kv => kv.Value > now && roomMembers.Contains(kv.Key))
                .OrderBy(kv => kv.Value)
                .ThenBy(kv => kv.Key)
                .Select(kv => new ActiveYolo(kv.Key, kv.Value))
                .ToList();
            cursors.TryGetValue(t.Id, out var cursor);
            var hasUnread = ThreadReadCursor.IsUnread(t, cursor);
            var (level, mutedUntil) = prefs.TryGetValue(t.Id, out var pref)
                ? pref.EffectiveAt(now)
                : (NotificationLevel.All, (DateTimeOffset?)null);
            var promptCache = t.PromptCache.Values
                .Where(c => c.WarmUntil > now)
                .OrderByDescending(c => c.WarmUntil)
                .ThenBy(c => c.Agent, StringComparer.Ordinal)
                .Select(c => new PromptCacheEntryView(
                    c.Agent,
                    c.Tier,
                    c.TtlSeconds,
                    c.WarmUntil,
                    Math.Max(0, (c.WarmUntil - now).TotalSeconds),
                    c.Provider,
                    c.Model,
                    c.LastCacheCreationTokens,
                    c.LastCacheReadTokens))
                .ToList();
            var isMain = CallerLiveThreads.IsMainThread(room, t.Id);
            var canDelete = !isMain && ThreadDeleteAuthority.CanDelete(caller, room, await ThreadStarter.OfAsync(session, t, ct));
            DateTimeOffset? pinnedAt = !isMain && chatOrg is not null && chatOrg.PinnedThreads.TryGetValue(t.Id, out var pAt) ? pAt : null;
            var branchedFromTitle = t.BranchedFromThreadId is { } parentId
                && !hiddenSet.Contains(parentId)
                && openById.TryGetValue(parentId, out var openParent)
                    ? openParent.Title
                    : t.BranchedFromTitle;
            var branches = t.Branches
                .Where(b => openById.ContainsKey(b.BranchThreadId) && !hiddenSet.Contains(b.BranchThreadId))
                .Select(b => new ThreadBranchView(b.BranchThreadId, openById[b.BranchThreadId].Title, b.SourceMessageId, b.At))
                .ToList();
            views.Add(new ThreadView(t.Id, t.Title, t.StartedAt, ListeningView.For(t, room, engagement, now),
                canDelete, t.OffRecord, yolo,
                t.LastMessageAt, hasUnread, level, mutedUntil, isMain,
                promptCache.Count > 0 ? promptCache : null,
                t.ContinuedFromThreadId, t.ContinuedFromTitle,
                t.ContinuedToThreadId, t.ContinuedToTitle,
                t.CompactionCount,
                t.BranchedFromThreadId, branchedFromTitle, t.BranchedFromMessageId,
                branches.Count > 0 ? branches : null,
                pinnedAt));
        }
        return views;
    }
}
