using System.Text;
using Marten;
using Meshstead.Addressing;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record PreviewShareExcerptRequest(IReadOnlyList<Guid>? MessageIds = null);

public sealed record ShareTargetRoomView(Guid Id, string Name, bool OpenToOrg);

public sealed record ShareExcerptPreviewResponse(
    string SuggestedTitle,
    string Excerpt,
    int MessageCount,
    bool Truncated,
    IReadOnlyList<ShareTargetRoomView> TargetRooms);

public sealed record ShareExcerptRequest(
    Guid TargetRoomId,
    Guid? TargetThreadId = null,
    string? Title = null,
    string? Excerpt = null);

public sealed record ShareExcerptResponse(Guid RoomId, Guid ThreadId, Guid MessageId);

public sealed record SharePreviewScene(
    ConversationThread SourceThread,
    Room SourceRoom,
    IReadOnlyList<MessageRecord> SelectedMessages,
    IReadOnlyList<ShareTargetRoomView> TargetRooms,
    AuthorNames Names);

public static class PreviewShareExcerptEndpoint
{
    public const int MaxPreviewExcerptChars = 4_000;
    public const string PrivateOnlyTitle = "Only private chat messages can be shared as excerpts to a shared room.";
    public const string NoMessagesTitle = "Select at least one visible message to preview.";

    public static async Task<(ProblemDetails, SharePreviewScene?)> LoadAsync(
        Guid threadId,
        PreviewShareExcerptRequest? cmd,
        [NotBody] Person caller,
        IQuerySession session,
        IConversationReader reader,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, thread, room) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (thread is null || room is null) return (problem, null);

        if (room.Kind != RoomKind.Private)
            return (Refusals.BadRequest(PrivateOnlyTitle), null);

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var records = await reader.ReadAsync(new ThreadId(threadId), new HashSet<PersonId> { new(caller.Id) }, org, 200, ct);
        var byId = records.ToDictionary(r => r.Id);

        List<MessageRecord> selected;
        if (cmd?.MessageIds is { Count: > 0 } ids)
        {
            selected = new List<MessageRecord>(ids.Count);
            foreach (var id in ids.Distinct())
            {
                if (!byId.TryGetValue(id, out var msg))
                    return (Refusals.NotFound(), null);
                selected.Add(msg);
            }
            selected = [.. selected.OrderBy(m => m.At).ThenBy(m => m.Version)];
        }
        else
        {
            selected = records.Count > 0 ? [records[^1]] : [];
        }

        if (selected.Count == 0)
            return (Refusals.BadRequest(NoMessagesTitle), null);

        var targetRooms = (await session.Query<Room>()
                .Where(r => r.OrgId == caller.OrgId && r.Kind == RoomKind.Shared && r.DeletingAt == null && r.ArchivedAt == null && r.People.Contains(caller.Id))
                .OrderBy(r => r.Name)
                .ToListAsync(ct))
            .Select(r => new ShareTargetRoomView(r.Id, r.Name, r.OpenToOrg))
            .ToList();

        var names = await AuthorNames.LoadAsync(session, caller.OrgId, ct);
        return (WolverineContinue.NoProblems, new SharePreviewScene(thread, room, selected, targetRooms, names));
    }

    [WolverinePost("/api/threads/{threadId}/share/preview")]
    public static ShareExcerptPreviewResponse Post(
        PreviewShareExcerptRequest? _,
        [NotBody] SharePreviewScene scene)
    {
        var blocks = new List<string>(scene.SelectedMessages.Count);
        foreach (var msg in scene.SelectedMessages)
        {
            var author = scene.Names.For(msg);
            var quotedLines = (msg.Text ?? string.Empty)
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Split('\n')
                .Select(l => $"> {l}");
            blocks.Add($"**{author}**\n{string.Join("\n", quotedLines)}");
        }

        var full = string.Join("\n\n", blocks).Trim();
        var truncated = full.Length > MaxPreviewExcerptChars;
        var excerpt = truncated ? full[..(MaxPreviewExcerptChars - 1)].TrimEnd() + "…" : full;

        var rawTitle = string.IsNullOrWhiteSpace(scene.SourceThread.Title) || scene.SourceThread.Title == StartThreadEndpoint.DefaultTitle
            ? $"Excerpt from {scene.SourceRoom.Name}"
            : $"Excerpt: {scene.SourceThread.Title.Trim()}";
        var suggestedTitle = rawTitle.Length > Messages.MaxTitleLength
            ? rawTitle[..Messages.MaxTitleLength].TrimEnd()
            : rawTitle;

        return new ShareExcerptPreviewResponse(
            suggestedTitle,
            excerpt,
            scene.SelectedMessages.Count,
            truncated,
            scene.TargetRooms);
    }
}

