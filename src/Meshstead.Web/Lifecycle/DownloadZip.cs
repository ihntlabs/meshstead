using System.IO.Compression;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;
using Marten;

namespace Meshstead.Web.Lifecycle;

/// <summary>
/// The zip behind "Download everything": what goes in it (<see cref="PlanAsync"/>, which asks only what the requester may see) and
/// how it is written (<see cref="WriteAsync"/>, straight to the response, never stored). Layout: <c>chats/{nn} {title}/{file}</c> for
/// each shared file, <c>lists/{name}.md</c> for a room's lists, and <c>workspace.zip</c>, the sandbox's own zip as one stored entry,
/// which comes first so the sandbox's stream is read as soon as it is open.
/// </summary>
internal static class DownloadZip
{
    public const string WorkspaceEntry = "workspace.zip";
    public const string NotIncludedEntry = "WORKSPACE-NOT-INCLUDED.txt";
    public const string TooLargeText = "The workspace is too large to download here.";
    public const string UnreachedText = "The workspace couldn't be reached.";

    private const int MaxNameChars = ArtifactTitles.MaxLength;

    /// <summary>A user-uploaded chat attachment exported alongside a chat transcript.</summary>
    public sealed record ExportedAttachment(ChatAttachment Attachment, string EntryName);

    /// <summary>A chat and the files, transcript, and posted attachments in it the requester may see, in the chat's order.</summary>
    public sealed record Chat(string Title, IReadOnlyList<ChatArtifact> Files, string? Transcript = null, IReadOnlyList<ExportedAttachment>? Attachments = null);

    /// <summary>
    /// What the zip holds, decided before the response begins. <see cref="Workspaces"/> are the workspaces the requester may read and asked
    /// for, or empty: nothing of them is opened here. <see cref="WriteAsync"/> opens each sandbox zip itself, so a plan whose response never
    /// runs holds no connection to the sandbox.
    /// </summary>
    public sealed record Plan(IReadOnlyList<Chat> Chats, IReadOnlyList<SharedList> Lists, IReadOnlyList<Workspace> Workspaces);

    /// <summary>
    /// A name for one entry inside <paramref name="folder"/>: the title as <see cref="ArtifactTitles.Clean"/> leaves it (no slash, no
    /// control or hidden character), <c>file</c> when nothing or only dots is left, then <paramref name="extension"/> (a shared file's own, see <see cref="ArtifactFileNames.DownloadName"/>) unless the title ends with it, at most 120 characters, the cut made before the extension; a name already in
    /// <paramref name="used"/> for this folder gets <c> (2)</c>, <c> (3)</c>… inside that length, before the extension. The name is added to
    /// <paramref name="used"/> as <c>folder/name</c>. It is one path segment: never a slash, a backslash or <c>..</c>.
    /// </summary>
    public static string EntryName(string folder, string title, ISet<string> used, string? extension = null)
    {
        var name = ArtifactTitles.Clean(title, "file");
        if (name.All(c => c == '.')) name = "file";

        // The file's extension is the end of its name, so a cut and a repeat's number both go before it, never through it.
        var plain = ArtifactFileNames.Normalize(extension);
        var stem = name;
        var tail = "";
        if (plain is not null)
        {
            if (name.EndsWith("." + plain, StringComparison.OrdinalIgnoreCase))
            {
                tail = name[^(plain.Length + 1)..];
                stem = name[..^tail.Length];
            }
            else
            {
                tail = "." + plain;
            }
        }

        string Fit(string text, string suffix)
        {
            var room = MaxNameChars - suffix.Length - tail.Length;
            var cut = text.Length <= room ? text : text[..TextCuts.End(text, room)].TrimEnd();
            return cut + suffix + tail;
        }

        var candidate = Fit(stem, "");
        for (var n = 2; !used.Add($"{folder}/{candidate}"); n++) candidate = Fit(stem, $" ({n})");
        return candidate;
    }

    /// <summary>
    /// Decides the zip for <paramref name="viewer"/>: the files of each chat through <see cref="ChatArtifactStore.ListForViewerAsync"/>, the
    /// room's lists through <see cref="ListStore.InRoomForViewerAsync"/> when <paramref name="listsOf"/> is given, and the
    /// workspaces, when asked for, only if <see cref="Workspaces.ViewerMayRead"/> allows each (a workspace the viewer may
    /// not read is not asked of the sandbox and not mentioned).
    /// </summary>
    public static async Task<Plan> PlanAsync(IReadOnlyList<ConversationThread> chats, RoomId? listsOf, IReadOnlyList<Workspace>? workspaces, PersonId viewer,
        OrgSnapshot org, IQuerySession query, ChatArtifactStore artifacts, IConversationReader reader, Room room, ILogger logger, CancellationToken ct)
    {
        var authors = await AuthorNames.LoadAsync(query, org.Id.Value, ct);
        var folders = new List<Chat>(chats.Count);
        foreach (var chat in chats)
            folders.Add(await PlanThreadAsync(chat, room, viewer, org, authors, query, artifacts, reader, ct));
        var lists = listsOf is { } listRoom ? await ListStore.InRoomForViewerAsync(query, listRoom, viewer, org, ct) : [];

        var readable = workspaces?.Where(w => Workspaces.ViewerMayRead(w, viewer, org)).ToList() ?? [];
        return new Plan(folders, lists, readable);
    }

