using System.Text;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record ThreadSearchHitView(
    Guid ThreadId,
    Guid RoomId,
    string RoomName,
    RoomKind RoomKind,
    string Title,
    DateTimeOffset LastActivityAt);

public sealed record MessageSearchHitView(
    Guid MessageId,
    Guid ThreadId,
    Guid RoomId,
    string RoomName,
    RoomKind RoomKind,
    string ThreadTitle,
    AuthorKind AuthorKind,
    string AuthorId,
    string AuthorName,
    string Snippet,
    DateTimeOffset At);

public sealed record ChatSearchResponse(
    IReadOnlyList<ThreadSearchHitView> Threads,
    IReadOnlyList<MessageSearchHitView> Messages);

public static class SearchChatEndpoint
{
    private const int MaxThreadHits = 10;
    private const int SnippetLength = 200;

    /// <summary>
    /// Searches open thread titles and visible non-off-record messages across live rooms the caller belongs to.
    /// </summary>
    [WolverineGet("/api/chat/search")]
    public static async Task<ChatSearchResponse> Get(
        [NotBody] Person caller,
        IQuerySession session,
        IConversationReader reader,
        IOrgSnapshotSource snapshots,
        CancellationToken ct,
        string? q = null,
        Guid? roomId = null,
        Guid? threadId = null,
        int limit = 20)
    {
        var trimmed = q?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Length < 2)
            return new ChatSearchResponse([], []);

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var callerId = new PersonId(caller.Id);
        var allowedRoomIds = org.RoomMembers
            .Where(kv => kv.Value.Contains(callerId))
            .Select(kv => kv.Key.Value)
            .Where(id => roomId is not { } onlyRoom || id == onlyRoom)
            .ToArray();
        if (allowedRoomIds.Length == 0)
            return new ChatSearchResponse([], []);

        var batch = session.CreateBatchQuery();
        var roomsRead = batch.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.Id.IsOneOf(allowedRoomIds) && r.DeletingAt == null)
            .ToList();
        var threadsQuery = batch.Query<ConversationThread>()
            .Where(t => t.OrgId == caller.OrgId && t.ClosedAt == null && t.RoomId.IsOneOf(allowedRoomIds));
        if (threadId is { } onlyThread)
            threadsQuery = threadsQuery.Where(t => t.Id == onlyThread);
        var threadsRead = threadsQuery.ToList();
        var hiddenRead = batch.Query<HiddenThread>()
            .Where(h => h.PersonId == caller.Id)
            .Select(h => h.ThreadId)
            .ToList();
        var peopleRead = batch.Query<Person>()
            .Where(p => p.OrgId == caller.OrgId)
            .ToList();
        var agentsRead = batch.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId)
            .ToList();
        await batch.Execute(ct);

        var liveRooms = (await roomsRead).ToDictionary(r => r.Id);
        if (liveRooms.Count == 0)
            return new ChatSearchResponse([], []);

        var hiddenThreadIds = (await hiddenRead).ToHashSet();
        var people = (await peopleRead).ToDictionary(p => p.Id, p => p.DisplayName);
        var agents = (await agentsRead).ToDictionary(a => a.Id, a => a.DisplayName, StringComparer.Ordinal);
        var authorNames = new AuthorNames(people, agents);

        var roomNames = liveRooms.Values.ToDictionary(
            r => r.Id,
            r => ResolveRoomName(r, caller.Id, people, agents));

        var threadHits = (await threadsRead)
            .Where(t => liveRooms.ContainsKey(t.RoomId)
                && !hiddenThreadIds.Contains(t.Id)
                && t.Title.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(t => t.LastMessageAt ?? t.StartedAt)
            .Take(MaxThreadHits)
            .Select(t =>
            {
                var room = liveRooms[t.RoomId];
                return new ThreadSearchHitView(
                    t.Id,
                    t.RoomId,
                    roomNames[t.RoomId],
                    room.Kind,
                    t.Title,
                    t.LastMessageAt ?? t.StartedAt);
            })
            .ToList();

        var searchHits = await reader.SearchAsync(
            new ConversationSearchOptions(
                [trimmed],
                OnlyRoomId: roomId,
                OnlyThreadId: threadId,
                Limit: Math.Clamp(limit, 1, 20),
                ContextMessages: 0),
            new HashSet<PersonId> { callerId },
            org,
            ct);

        var messageHits = searchHits
            .Where(h => !hiddenThreadIds.Contains(h.Message.ThreadId))
            .Select(h => new MessageSearchHitView(
                h.Message.Id,
                h.Message.ThreadId,
                h.Message.RoomId,
                roomNames.GetValueOrDefault(h.Message.RoomId, h.RoomName),
                h.RoomKind,
                h.ThreadTitle,
                h.Message.AuthorKind,
                h.Message.AuthorId,
                authorNames.For(h.Message),
                BuildSnippet(h.Message.Text, trimmed),
                h.Message.At))
            .ToList();

        return new ChatSearchResponse(threadHits, messageHits);
    }

    private static string ResolveRoomName(
        Room room,
        Guid callerId,
        Dictionary<Guid, string> people,
        Dictionary<string, string> agents)
    {
        if (room.Kind == RoomKind.Direct)
        {
            var otherId = room.People.FirstOrDefault(p => p != callerId);
            if (otherId != Guid.Empty && people.TryGetValue(otherId, out var otherName))
                return otherName;
        }
        else if (room.Kind == RoomKind.Private && room.Agents.Count == 1
            && agents.TryGetValue(room.Agents[0], out var agentName)
            && !string.IsNullOrWhiteSpace(agentName))
        {
            return agentName;
        }

        return room.Name;
    }

    private static string BuildSnippet(string? text, string query)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        var normalized = CollapseWhitespace(text);
        if (normalized.Length <= SnippetLength) return normalized;

        var matchIndex = FindFirstMatchIndex(normalized, query);
        if (matchIndex < 0)
            return normalized[..(SnippetLength - 1)].TrimEnd() + "…";

        var half = SnippetLength / 2;
        var start = Math.Max(0, matchIndex - half);
        var end = Math.Min(normalized.Length, start + SnippetLength);
        if (end == normalized.Length)
            start = Math.Max(0, end - SnippetLength);

        var slice = normalized[start..end].Trim();
        if (start > 0) slice = "…" + slice;
        if (end < normalized.Length) slice += "…";
        return slice;
    }

    private static int FindFirstMatchIndex(string text, string query)
    {
        var exact = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (exact >= 0) return exact;

        var earliest = -1;
        foreach (var word in query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = text.IndexOf(word, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0 && (earliest < 0 || idx < earliest))
                earliest = idx;
        }

        return earliest;
    }

    private static string CollapseWhitespace(string text)
    {
        var sb = new StringBuilder(text.Length);
        var inWhitespace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0 && !inWhitespace)
                {
                    sb.Append(' ');
                    inWhitespace = true;
                }
            }
            else
            {
                sb.Append(ch);
                inWhitespace = false;
            }
        }

        if (sb.Length > 0 && sb[^1] == ' ')
            sb.Length--;

        return sb.ToString();
    }
}