public sealed record ShareCommitScene(
    Room SourceRoom,
    Room TargetRoom,
    ConversationThread? TargetThread)
{
    public static ShareCommitScene Empty { get; } = new(null!, null!, null);
}

public static class ShareExcerptEndpoint
{
    public const string SharedTargetOnlyTitle = "Choose a shared room to share an excerpt into.";

    public static async Task<(ProblemDetails, ShareCommitScene)> LoadAsync(
        Guid threadId,
        ShareExcerptRequest? cmd,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var (srcProblem, srcThread, srcRoom) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (srcThread is null || srcRoom is null) return (srcProblem, ShareCommitScene.Empty);
        if (cmd is null || cmd.TargetRoomId == Guid.Empty)
            return (Refusals.BadRequest(SharedTargetOnlyTitle), ShareCommitScene.Empty);

        var (dstProblem, dstRoom) = await session.MemberAsync(cmd.TargetRoomId, caller, ct);
        if (dstRoom is null) return (dstProblem, ShareCommitScene.Empty);

        ConversationThread? targetThread = null;
        if (cmd.TargetThreadId is { } targetTid)
        {
            targetThread = await session.LoadAsync<ConversationThread>(targetTid, ct);
            if (targetThread is null || targetThread.Closed || targetThread.RoomId != dstRoom.Id)
                return (Refusals.NotFound(), ShareCommitScene.Empty);
        }

        return (WolverineContinue.NoProblems, new ShareCommitScene(srcRoom, dstRoom, targetThread));
    }

    public static ProblemDetails Validate(ShareExcerptRequest cmd, [NotBody] ShareCommitScene scene)
    {
        if (scene.SourceRoom.Kind != RoomKind.Private)
            return Refusals.BadRequest(PreviewShareExcerptEndpoint.PrivateOnlyTitle);
        if (scene.TargetRoom.Kind != RoomKind.Shared)
            return Refusals.BadRequest(SharedTargetOnlyTitle);
        if (scene.TargetRoom.Archived)
            return Refusals.Conflict(RoomAccess.ArchivedTitle);

        var excerpt = cmd.Excerpt?.Trim();
        if (string.IsNullOrEmpty(excerpt) || excerpt.Length > Messages.MaxLength)
            return Refusals.BadRequest(PostMessageEndpoint.TextTitle);

        if (cmd.TargetThreadId is null)
        {
            var title = string.IsNullOrWhiteSpace(cmd.Title) ? "Shared excerpt" : cmd.Title.Trim();
            if (title.Length > Messages.MaxTitleLength)
                return Refusals.BadRequest(StartThreadEndpoint.TitleLengthTitle);
        }

        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/threads/{threadId}/share")]
    public static async Task<(IResult, OutgoingMessages)> Post(
        ShareExcerptRequest cmd,
        [NotBody] ShareCommitScene scene,
        [NotBody] Person caller,
        IDocumentSession session,
        TimeProvider clock,
        EngagementSettings engagement,
        CancellationToken ct)
    {
        var excerpt = cmd.Excerpt!.Trim();
        var targetRoom = scene.TargetRoom;

        if (cmd.TargetThreadId is { } existingTid)
        {
            var (messageId, cascade, _) = await ThreadPosting.PostAsync(
                session, targetRoom, existingTid, caller, excerpt, clock, engagement, ct);
            if (messageId is null)
                return (TypedResults.Problem(Refusals.NotFound()), []);
            return (TypedResults.Accepted($"/api/threads/{existingTid}/messages", new ShareExcerptResponse(targetRoom.Id, existingTid, messageId.Value)), cascade);
        }

        var newThreadId = Guid.NewGuid();
        var title = string.IsNullOrWhiteSpace(cmd.Title) ? "Shared excerpt" : cmd.Title.Trim();
        var events = new List<object>
        {
            new ThreadStarted(newThreadId, targetRoom.Id, targetRoom.OrgId, title, caller.Id),
        };
        var names = await AuthorNames.LoadAsync(session, targetRoom.OrgId, ct);
        var (msgId, postCascade, _) = ThreadPosting.AppendPost(
            events, thread: null, newThreadId, targetRoom, caller, excerpt, names, clock.GetUtcNow(), engagement);
        session.Events.StartStream<ConversationThread>(newThreadId, events);

        return (TypedResults.Created($"/api/threads/{newThreadId}/messages", new ShareExcerptResponse(targetRoom.Id, newThreadId, msgId)), postCascade);
    }
}