    /// <summary>
    /// Plans a single thread's exportable transcript, visible non-off-record <see cref="ChatArtifact"/> files, and readable
    /// <see cref="ChatAttachment"/> records for <paramref name="viewer"/>. Shared by room/thread downloads and streaming
    /// personal data export so callers can export one thread at a time without buffering all transcripts in memory.
    /// </summary>
    internal static async Task<Chat> PlanThreadAsync(
        ConversationThread chat,
        Room room,
        PersonId viewer,
        OrgSnapshot org,
        AuthorNames authors,
        IQuerySession query,
        ChatArtifactStore artifacts,
        IConversationReader reader,
        CancellationToken ct)
    {
        var viewerSet = new HashSet<PersonId> { viewer };
        var rawChatFiles = await artifacts.ListForViewerAsync(chat.Id, viewer, org, ct);
        var messages = new List<MessageRecord>();
        var offRecordTurnIds = new HashSet<Guid>();
        var offRecordMessageIds = new HashSet<Guid>();
        long afterVersion = 0;
        while (true)
        {
            var batch = await reader.ReadSinceAsync(new ThreadId(chat.Id), viewerSet, org, afterVersion, MartenConversationReader.MaxLast, ct);
            if (batch.Count == 0) break;
            foreach (var msg in batch)
            {
                if (msg.OffRecord)
                {
                    offRecordMessageIds.Add(msg.Id);
                    if (msg.TurnId is { } tid) offRecordTurnIds.Add(tid);
                }
                else
                {
                    messages.Add(msg);
                }
            }
            if (batch.Count < MartenConversationReader.MaxLast) break;
            afterVersion = batch[^1].Version;
        }

        var chatFiles = await FilterOffRecordArtifactsAsync(query, rawChatFiles, offRecordTurnIds, offRecordMessageIds, chat.SupersededTurns, ct);

        var exportedAttachments = new List<ExportedAttachment>();
        var attachmentsByMessage = new Dictionary<Guid, List<ExportedAttachment>>();
        if (messages.Count > 0)
        {
            var exportedMessageIds = messages.Select(m => m.Id).ToHashSet();
            var postedAttachments = await query.Query<ChatAttachment>()
                .Where(a => a.ThreadId == chat.Id && a.MessageId != null)
                .OrderBy(a => a.CreatedAt)
                .ToListAsync(ct);

            var attachmentNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var att in postedAttachments)
            {
                if (att.MessageId is not { } msgId || !exportedMessageIds.Contains(msgId))
                    continue;
                if (!AttachmentAuthority.CanRead(viewer, att, chat, room, org))
                    continue;

                var entryName = EntryName("attachments", att.FileName, attachmentNames, att.FileExtension);
                var exported = new ExportedAttachment(att, entryName);
                exportedAttachments.Add(exported);
                if (!attachmentsByMessage.TryGetValue(msgId, out var list))
                {
                    list = [];
                    attachmentsByMessage[msgId] = list;
                }
                list.Add(exported);
            }
        }

        string? transcript = null;
        if (messages.Count > 0)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("# ").AppendLine(chat.Title);
            foreach (var msg in messages)
            {
                sb.AppendLine();
                var author = authors.For(msg);
                var timestamp = msg.At.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture);
                var edited = msg.EditedAt is not null ? " (edited)" : "";
                sb.Append("## ").Append(author).Append(" — ").Append(timestamp).AppendLine(edited);
                if (!string.IsNullOrEmpty(msg.Text))
                    sb.AppendLine(msg.Text);
                if (attachmentsByMessage.TryGetValue(msg.Id, out var msgAtts))
                {
                    foreach (var exported in msgAtts)
                        sb.Append("- [").Append(exported.Attachment.FileName).Append("](attachments/").Append(exported.EntryName).AppendLine(")");
                }
            }
            transcript = sb.ToString();
        }

        return new Chat(chat.Title, chatFiles, transcript, exportedAttachments);
    }

    /// <summary>
    /// Excludes any <see cref="ChatArtifact"/> produced during an off-the-record turn (either directly matching an
    /// off-the-record message's <see cref="MessageRecord.TurnId"/> or a <see cref="TurnRecord"/> triggered by an
    /// off-the-record message).
    /// </summary>
    internal static async Task<IReadOnlyList<ChatArtifact>> FilterOffRecordArtifactsAsync(
        IQuerySession query,
        IReadOnlyList<ChatArtifact> artifacts,
        IReadOnlyCollection<Guid> offRecordTurnIds,
        IReadOnlyCollection<Guid> offRecordMessageIds,
        IReadOnlySet<Guid>? supersededTurnIds,
        CancellationToken ct)
    {
        if (artifacts.Count == 0 || (offRecordTurnIds.Count == 0 && offRecordMessageIds.Count == 0 && (supersededTurnIds is null || supersededTurnIds.Count == 0)))
            return artifacts;

        var excludedTurns = new HashSet<Guid>(offRecordTurnIds);
        if (supersededTurnIds is { Count: > 0 })
            excludedTurns.UnionWith(supersededTurnIds);
        if (offRecordMessageIds.Count > 0)
        {
            var offRecordMsgSet = offRecordMessageIds as IReadOnlySet<Guid> ?? offRecordMessageIds.ToHashSet();
            var candidateTurnIds = artifacts
                .Select(a => a.TurnId)
                .Where(id => id != Guid.Empty && !excludedTurns.Contains(id))
                .Distinct()
                .ToArray();
            if (candidateTurnIds.Length > 0)
            {
                var turns = await query.LoadManyAsync<TurnRecord>(ct, candidateTurnIds);
                foreach (var turn in turns)
                {
                    if (offRecordMsgSet.Contains(turn.TriggerMessageId))
                        excludedTurns.Add(turn.Id);
                }
            }
        }

        return excludedTurns.Count == 0
            ? artifacts
            : [.. artifacts.Where(a => !excludedTurns.Contains(a.TurnId))];
    }

    /// <summary>
    /// Writes the zip to <paramref name="output"/> with the async <see cref="ZipArchive"/> API, and returns the ids of the files whose
    /// bytes were not there (left out). For a single workspace, its zip is opened first before a byte is written (<c>workspace.zip</c>,
    /// or <c>WORKSPACE-NOT-INCLUDED.txt</c>); for multiple agents' workspaces in a shared room, each is written as <c>workspaces/{agent}.zip</c>
    /// (or <c>workspaces/{agent}-NOT-INCLUDED.txt</c>). The copy of the sandbox's zip is bound by <paramref name="ct"/> and by
    /// <paramref name="budget"/> (a <see cref="TimeoutException"/>: the sandbox hung). Any failure is thrown with the archive left unfinished:
    /// its end-of-archive record is never written, so what was sent can't be mistaken for a whole zip. The caller aborts the response.
    /// </summary>
    public static async Task<IReadOnlyList<string>> WriteAsync(Plan plan, Stream output, ISandboxClient sandbox, IArtifactFileStore files,
        TimeProvider clock, TimeSpan budget, CancellationToken ct)
    {
        SandboxZip? opened = null;
        string? notIncluded = null;
        if (plan.Workspaces.Count == 1)
        {
            var asked = plan.Workspaces[0];
            try
            {
                opened = await sandbox.ZipAsync(asked.Key, ct);
            }
            catch (WorkspaceTooLargeException)
            {
                notIncluded = TooLargeText;
            }
            catch (SandboxUnavailableException)
            {
                notIncluded = UnreachedText;
            }
        }
        await using var singleWorkspace = opened;
        var archive = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, ct);
        // Neither the archive nor an entry is disposed when something throws: closing them writes the sizes and the central directory,
        // and a download that broke would then look like a whole one.
        var missing = new List<string>();

        if (singleWorkspace is not null) await WriteWorkspaceAsync(archive, singleWorkspace, WorkspaceEntry, clock, budget, ct);
        if (notIncluded is not null) await WriteTextAsync(archive, NotIncludedEntry, notIncluded, ct);
        if (plan.Workspaces.Count > 1)
        {
            foreach (var asked in plan.Workspaces)
            {
                var agent = WorkspaceKey.AgentOf(asked.Key) ?? "workspace";
                try
                {
                    await using var ws = await sandbox.ZipAsync(asked.Key, ct);
                    await WriteWorkspaceAsync(archive, ws, $"workspaces/{agent}.zip", clock, budget, ct);
                }
                catch (WorkspaceTooLargeException)
                {
                    await WriteTextAsync(archive, $"workspaces/{agent}-NOT-INCLUDED.txt", TooLargeText, ct);
                }
                catch (SandboxUnavailableException)
                {
                    await WriteTextAsync(archive, $"workspaces/{agent}-NOT-INCLUDED.txt", UnreachedText, ct);
                }
            }
        }

        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var number = 0;
        foreach (var chat in plan.Chats)
        {
            var folder = "chats/" + EntryName("chats", $"{++number:00} {chat.Title}", folders);
            if (chat.Transcript is { Length: > 0 } transcript)
            {
                var transcriptName = EntryName(folder, "transcript", names, "md");
                await WriteTextAsync(archive, $"{folder}/{transcriptName}", transcript, ct);
            }
            foreach (var artifact in chat.Files)
            {
                await using var bytes = await files.OpenReadAsync(artifact.ThreadId, artifact.Id, ct);
                if (bytes is null)
                {
                    missing.Add(artifact.Id);
                    continue;
                }
                var entry = archive.CreateEntry($"{folder}/{EntryName(folder, artifact.Title, names, artifact.FileExtension)}", CompressionLevel.Optimal);
                var stream = await entry.OpenAsync(ct);
                await bytes.CopyToAsync(stream, ct);
                await stream.DisposeAsync();
            }
            foreach (var exported in chat.Attachments ?? [])
            {
                await using var bytes = await files.OpenReadAsync(exported.Attachment.ThreadId, exported.Attachment.Id, ct);
                if (bytes is null)
                {
                    missing.Add(exported.Attachment.Id);
                    continue;
                }
                var entry = archive.CreateEntry($"{folder}/attachments/{exported.EntryName}", CompressionLevel.Optimal);
                var stream = await entry.OpenAsync(ct);
                await bytes.CopyToAsync(stream, ct);
                await stream.DisposeAsync();
            }
        }

        var listNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var list in plan.Lists)
            await WriteTextAsync(archive, $"lists/{EntryName("lists", list.Name, listNames)}.md", ListMarkdown.Render(list), ct);

        await archive.DisposeAsync();
        return missing;
    }

    private static async Task WriteWorkspaceAsync(ZipArchive archive, SandboxZip workspace, string entryName, TimeProvider clock, TimeSpan budget, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(budget, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        // Already a zip: stored, not compressed again.
        var entry = archive.CreateEntry(entryName, CompressionLevel.NoCompression);
        var stream = await entry.OpenAsync(bound.Token);
        try
        {
            await workspace.Content.CopyToAsync(stream, bound.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The sandbox did not finish the workspace's zip in time.");
        }
        await stream.DisposeAsync();
    }

    internal static async Task WriteTextAsync(ZipArchive archive, string name, string text, CancellationToken ct)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        var stream = await entry.OpenAsync(ct);
        await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text), ct);
        await stream.DisposeAsync();
    }

    /// <summary>
    /// The response: a zip as an attachment, written as it is made. Once it has begun a failure can't change its status, so the
    /// connection is aborted instead, and the client sees a download that failed rather than a short zip that ended.
    /// </summary>
    public sealed class Result(Plan plan, string fileName, ISandboxClient sandbox, IArtifactFileStore files, TimeProvider clock, ILogger logger) : IResult
    {
        public async Task ExecuteAsync(HttpContext http)
        {
            var response = http.Response;
            response.ContentType = "application/zip";
            response.Headers.XContentTypeOptions = "nosniff";
            response.Headers.CacheControl = "private, no-store";
            response.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = fileName }.ToString();
            // For this response only, and it is needed for every entry, not just the stored workspace one. In .NET 10 an entry stream's
            // DisposeAsync still ends in a synchronous Dispose (WrappedStream -> DirectToArchiveWriterStream.Dispose), which writes the
            // entry's data descriptor, a deflate stream's final block, or an empty entry's local header with a synchronous Write. Kestrel
            // throws on one by default: the download then aborted at the first entry and the browser showed it as failed. Those writes
            // come only as an entry closes (a few bytes, up to some tens of KB for a large compressed file); the content itself is copied
            // asynchronously. When ZipArchive's async dispose is fully async, this line can go.
            if (http.Features.Get<IHttpBodyControlFeature>() is { } bodyControl) bodyControl.AllowSynchronousIO = true;
            try
            {
                var missing = await WriteAsync(plan, response.Body, sandbox, files, clock, TimeSpan.FromSeconds(SandboxLimits.ZipSeconds), http.RequestAborted);
                foreach (var id in missing) logger.LogWarning("Shared file {ArtifactId} has no bytes and is not in the download", id);
            }
            catch (Exception e)
            {
                // Not a path, a title or the store's words: only what kind of failure it was.
                if (!http.RequestAborted.IsCancellationRequested) logger.LogError("A download was aborted partway: {Failure}", e.GetType().Name);
                http.Abort();
            }
        }
    }
}
