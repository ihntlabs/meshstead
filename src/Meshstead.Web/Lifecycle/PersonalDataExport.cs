using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Agents;
using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Boards;
using Meshstead.Channels;
using Meshstead.Devices;
using Meshstead.Jobs;
using Meshstead.Knowledge;
using Meshstead.MailCalendar;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Skills;
using Meshstead.Tools;
using Meshstead.Web.Chat;
using Meshstead.WorkspaceBindings;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace Meshstead.Web.Lifecycle;

/// <summary>
/// Self-service personal data export (<c>D12</c>): plans lightweight metadata/references and streams a caller-scoped
/// <c>.zip</c> archive covering every <see cref="PersonDataEntry.IncludeInPersonalExport"/> document family in
/// <see cref="PersonDataCatalog"/> while strictly excluding credentials, sealed secret blobs, off-the-record messages
/// and artifacts, coworkers' shared-room messages, and other users' or organizations' records.
/// </summary>
public static class PersonalDataExport
{
    public const int FormatVersion = 1;
    public const string ExportInProgressTitle = "A data export is already in progress. Wait for it to finish and try again.";
    public const string MissingFilesEntry = "MISSING-FILES.txt";

    /// <summary>
    /// Every Marten document type exported by <see cref="PersonalDataExport"/>. Pinned 1-to-1 against
    /// <see cref="PersonDataCatalog.Entries"/> where <see cref="PersonDataEntry.IncludeInPersonalExport"/> is <c>true</c>
    /// by <c>IdiomGuardTests.personal_export_covers_every_exportable_person_data_entry</c>.
    /// </summary>
    public static readonly IReadOnlySet<string> CoveredDocumentTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(Person),
        nameof(MailCalAccount),
        nameof(UserDevice),
        nameof(ChannelAccount),
        nameof(RoomNotificationPref),
        nameof(ThreadNotificationPref),
        nameof(PersonChatOrganization),
        nameof(Job),
        nameof(StandingApprovalRule),
        nameof(Memory),
        nameof(LearnedMemory),
        nameof(Skill),
        nameof(SkillVersion),
        nameof(MeshsteadApp),
        nameof(AppStateDocument),
        nameof(AppFileDocument),
        nameof(KnowledgeCollection),
        nameof(KnowledgeDocument),
        nameof(SshWorkspaceTarget),
        nameof(WorkspaceBinding),
        nameof(AgentDefinition),
        nameof(SharedList),
        nameof(WorkBoard),
        nameof(WorkCard),
        nameof(WorkCardCommentRecord),
        nameof(Room),
        nameof(ConversationThread),
        nameof(MessageRecord),
        nameof(ChatAttachment),
        nameof(ChatArtifact),
    };

    private static readonly ConcurrentDictionary<Guid, byte> ActiveExports = new();

    internal static bool TryBeginExport(Guid personId) => ActiveExports.TryAdd(personId, 0);

    internal static void EndExport(Guid personId) => ActiveExports.TryRemove(personId, out _);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly string[] IncludedCategories =
    [
        "profile",
        "integrations/mail-calendar-accounts",
        "devices/personal-devices",
        "channels/linked-accounts",
        "preferences/room-notifications",
        "preferences/thread-notifications",
        "preferences/chat-organization",
        "jobs",
        "approvals/standing-approvals",
        "memories",
        "skills",
        "apps",
        "knowledge",
        "workspaces",
        "agents/personal-agents",
        "lists",
        "boards",
        "rooms",
        "chats/private",
        "chats/direct",
        "chats/shared-my-messages",
    ];

    private static readonly string[] ExcludedSummary =
    [
        "Passwords, passkey credentials, two-factor authentication secrets and recovery codes, active sign-in sessions, invite codes, and email verification tokens",
        "Personal API keys, Vault secrets, OAuth access and refresh tokens, client secrets, and sealed SecretBlob records",
        "Connected service credentials, SSH private keys, knowledge sync/webhook tokens, and paired device auth tokens",
        "Off-the-record messages and artifacts, coworkers' messages and attachments in shared rooms, messages from shared rooms you have already left, personal app SQLite databases (app-dbs/<appId>/data.db), and organization-wide shared resources",
    ];

    internal sealed record PersonalAppRef(
        Guid Id,
        string Slug,
        string Name,
        string Description,
        string Icon,
        int CurrentVersion,
        string? CurrentArtifactId,
        long BundleBytes,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        string FolderName);

    internal sealed record PersonalKnowledgeRef(
        KnowledgeCollectionDto Metadata,
        string FolderName);

    internal sealed record ExportRoomRef(
        Room Room,
        string FolderPrefix,
        string RoomFolderName,
        IReadOnlyList<ConversationThread> Threads);

    internal sealed record SharedRoomRef(
        Room Room,
        IReadOnlyList<ConversationThread> Threads);

    internal sealed record ExportedSharedAttachment(ChatAttachment Attachment, string EntryName);

    internal sealed record ExportedSharedArtifact(ChatArtifact Artifact, string EntryName, SharedArtifactDto Metadata);

    internal sealed record MissingFileNotice(string EntryPath, string ArtifactId);

    /// <summary>
    /// Lightweight pre-flight export plan holding only caller-scoped metadata and IDs/references.
    /// Heavy bodies (chat transcripts, knowledge document contents, app state JSON, skill files, and file bytes)
    /// are streamed one item at a time inside <see cref="WriteAsync"/> so concurrent or large exports stay bounded in memory.
    /// </summary>
    internal sealed record Plan(
        DateTimeOffset ExportedAt,
        Guid PersonId,
        Guid OrgId,
        OrgSnapshot Org,
        ProfileDto Profile,
        IReadOnlyList<MailCalAccountDto> MailCalAccounts,
        IReadOnlyList<UserDeviceDto> PersonalDevices,
        IReadOnlyList<ChannelAccountDto> LinkedChannels,
        IReadOnlyList<RoomNotificationPrefDto> RoomNotificationPrefs,
        IReadOnlyList<ThreadNotificationPrefDto> ThreadNotificationPrefs,
        ChatOrganizationDto ChatOrganization,
        IReadOnlyList<JobDto> Jobs,
        IReadOnlyList<StandingApprovalDto> StandingApprovals,
        IReadOnlyList<MemoryDto> Memories,
        IReadOnlyList<LearnedMemoryDto> LearnedMemories,
        IReadOnlyList<PersonalAppRef> PersonalApps,
        IReadOnlyList<PersonalKnowledgeRef> KnowledgeCollections,
        IReadOnlyList<SshWorkspaceTargetDto> SshTargets,
        IReadOnlyList<WorkspaceBindingDto> WorkspaceBindings,
        IReadOnlyList<PersonalAgentDto> PersonalAgents,
        IReadOnlyList<SharedList> PersonalLists,
        IReadOnlyList<PersonalBoardDto> PersonalBoards,
        IReadOnlyList<SharedBoardCommentDto> MySharedBoardComments,
        IReadOnlyList<RoomDto> Rooms,
        IReadOnlyList<ExportRoomRef> PrivateAndDirectRooms,
        IReadOnlyList<SharedRoomRef> SharedRooms);

    internal static async Task<Plan> PlanAsync(
        Person caller,
        IQuerySession query,
        IOrgSnapshotSource snapshots,
        MailCalAccountStore mailCalAccounts,
        UserDeviceStore deviceStore,
        LearnedStore learnedStore,
        SshWorkspaceTargetStore sshTargets,
        WorkspaceBindingStore workspaceBindingStore,
        TimeProvider clock,
        CancellationToken ct)
    {
        var exportedAt = clock.GetUtcNow();
        var orgId = caller.OrgId;
        var personId = caller.Id;
        var personIdStr = personId.ToString();
        var orgIdVal = new OrgId(orgId);
        var personIdVal = new PersonId(personId);
        var personScope = Scope.Person(personIdVal).ToString();

        var org = await snapshots.GetAsync(orgIdVal, ct);

        // Batch independent direct Marten reads (none are ReadPathTests-guarded).
        var batch = query.CreateBatchQuery();
        var channelsTask = batch.Query<ChannelAccount>()
            .Where(a => a.OrgId == orgId && a.PersonId == personId)
            .OrderBy(a => a.LinkedAt)
            .ThenBy(a => a.Id)
            .ToList();
        var roomPrefsTask = batch.Query<RoomNotificationPref>()
            .Where(p => p.PersonId == personId)
            .OrderBy(p => p.RoomId)
            .ToList();
        var threadPrefsTask = batch.Query<ThreadNotificationPref>()
            .Where(p => p.PersonId == personId)
            .OrderBy(p => p.ThreadId)
            .ToList();
        var chatOrgTask = batch.Load<PersonChatOrganization>(personId);
        var standingRulesTask = batch.Query<StandingApprovalRule>()
            .Where(r => r.OrgId == orgId && r.Owner == personId)
            .OrderBy(r => r.CreatedAt)
            .ThenBy(r => r.Id)
            .ToList();
        var personalAgentsTask = batch.Query<AgentDefinition>()
            .Where(a => a.OrgId == orgId && a.OwnerPersonId == personId && a.Runtime == AgentRuntimeKind.ExternalAcp)
            .OrderBy(a => a.Id)
            .ToList();
        var roomsTask = batch.Query<Room>()
            .Where(r => r.OrgId == orgId && r.DeletingAt == null && r.People.Contains(personId))
            .ToList();
        var myAuthoredCommentsTask = batch.Query<WorkCardCommentRecord>()
            .Where(c => c.OrgId == orgId && c.AuthorKind == "Person" && c.AuthorId == personIdStr)
            .OrderBy(c => c.CreatedAt)
            .ThenBy(c => c.Id)
            .ToList();
        await batch.Execute(ct);

        var channels = await channelsTask;
        var roomPrefs = await roomPrefsTask;
        var threadPrefs = await threadPrefsTask;
        var chatOrg = await chatOrgTask;
        var standingRules = await standingRulesTask;
        var personalAgents = await personalAgentsTask;
        var rooms = (await roomsTask)
            .OrderBy(r => r.Kind)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Id)
            .ToList();
        var myAuthoredComments = await myAuthoredCommentsTask;

        // Guarded store reads (each enforces org/person scoping and keeps ReadPathTests green).
        var mailAccounts = await mailCalAccounts.ListAsync(orgIdVal, personIdVal, ct);
        var devices = await deviceStore.ListPersonalForPersonAsync(orgId, personId, ct);
        var jobs = await JobStore.MineAsync(query, personId, orgId, ct);
        var memories = await MemoryStore.ListForAsync(query, orgIdVal, personIdVal, org, ct);
        var learnedMemories = (await learnedStore.ListForAsync(orgIdVal, personIdVal, ct))
            .Where(m => string.Equals(m.Home, personScope, StringComparison.Ordinal) || m.About == personId)
            .ToList();
        var personalApps = (await AppStore.ListPersonalForEraseAsync(query, orgId, personId, ct))
            .OrderBy(a => a.Slug, StringComparer.Ordinal)
            .ThenBy(a => a.Id)
            .ToList();
        var personalCollections = (await KnowledgeStore.ListPersonalForExportAsync(query, orgId, personId, ct))
            .OrderBy(c => c.Slug, StringComparer.Ordinal)
            .ThenBy(c => c.Id)
            .ToList();
        var personalSshTargets = await sshTargets.ListPersonalAsync(orgId, personId, ct);
        var personalBindings = (await workspaceBindingStore.ListByOwnerAsync(orgId, personId, ct))
            .Where(b => b.RoomId is null && WorkspaceKey.PersonOf(b.WorkspaceKey) == personId)
            .ToList();
        var personalLists = await ListStore.InPersonalScopeAsync(query, orgIdVal, personIdVal, ct);
        var personalBoards = (await BoardStore.ListPersonalForEraseAsync(query, orgId, personId, ct))
            .OrderBy(b => b.NameKey, StringComparer.Ordinal)
            .ThenBy(b => b.CreatedAt)
            .ToList();

        // Lightweight app references (state JSON and uploaded files are streamed one app at a time in WriteAsync).
        var usedAppFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var appRefs = new List<PersonalAppRef>(personalApps.Count);
        foreach (var app in personalApps)
        {
            var slugLabel = string.IsNullOrWhiteSpace(app.Slug) ? app.Name : app.Slug;
            var folderName = DownloadZip.EntryName("apps", slugLabel, usedAppFolders);
            appRefs.Add(new PersonalAppRef(
                app.Id,
                app.Slug,
                app.Name,
                app.Description,
                app.Icon,
                app.CurrentVersion,
                string.IsNullOrWhiteSpace(app.CurrentArtifactId) ? null : app.CurrentArtifactId,
                app.BundleBytes,
                app.CreatedAt,
                app.UpdatedAt,
                folderName));
        }

        // Lightweight knowledge collection references (document bodies are streamed one document at a time in WriteAsync).
        var usedKnowledgeFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var knowledgeRefs = new List<PersonalKnowledgeRef>(personalCollections.Count);
        foreach (var col in personalCollections)
        {
            var colLabel = string.IsNullOrWhiteSpace(col.Slug) ? col.Name : col.Slug;
            var folderName = DownloadZip.EntryName("knowledge", colLabel, usedKnowledgeFolders);
            var colDto = new KnowledgeCollectionDto(
                col.Id,
                col.Slug,
                col.Name,
                col.Description,
                col.Source.Kind.ToString(),
                ScrubUrlCredentials(col.Source.GitRepoUrl),
                col.Source.GitBranch,
                col.Source.PathPrefix,
                col.Source.SyncIntervalMinutes,
                col.DocumentCount,
                col.ChunkCount,
                col.TotalBytes,
                col.CreatedAt,
                col.UpdatedAt);
            knowledgeRefs.Add(new PersonalKnowledgeRef(colDto, folderName));
        }

        // Personal Boards + Cards + Comments AND caller's own shared-board comments.
        var personalBoardIds = personalBoards.Select(b => b.Id).ToHashSet();
        var personalBoardIdArray = personalBoardIds.ToArray();
        var personalCards = await BoardStore.ListCardsForBoardsAsync(query, orgId, personalBoardIds, ct);
        IReadOnlyList<WorkCardCommentRecord> personalBoardComments = personalBoardIdArray.Length == 0
            ? []
            : await query.Query<WorkCardCommentRecord>()
                .Where(c => c.OrgId == orgId && personalBoardIdArray.Contains(c.BoardId))
                .OrderBy(c => c.CreatedAt)
                .ThenBy(c => c.Id)
                .ToListAsync(ct);

        var commentsByCard = personalBoardComments
            .GroupBy(c => c.CardId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var cardsByBoard = personalCards
            .GroupBy(c => c.BoardId)
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.Column).ThenBy(c => c.Position).ThenBy(c => c.Number).ToList());

        var personalBoardDtos = personalBoards.Select(board =>
        {
            var boardCards = cardsByBoard.TryGetValue(board.Id, out var cList) ? cList : [];
            return new PersonalBoardDto(
                board.Id,
                board.Name,
                board.Description,
                board.Archived,
                board.CreatedAt,
                board.UpdatedAt,
                [.. boardCards.Select(card =>
                {
                    var cardComments = commentsByCard.TryGetValue(card.Id, out var cmList) ? cmList : [];
                    return new PersonalCardDto(
                        card.Id,
                        card.Number,
                        card.Title,
                        card.Description,
                        card.Column.ToString(),
                        card.Position,
                        card.Priority.ToString(),
                        card.Labels,
                        [.. card.AcceptanceCriteria.Select(ac => new AcceptanceCriterionDto(ac.Id, ac.Text, ac.Checked))],
                        card.BlockedReason,
                        card.CreatedAt,
                        card.UpdatedAt,
                        [.. cardComments.Select(cm => new BoardCommentDto(cm.Id, cm.AuthorKind, cm.AuthorName, cm.Body, cm.CreatedAt))]);
                })]);
        }).ToList();

        var mySharedBoardComments = myAuthoredComments
            .Where(c => !personalBoardIds.Contains(c.BoardId))
            .Select(c => new SharedBoardCommentDto(c.Id, c.BoardId, c.CardId, c.Body, c.CreatedAt))
            .ToList();

        // Lightweight room & open-thread references (transcripts, messages, attachments, and artifacts stream per thread in WriteAsync).
        var roomIds = rooms.Select(r => r.Id).ToArray();
        var openThreads = roomIds.Length == 0
            ? []
            : await query.Query<ConversationThread>()
                .Where(t => roomIds.Contains(t.RoomId) && t.ClosedAt == null)
                .OrderBy(t => t.StartedAt)
                .ThenBy(t => t.Id)
                .ToListAsync(ct);
        var threadsByRoom = openThreads
            .GroupBy(t => t.RoomId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<ConversationThread>)g.ToList());

        var usedPrivateRoomFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedDirectRoomFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var privateAndDirectRooms = new List<ExportRoomRef>();
        var sharedRooms = new List<SharedRoomRef>();

        foreach (var room in rooms)
        {
            if (!threadsByRoom.TryGetValue(room.Id, out var roomThreads) || roomThreads.Count == 0)
                continue;

            if (room.Kind is RoomKind.Private or RoomKind.Direct)
            {
                var prefix = room.Kind == RoomKind.Private ? "chats/private" : "chats/direct";
                var usedSet = room.Kind == RoomKind.Private ? usedPrivateRoomFolders : usedDirectRoomFolders;
                var label = !string.IsNullOrWhiteSpace(room.Name)
                    ? room.Name
                    : room.Kind == RoomKind.Private
                        ? room.Agents.FirstOrDefault() ?? $"private-{room.Id:N}"[..16]
                        : $"direct-{room.Id:N}"[..15];
                var roomFolder = DownloadZip.EntryName(prefix, label, usedSet);
                privateAndDirectRooms.Add(new ExportRoomRef(room, prefix, roomFolder, roomThreads));
            }
            else if (room.Kind == RoomKind.Shared)
            {
                sharedRooms.Add(new SharedRoomRef(room, roomThreads));
            }
        }

        var profileDto = new ProfileDto(
            caller.Id,
            caller.OrgId,
            caller.DisplayName,
            caller.Email,
            caller.EmailVerifiedAt is not null,
            caller.EmailVerifiedAt,
            caller.EmailDigestEnabled,
            caller.Role.ToString(),
            caller.TimeZone,
            caller.Location,
            caller.Units.ToString(),
            caller.About,
            caller.CreatedAt);

        var mailDtos = mailAccounts.Select(a => new MailCalAccountDto(
            a.Id,
            a.Label,
            a.Kind.ToString(),
            a.AccountAddress,
            a.Endpoint,
            a.UseTls,
            a.SmtpEndpoint,
            a.SmtpUseTls,
            a.DefaultCalendarId,
            a.SupportsMail,
            a.SupportsCalendar,
            a.MailAccessMode.ToString(),
            a.AllowInSharedRoomsWithApproval,
            a.ConnectedAt,
            a.UpdatedAt)).ToList();

        var deviceDtos = devices.Select(d => new UserDeviceDto(
            d.Id,
            d.Name,
            FormatPlatform(d.Os, d.Arch),
            d.Os,
            d.Arch,
            d.ClientVersion,
            d.CreatedAt,
            d.LastSeenAt,
            d.RevokedAt)).ToList();

        var channelDtos = channels.Select(c => new ChannelAccountDto(
            c.Id,
            c.ChannelId,
            c.ExternalUserId,
            c.ExternalSpaceId,
            c.ExternalDisplay,
            c.DeliveryEnabled,
            c.ActiveAgentId,
            c.ActiveRoomId,
            c.ActiveThreadId,
            c.ActivatedAgentBots,
            c.LinkedAt,
            c.LastInboundAt,
            c.LastDeliveredAt)).ToList();

        var roomPrefDtos = roomPrefs.Select(p => new RoomNotificationPrefDto(
            p.RoomId,
            p.Level.ToString(),
            p.MutedUntil)).ToList();

        var threadPrefDtos = threadPrefs.Select(p => new ThreadNotificationPrefDto(
            p.ThreadId,
            p.RoomId,
            p.Level.ToString(),
            p.MutedUntil)).ToList();

        var liveRoomIds = rooms.Select(r => r.Id).ToHashSet();
        var liveThreadIds = openThreads.Select(t => t.Id).ToHashSet();
        var validFolderIds = chatOrg?.Folders.Select(f => f.Id).ToHashSet() ?? [];
        var chatOrgDto = new ChatOrganizationDto(
            chatOrg is null
                ? []
                : [.. chatOrg.Folders
                    .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(f => f.CreatedAt)
                    .ThenBy(f => f.Id)
                    .Select(f => new ChatFolderExportDto(f.Id, f.Name, f.CreatedAt))],
            chatOrg is null
                ? []
                : [.. chatOrg.PinnedRooms
                    .Where(kv => liveRoomIds.Contains(kv.Key))
                    .OrderBy(kv => kv.Value)
                    .ThenBy(kv => kv.Key)
                    .Select(kv => new PinnedRoomExportDto(kv.Key, kv.Value))],
            chatOrg is null
                ? []
                : [.. chatOrg.PinnedThreads
                    .Where(kv => liveThreadIds.Contains(kv.Key))
                    .OrderBy(kv => kv.Value)
                    .ThenBy(kv => kv.Key)
                    .Select(kv => new PinnedThreadExportDto(kv.Key, kv.Value))],
            chatOrg is null
                ? []
                : [.. chatOrg.RoomFolders
                    .Where(kv => liveRoomIds.Contains(kv.Key) && validFolderIds.Contains(kv.Value))
                    .OrderBy(kv => kv.Key)
                    .Select(kv => new RoomFolderAssignmentExportDto(kv.Key, kv.Value))]);

        var jobDtos = jobs.Select(j => new JobDto(
            j.Id,
            j.Agent,
            j.Name,
            new JobScheduleDto(j.Schedule.Cron, j.Schedule.Once),
            j.TimeZone,
            j.Instruction,
            j.Check is null ? null : new JobCheckDto(j.Check.Fetch, j.Check.Script),
            j.Arrival is null
                ? null
                : new JobArrivalDto(
                    j.Arrival.Source.ToString(),
                    j.Arrival.Mode.ToString(),
                    j.Arrival.AccountId,
                    j.Arrival.Folder,
                    j.Arrival.FromFilter,
                    j.Arrival.SubjectFilter,
                    j.Arrival.UnreadOnly,
                    j.Arrival.LookaheadHours,
                    j.Arrival.PollIntervalMinutes,
                    j.Arrival.EventFilter),
            j.State.ToString(),
            j.Notify,
            j.Yolo,
            j.AllowCodeShip,
            j.DenyAndCarryOn,
            j.TargetRoomId,
            j.Secrets,
            j.NextRunAt,
            j.DoneAt,
            j.PausedWhy,
            j.Last is null
                ? null
                : new JobLastDto(j.Last.DueAt, j.Last.RanAt, j.Last.Outcome, j.Last.Error, j.Last.EndedAt, j.Last.TokensUsed),
            [.. j.RecentRuns.Select(r => new JobRunRecordDto(
                r.RunId,
                r.DueAt,
                r.StartedAt,
                r.EndedAt,
                r.Outcome,
                r.TokensUsed,
                r.Error))])).ToList();

        var standingDtos = standingRules.Select(r => new StandingApprovalDto(
            r.Id,
            r.Tool,
            r.Target,
            r.Key,
            r.Label,
            r.Active,
            r.CreatedAt,
            r.RevokedAt)).ToList();

        var memoryDtos = memories.Select(m => new MemoryDto(
            m.Id,
            m.Scope,
            m.Text,
            m.Agent,
            m.AllAgents,
            m.ThreadId,
            m.At)).ToList();

        var learnedDtos = learnedMemories.Select(m => new LearnedMemoryDto(
            m.Id,
            m.Agent,
            m.Home,
            m.ThreadId,
            m.Text,
            m.About,
            m.At)).ToList();

        var sshDtos = personalSshTargets.Select(t => new SshWorkspaceTargetDto(
            t.Id,
            t.Name,
            t.Host,
            t.Port,
            t.Username,
            t.RootPath,
            t.PublicKeyLine,
            t.PinnedHostKeyType,
            t.PinnedHostKeyFingerprint,
            t.IsInternalHost,
            t.CreatedAt,
            t.UpdatedAt,
            t.LastVerifiedAt)).ToList();

        var bindingDtos = personalBindings.Select(b => new WorkspaceBindingDto(
            b.Id,
            b.WorkspaceKey,
            b.TargetKind.ToString(),
            b.DeviceId == Guid.Empty ? null : b.DeviceId,
            b.SshTargetId,
            b.RootAlias,
            b.WorktreeBranch,
            b.GitCheckpointMode.ToString(),
            b.CreatedAt,
            b.UpdatedAt)).ToList();

        var agentDtos = personalAgents.Select(a => new PersonalAgentDto(
            a.Id,
            a.DisplayName,
            a.Soul,
            a.Role,
            a.Runtime.ToString(),
            a.ArchivedAt,
            a.External is null
                ? null
                : new ExternalAgentSummaryDto(
                    a.External.DeviceId,
                    a.External.DeviceName,
                    a.External.AcpAgentSlug,
                    a.External.PresetKind,
                    a.External.DefaultWorkspaceRootAlias,
                    a.External.LoopbackMcpTools,
                    a.External.EnableLoopbackMcp))).ToList();

        var roomDtos = rooms.Select(r => new RoomDto(
            r.Id,
            r.Name,
            r.Kind.ToString(),
            r.JoinedAt.TryGetValue(personId, out var joined) ? joined : null,
            r.ArchivedAt,
            r.ChatRetentionDays)).ToList();

        return new Plan(
            exportedAt,
            personId,
            orgId,
            org,
            profileDto,
            mailDtos,
            deviceDtos,
            channelDtos,
            roomPrefDtos,
            threadPrefDtos,
            chatOrgDto,
            jobDtos,
            standingDtos,
            memoryDtos,
            learnedDtos,
            appRefs,
            knowledgeRefs,
            sshDtos,
            bindingDtos,
            agentDtos,
            personalLists,
            personalBoardDtos,
            mySharedBoardComments,
            roomDtos,
            privateAndDirectRooms,
            sharedRooms);
    }

    internal static async Task<IReadOnlyList<MissingFileNotice>> WriteAsync(
        Plan plan,
        Stream output,
        IDocumentStore store,
        IArtifactFileStore files,
        CancellationToken ct)
    {
        await using var query = store.QuerySession();
        var appStore = new AppStore(query);
        var knowledgeStore = new KnowledgeStore(query);
        var chatArtifacts = new ChatArtifactStore(query);
        IConversationReader reader = new MartenConversationReader(query);

        var viewer = new PersonId(plan.PersonId);
        var personScope = Scope.Person(viewer).ToString();

        var archive = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, ct);
        // Neither the archive nor an entry is disposed when something throws: closing them writes the central directory,
        // and a download that broke mid-stream would then look like a complete zip.
        var missing = new List<MissingFileNotice>();

        var manifest = new ManifestDto(
            FormatVersion,
            plan.ExportedAt,
            plan.PersonId,
            plan.OrgId,
            IncludedCategories,
            ExcludedSummary);
        await WriteJsonAsync(archive, "manifest.json", manifest, ct);
        await DownloadZip.WriteTextAsync(archive, "README.txt", BuildReadme(plan), ct);

        await WriteJsonAsync(archive, "profile.json", plan.Profile, ct);
        await WriteJsonAsync(archive, "integrations/mail-calendar-accounts.json", plan.MailCalAccounts, ct);
        await WriteJsonAsync(archive, "devices/personal-devices.json", plan.PersonalDevices, ct);
        await WriteJsonAsync(archive, "channels/linked-accounts.json", plan.LinkedChannels, ct);
        await WriteJsonAsync(archive, "preferences/room-notifications.json", plan.RoomNotificationPrefs, ct);
        await WriteJsonAsync(archive, "preferences/thread-notifications.json", plan.ThreadNotificationPrefs, ct);
        await WriteJsonAsync(archive, "preferences/chat-organization.json", plan.ChatOrganization, ct);
        await WriteJsonAsync(archive, "jobs/jobs.json", plan.Jobs, ct);
        await WriteJsonAsync(archive, "approvals/standing-approvals.json", plan.StandingApprovals, ct);
        await WriteJsonAsync(archive, "memories/memories.json", plan.Memories, ct);
        await WriteJsonAsync(archive, "memories/learned-memories.json", plan.LearnedMemories, ct);

        // Private Skills (loaded and written directly during streaming).
        var (privateSkills, privateSkillVersions) = await SkillStore.ListPrivateForExportAsync(query, plan.OrgId, plan.PersonId, ct);
        var versionsBySkill = privateSkillVersions
            .GroupBy(v => v.SkillId)
            .ToDictionary(g => g.Key, g => g.OrderBy(v => v.Number).ToList());
        var usedSkillFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skillDtos = new List<SkillDto>(privateSkills.Count);
        foreach (var skill in privateSkills)
        {
            var versions = versionsBySkill.TryGetValue(skill.Id, out var list) ? list : [];
            var current = versions.FirstOrDefault(v => v.Id == skill.CurrentVersion) ?? versions.LastOrDefault();
            var folderName = DownloadZip.EntryName("skills", skill.Name, usedSkillFolders);
            if (current is not null)
            {
                var skillMd = SkillPackCodec.SerializeMarkdown(skill.Name, current.Description, current.Body);
                await DownloadZip.WriteTextAsync(archive, $"skills/{folderName}/SKILL.md", skillMd, ct);

                var usedSkillFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    $"skills/{folderName}/SKILL.md",
                };
                foreach (var file in current.Files)
                {
                    var safeZipPath = SafeRelativePath($"skills/{folderName}", file.Path, usedSkillFiles);
                    await DownloadZip.WriteTextAsync(archive, safeZipPath, file.Text, ct);
                }
            }

            skillDtos.Add(new SkillDto(
                skill.Id,
                skill.Name,
                skill.Description,
                skill.Agent,
                skill.Reach,
                skill.Version,
                skill.Imported,
                skill.CreatedAt,
                skill.UpdatedAt,
                skill.DeletedAt,
                [.. versions.Select(v => new SkillVersionDto(
                    v.Id,
                    v.Number,
                    v.Kind.ToString(),
                    v.By.ToString(),
                    v.At,
                    v.Name,
                    v.Description,
                    v.Body,
                    [.. v.Files.Select(f => f.Path)],
                    v.UndoneAt))]));
        }
        await WriteJsonAsync(archive, "skills/skills.json", skillDtos, ct);

        // Personal Apps: stream state.json, index.html, and uploaded files one app at a time.
        var appDtos = new List<AppDto>(plan.PersonalApps.Count);
        foreach (var app in plan.PersonalApps)
        {
            var states = await appStore.ListStateAsync(app.Id, ct);
            var stateDtos = states.Select(s => new AppStateDto(s.Key, s.ValueJson, s.UpdatedAt)).ToList();
            await WriteJsonAsync(archive, $"apps/{app.FolderName}/state.json", stateDtos, ct);

            if (app.CurrentArtifactId is not null)
            {
                var bundlePath = $"apps/{app.FolderName}/index.html";
                await using var bundle = await files.OpenReadAsync(app.Id, app.CurrentArtifactId, ct);
                if (bundle is null)
                    missing.Add(new MissingFileNotice(bundlePath, app.CurrentArtifactId));
                else
                    await WriteStreamEntryAsync(archive, bundlePath, bundle, ct);
            }

            var appFiles = await appStore.ListFilesAsync(app.Id, ct);
            var usedAppFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var appFileDtos = new List<AppFileDto>(appFiles.Count);
            foreach (var appFile in appFiles)
            {
                var safeName = DownloadZip.EntryName($"apps/{app.FolderName}/files", appFile.FileName, usedAppFiles);
                var zipPath = $"apps/{app.FolderName}/files/{safeName}";
                appFileDtos.Add(new AppFileDto(appFile.Id, appFile.FileName, appFile.ContentType, appFile.SizeBytes, appFile.Sha256, appFile.CreatedAt, zipPath));

                await using var bytes = await files.OpenReadAsync(appFile.AppId, appFile.ArtifactId, ct);
                if (bytes is null)
                {
                    missing.Add(new MissingFileNotice(zipPath, appFile.ArtifactId));
                    continue;
                }
                await WriteStreamEntryAsync(archive, zipPath, bytes, ct);
            }

            appDtos.Add(new AppDto(
                app.Id,
                app.Slug,
                app.Name,
                app.Description,
                app.Icon,
                app.CurrentVersion,
                app.BundleBytes,
                app.CreatedAt,
                app.UpdatedAt,
                stateDtos.Count,
                appFileDtos));
        }
        await WriteJsonAsync(archive, "apps/apps.json", appDtos, ct);

        // Personal Knowledge Collections & Documents: stream one document body at a time via manifest + GetDocumentAsync.
        await WriteJsonAsync(archive, "knowledge/collections.json", plan.KnowledgeCollections.Select(c => c.Metadata).ToList(), ct);
        foreach (var col in plan.KnowledgeCollections)
        {
            var docManifest = await knowledgeStore.ListDocumentManifestAsync(plan.OrgId, col.Metadata.Id, ct);
            var usedDocPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var docMetadata = new List<KnowledgeDocumentDto>(docManifest.Count);
            foreach (var (docId, _, _) in docManifest)
            {
                var doc = await knowledgeStore.GetDocumentAsync(plan.OrgId, docId, ct);
                if (doc is null || doc.CollectionId != col.Metadata.Id)
                    continue;

                var safeZipPath = SafeRelativePath($"knowledge/{col.FolderName}/documents", doc.Path, usedDocPaths);
                await DownloadZip.WriteTextAsync(archive, safeZipPath, doc.Content, ct);
                docMetadata.Add(new KnowledgeDocumentDto(
                    doc.Id,
                    doc.Path,
                    safeZipPath,
                    doc.Title,
                    ScrubUrlCredentials(doc.SourceUrl),
                    doc.ContentType,
                    doc.Tags,
                    doc.Aliases,
                    doc.Links,
                    doc.ByteCount,
                    doc.UpdatedAt));
            }
            await WriteJsonAsync(archive, $"knowledge/{col.FolderName}/documents.json", docMetadata, ct);
        }

        // Workspaces & Personal Agents
        await WriteJsonAsync(archive, "workspaces/ssh-targets.json", plan.SshTargets, ct);
        await WriteJsonAsync(archive, "workspaces/bindings.json", plan.WorkspaceBindings, ct);
        await WriteJsonAsync(archive, "agents/personal-agents.json", plan.PersonalAgents, ct);

        // Personal Lists
        var listDtos = plan.PersonalLists.Select(l => new SharedListDto(
            l.Id,
            l.Name,
            l.UpdatedAt,
            [.. l.Items.Select(i => new ListItemDto(i.Id, i.Text, i.Done, i.AddedAt))])).ToList();
        await WriteJsonAsync(archive, "lists/lists.json", listDtos, ct);
        var usedListNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var list in plan.PersonalLists)
            await DownloadZip.WriteTextAsync(archive, $"lists/{DownloadZip.EntryName("lists", list.Name, usedListNames)}.md", ListMarkdown.Render(list), ct);

        // Personal Boards & My Shared Board Comments
        await WriteJsonAsync(archive, "boards/personal-boards.json", plan.PersonalBoards, ct);
        await WriteJsonAsync(archive, "boards/my-shared-board-comments.json", plan.MySharedBoardComments, ct);

        // Rooms & Chats
        await WriteJsonAsync(archive, "rooms/rooms.json", plan.Rooms, ct);
        if (plan.PrivateAndDirectRooms.Count > 0)
        {
            var authors = await AuthorNames.LoadAsync(query, plan.OrgId, ct);
            foreach (var roomRef in plan.PrivateAndDirectRooms)
            {
                var chatFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var fileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var number = 0;
                var roomBase = $"{roomRef.FolderPrefix}/{roomRef.RoomFolderName}";
                foreach (var thread in roomRef.Threads)
                {
                    var chat = await DownloadZip.PlanThreadAsync(
                        thread,
                        roomRef.Room,
                        viewer,
                        plan.Org,
                        authors,
                        query,
                        chatArtifacts,
                        reader,
                        ct);

                    var chatFolder = $"{roomBase}/{DownloadZip.EntryName(roomBase, $"{++number:00} {chat.Title}", chatFolders)}";
                    if (chat.Transcript is { Length: > 0 } transcript)
                    {
                        var transcriptName = DownloadZip.EntryName(chatFolder, "transcript", fileNames, "md");
                        await DownloadZip.WriteTextAsync(archive, $"{chatFolder}/{transcriptName}", transcript, ct);
                    }
                    foreach (var artifact in chat.Files)
                    {
                        var entryName = DownloadZip.EntryName(chatFolder, artifact.Title, fileNames, artifact.FileExtension);
                        var zipPath = $"{chatFolder}/{entryName}";
                        await using var bytes = await files.OpenReadAsync(artifact.ThreadId, artifact.Id, ct);
                        if (bytes is null)
                        {
                            missing.Add(new MissingFileNotice(zipPath, artifact.Id));
                            continue;
                        }
                        await WriteStreamEntryAsync(archive, zipPath, bytes, ct);
                    }
                    foreach (var exported in chat.Attachments ?? [])
                    {
                        var zipPath = $"{chatFolder}/attachments/{exported.EntryName}";
                        await using var bytes = await files.OpenReadAsync(exported.Attachment.ThreadId, exported.Attachment.Id, ct);
                        if (bytes is null)
                        {
                            missing.Add(new MissingFileNotice(zipPath, exported.Attachment.Id));
                            continue;
                        }
                        await WriteStreamEntryAsync(archive, zipPath, bytes, ct);
                    }
                }
            }
        }

        // Shared rooms: stream caller's own non-OffRecord messages directly to JSON, one thread at a time.
        var sharedMyAttachments = new List<ExportedSharedAttachment>();
        var sharedMyArtifacts = new List<ExportedSharedArtifact>();
        var usedSharedAttachments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedSharedArtifacts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var viewerSet = new HashSet<PersonId> { viewer };

        {
            var sharedEntry = archive.CreateEntry("chats/shared-my-messages.json", CompressionLevel.Optimal);
            var sharedStream = await sharedEntry.OpenAsync(ct);
            await using (var writer = new Utf8JsonWriter(sharedStream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartArray();
                foreach (var sharedRoom in plan.SharedRooms)
                {
                    foreach (var thread in sharedRoom.Threads)
                    {
                        var myMessages = new List<MessageRecord>();
                        var offRecordTurnIds = new HashSet<Guid>();
                        var offRecordMessageIds = new HashSet<Guid>();
                        long afterVersion = 0;
                        while (true)
                        {
                            var batchMsgs = await reader.ReadSinceAsync(
                                new ThreadId(thread.Id),
                                viewerSet,
                                plan.Org,
                                afterVersion,
                                MartenConversationReader.MaxLast,
                                ct);
                            if (batchMsgs.Count == 0) break;
                            foreach (var msg in batchMsgs)
                            {
                                if (msg.OffRecord)
                                {
                                    offRecordMessageIds.Add(msg.Id);
                                    if (msg.TurnId is { } tid) offRecordTurnIds.Add(tid);
                                    continue;
                                }
                                if (msg.AuthorKind == AuthorKind.Person && IsSamePerson(msg.AuthorId, plan.PersonId))
                                    myMessages.Add(msg);
                            }
                            if (batchMsgs.Count < MartenConversationReader.MaxLast) break;
                            afterVersion = batchMsgs[^1].Version;
                        }

                        if (myMessages.Count > 0)
                        {
                            var attachmentsByMessage = new Dictionary<Guid, List<SharedMessageAttachmentDto>>();
                            var myMessageIds = myMessages.Select(m => m.Id).ToHashSet();
                            var postedAttachments = await query.Query<ChatAttachment>()
                                .Where(a => a.ThreadId == thread.Id && a.MessageId != null)
                                .OrderBy(a => a.CreatedAt)
                                .ToListAsync(ct);

                            foreach (var att in postedAttachments)
                            {
                                if (att.MessageId is not { } msgId || !myMessageIds.Contains(msgId))
                                    continue;
                                if (!AttachmentAuthority.CanRead(viewer, att, thread, sharedRoom.Room, plan.Org))
                                    continue;

                                var entryName = DownloadZip.EntryName(
                                    "chats/shared-my-attachments",
                                    att.FileName,
                                    usedSharedAttachments,
                                    att.FileExtension);
                                sharedMyAttachments.Add(new ExportedSharedAttachment(att, entryName));

                                if (!attachmentsByMessage.TryGetValue(msgId, out var attList))
                                {
                                    attList = [];
                                    attachmentsByMessage[msgId] = attList;
                                }
                                attList.Add(new SharedMessageAttachmentDto(
                                    att.Id,
                                    att.FileName,
                                    att.MediaType,
                                    att.Size,
                                    $"chats/shared-my-attachments/{entryName}"));
                            }

                            foreach (var msg in myMessages)
                            {
                                attachmentsByMessage.TryGetValue(msg.Id, out var msgAtts);
                                var dto = new SharedRoomMessageDto(
                                    sharedRoom.Room.Id,
                                    sharedRoom.Room.Name,
                                    thread.Id,
                                    thread.Title,
                                    msg.Id,
                                    msg.At,
                                    msg.EditedAt,
                                    msg.Text,
                                    msgAtts);
                                JsonSerializer.Serialize(writer, dto, JsonOptions);
                            }
                        }

                        // Export strictly caller's non-off-record personal-scope ChatArtifacts in this shared thread.
                        var rawThreadArtifacts = await chatArtifacts.ListForViewerAsync(thread.Id, viewer, plan.Org, ct);
                        var personalArtifacts = rawThreadArtifacts
                            .Where(a => string.Equals(a.Scope, personScope, StringComparison.Ordinal))
                            .ToList();
                        var filteredArtifacts = await DownloadZip.FilterOffRecordArtifactsAsync(
                            query,
                            personalArtifacts,
                            offRecordTurnIds,
                            offRecordMessageIds,
                            thread.SupersededTurns,
                            ct);
                        foreach (var art in filteredArtifacts)
                        {
                            var entryName = DownloadZip.EntryName(
                                "chats/shared-my-artifacts",
                                art.Title,
                                usedSharedArtifacts,
                                art.FileExtension);
                            var zipPath = $"chats/shared-my-artifacts/{entryName}";
                            sharedMyArtifacts.Add(new ExportedSharedArtifact(
                                art,
                                entryName,
                                new SharedArtifactDto(
                                    art.Id,
                                    sharedRoom.Room.Id,
                                    sharedRoom.Room.Name,
                                    thread.Id,
                                    thread.Title,
                                    art.Title,
                                    art.MediaType,
                                    art.Size,
                                    art.At,
                                    zipPath)));
                        }
                    }
                }
                writer.WriteEndArray();
                await writer.FlushAsync(ct);
            }
            await sharedStream.WriteAsync("\n"u8.ToArray(), ct);
            await sharedStream.DisposeAsync();
        }

        foreach (var exported in sharedMyAttachments)
        {
            var zipPath = $"chats/shared-my-attachments/{exported.EntryName}";
            await using var bytes = await files.OpenReadAsync(exported.Attachment.ThreadId, exported.Attachment.Id, ct);
            if (bytes is null)
            {
                missing.Add(new MissingFileNotice(zipPath, exported.Attachment.Id));
                continue;
            }
            await WriteStreamEntryAsync(archive, zipPath, bytes, ct);
        }

        if (sharedMyArtifacts.Count > 0)
        {
            await WriteJsonAsync(archive, "chats/shared-my-artifacts.json", sharedMyArtifacts.Select(a => a.Metadata).ToList(), ct);
            foreach (var exported in sharedMyArtifacts)
            {
                var zipPath = $"chats/shared-my-artifacts/{exported.EntryName}";
                await using var bytes = await files.OpenReadAsync(exported.Artifact.ThreadId, exported.Artifact.Id, ct);
                if (bytes is null)
                {
                    missing.Add(new MissingFileNotice(zipPath, exported.Artifact.Id));
                    continue;
                }
                await WriteStreamEntryAsync(archive, zipPath, bytes, ct);
            }
        }

        if (missing.Count > 0)
            await DownloadZip.WriteTextAsync(archive, MissingFilesEntry, BuildMissingFilesReport(missing), ct);

        await archive.DisposeAsync();
        return missing;
    }

    internal sealed class Result(Plan plan, string fileName, IDocumentStore store, IArtifactFileStore files, ILogger logger) : IResult
    {
        public async Task ExecuteAsync(HttpContext http)
        {
            try
            {
                var response = http.Response;
                response.ContentType = "application/zip";
                response.Headers.XContentTypeOptions = "nosniff";
                response.Headers.CacheControl = "private, no-store";
                response.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = fileName }.ToString();
                if (http.Features.Get<IHttpBodyControlFeature>() is { } bodyControl)
                    bodyControl.AllowSynchronousIO = true;

                var missing = await WriteAsync(plan, response.Body, store, files, http.RequestAborted);
                foreach (var item in missing)
                    logger.LogWarning("Exported file {ArtifactId} has no bytes and was omitted from the personal data export", item.ArtifactId);
            }
            catch (Exception e)
            {
                // Log only exception type — never file names, paths, or user content.
                if (!http.RequestAborted.IsCancellationRequested)
                    logger.LogError("A personal data export was aborted partway: {Failure}", e.GetType().Name);
                http.Abort();
            }
            finally
            {
                EndExport(plan.PersonId);
            }
        }
    }

    private static Task WriteJsonAsync<T>(ZipArchive archive, string name, T value, CancellationToken ct) =>
        DownloadZip.WriteTextAsync(archive, name, JsonSerializer.Serialize(value, JsonOptions) + "\n", ct);

    private static async Task WriteStreamEntryAsync(ZipArchive archive, string name, Stream source, CancellationToken ct)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        var stream = await entry.OpenAsync(ct);
        await source.CopyToAsync(stream, ct);
        await stream.DisposeAsync();
    }

    private static string SafeRelativePath(string rootFolder, string rawRelativePath, ISet<string> used)
    {
        var normalized = (rawRelativePath ?? "").Replace('\\', '/');
        var rawSegments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var cleanSegments = new List<string>(rawSegments.Length);
        foreach (var raw in rawSegments)
        {
            var trimmed = raw.Trim();
            if (trimmed is "" or "." or "..")
                continue;
            var cleaned = ArtifactTitles.Clean(trimmed, "item");
            if (cleaned.All(c => c == '.'))
                continue;
            cleanSegments.Add(cleaned);
        }

        if (cleanSegments.Count == 0)
            cleanSegments.Add("file");

        var leaf = cleanSegments[^1];
        var subDirs = cleanSegments.Count > 1 ? string.Join('/', cleanSegments[..^1]) : "";
        var folder = string.IsNullOrEmpty(subDirs) ? rootFolder : $"{rootFolder}/{subDirs}";
        var uniqueLeaf = DownloadZip.EntryName(folder, leaf, used);
        return $"{folder}/{uniqueLeaf}";
    }

    private static string? FormatPlatform(string? os, string? arch) => (os, arch) switch
    {
        ({ Length: > 0 } o, { Length: > 0 } a) => $"{o}/{a}",
        ({ Length: > 0 } o, _) => o,
        (_, { Length: > 0 } a) => a,
        _ => null,
    };

    private static string? ScrubUrlCredentials(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed) && !string.IsNullOrEmpty(parsed.UserInfo))
        {
            var builder = new UriBuilder(parsed) { UserName = "", Password = "" };
            return builder.Uri.AbsoluteUri;
        }
        return url.Trim();
    }

    private static bool IsSamePerson(string? candidateId, Guid personId) =>
        !string.IsNullOrWhiteSpace(candidateId)
        && Guid.TryParse(candidateId, out var parsed)
        && parsed == personId;

    private static string BuildMissingFilesReport(IReadOnlyList<MissingFileNotice> missing)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Files Omitted From This Export");
        sb.AppendLine("==============================");
        sb.AppendLine();
        sb.AppendLine("The following file entries had metadata recorded in Meshstead, but their backing bytes were not available in file storage when this archive was created:");
        sb.AppendLine();
        foreach (var item in missing)
            sb.Append("- ").AppendLine(item.EntryPath);
        return sb.ToString();
    }

    private static string BuildReadme(Plan plan)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Meshstead Personal Data Export");
        sb.AppendLine("==============================");
        sb.AppendLine();
        sb.Append("Exported at: ").AppendLine(plan.ExportedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture));
        sb.Append("Format version: ").AppendLine(FormatVersion.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine();
        sb.AppendLine("What is included:");
        sb.AppendLine("- manifest.json: machine-readable summary of this export.");
        sb.AppendLine("- profile.json: your profile details and preferences.");
        sb.AppendLine("- chats/private/ and chats/direct/: transcripts, shared files, and attachments from your private and direct chats (off-the-record messages and artifacts excluded).");
        sb.AppendLine("- chats/shared-my-messages.json & chats/shared-my-attachments/: your own messages and attachments in shared rooms you currently belong to (coworkers' messages and rooms you have already left are excluded).");
        sb.AppendLine("- memories/: your personal saved memories and visible learned memories from your private home or about you.");
        sb.AppendLine("- lists/: your personal lists in JSON and Markdown.");
        sb.AppendLine("- skills/: your private skills and version history.");
        sb.AppendLine("- jobs/: your scheduled jobs and recent run history.");
        sb.AppendLine("- apps/: your personal Meshstead Apps (HTML bundle, key-value state, and uploaded files; per-app SQLite databases at app-dbs/<appId>/data.db are not included).");
        sb.AppendLine("- knowledge/: your personal knowledge collections and documents.");
        sb.AppendLine("- boards/: your personal Kanban boards/cards/comments, plus your own comments on shared boards.");
        sb.AppendLine("- devices/, channels/, integrations/, workspaces/, agents/, approvals/, preferences/, rooms/: metadata for your personal resources.");
        sb.AppendLine();
        sb.AppendLine("What is intentionally excluded for security and privacy:");
        foreach (var item in ExcludedSummary)
            sb.Append("- ").AppendLine(item);
        return sb.ToString();
    }

    // ---- Explicit Safe Export DTOs (zero secrets / credentials / hashes) ----

    internal sealed record ManifestDto(
        int FormatVersion,
        DateTimeOffset ExportedAt,
        Guid PersonId,
        Guid OrgId,
        IReadOnlyList<string> IncludedCategories,
        IReadOnlyList<string> ExcludedSummary);

    internal sealed record ProfileDto(
        Guid Id,
        Guid OrgId,
        string DisplayName,
        string? Email,
        bool EmailVerified,
        DateTimeOffset? EmailVerifiedAt,
        bool EmailDigestEnabled,
        string Role,
        string TimeZone,
        string? Location,
        string Units,
        string? About,
        DateTimeOffset? CreatedAt);

    internal sealed record MailCalAccountDto(
        Guid Id,
        string Label,
        string Kind,
        string AccountAddress,
        string Endpoint,
        bool UseTls,
        string? SmtpEndpoint,
        bool SmtpUseTls,
        string? DefaultCalendarId,
        bool SupportsMail,
        bool SupportsCalendar,
        string MailAccessMode,
        bool AllowInSharedRoomsWithApproval,
        DateTimeOffset ConnectedAt,
        DateTimeOffset UpdatedAt);

    internal sealed record UserDeviceDto(
        Guid Id,
        string Name,
        string? Platform,
        string? Os,
        string? Arch,
        string? ClientVersion,
        DateTimeOffset CreatedAt,
        DateTimeOffset? LastSeenAt,
        DateTimeOffset? RevokedAt);

    internal sealed record ChannelAccountDto(
        Guid Id,
        string ChannelId,
        string ExternalUserId,
        string ExternalSpaceId,
        string? ExternalDisplay,
        bool DeliveryEnabled,
        string? ActiveAgentId,
        Guid? ActiveRoomId,
        Guid? ActiveThreadId,
        IReadOnlyList<string> ActivatedAgentBots,
        DateTimeOffset LinkedAt,
        DateTimeOffset? LastInboundAt,
        DateTimeOffset? LastDeliveredAt);

    internal sealed record RoomNotificationPrefDto(Guid RoomId, string Level, DateTimeOffset? MutedUntil);

    internal sealed record ThreadNotificationPrefDto(Guid ThreadId, Guid RoomId, string Level, DateTimeOffset? MutedUntil);

    internal sealed record ChatFolderExportDto(Guid Id, string Name, DateTimeOffset CreatedAt);

    internal sealed record PinnedRoomExportDto(Guid RoomId, DateTimeOffset PinnedAt);

    internal sealed record PinnedThreadExportDto(Guid ThreadId, DateTimeOffset PinnedAt);

    internal sealed record RoomFolderAssignmentExportDto(Guid RoomId, Guid FolderId);

    internal sealed record ChatOrganizationDto(
        IReadOnlyList<ChatFolderExportDto> Folders,
        IReadOnlyList<PinnedRoomExportDto> PinnedRooms,
        IReadOnlyList<PinnedThreadExportDto> PinnedThreads,
        IReadOnlyList<RoomFolderAssignmentExportDto> RoomFolders);

    internal sealed record JobScheduleDto(string? Cron, DateTimeOffset? Once);

    internal sealed record JobCheckDto(IReadOnlyList<string> Fetch, string? Script);

    internal sealed record JobArrivalDto(
        string Source,
        string Mode,
        Guid? AccountId,
        string? Folder,
        string? FromFilter,
        string? SubjectFilter,
        bool UnreadOnly,
        int LookaheadHours,
        int PollIntervalMinutes,
        string? EventFilter);

    internal sealed record JobLastDto(
        DateTimeOffset DueAt,
        DateTimeOffset RanAt,
        string Outcome,
        string? Error,
        DateTimeOffset? EndedAt,
        long TokensUsed);

    internal sealed record JobRunRecordDto(
        Guid RunId,
        DateTimeOffset DueAt,
        DateTimeOffset StartedAt,
        DateTimeOffset EndedAt,
        string Outcome,
        long TokensUsed,
        string? Error);

    internal sealed record JobDto(
        Guid Id,
        string Agent,
        string Name,
        JobScheduleDto Schedule,
        string TimeZone,
        string? Instruction,
        JobCheckDto? Check,
        JobArrivalDto? Arrival,
        string State,
        bool Notify,
        bool Yolo,
        bool AllowCodeShip,
        bool DenyAndCarryOn,
        Guid? TargetRoomId,
        IReadOnlyList<string> AuthorizedSecretNames,
        DateTimeOffset? NextRunAt,
        DateTimeOffset? DoneAt,
        string? PausedWhy,
        JobLastDto? Last,
        IReadOnlyList<JobRunRecordDto> RecentRuns);

    internal sealed record StandingApprovalDto(
        Guid Id,
        string Tool,
        string Target,
        string Key,
        string Label,
        bool Active,
        DateTimeOffset CreatedAt,
        DateTimeOffset? RevokedAt);

    internal sealed record MemoryDto(
        Guid Id,
        string Scope,
        string Text,
        string Agent,
        bool AllAgents,
        Guid? ThreadId,
        DateTimeOffset At);

    internal sealed record LearnedMemoryDto(
        Guid Id,
        string Agent,
        string Home,
        Guid ThreadId,
        string Text,
        Guid? About,
        DateTimeOffset At);

    internal sealed record SkillVersionDto(
        Guid Id,
        int Number,
        string Kind,
        string By,
        DateTimeOffset At,
        string Name,
        string Description,
        string Body,
        IReadOnlyList<string> Files,
        DateTimeOffset? UndoneAt);

    internal sealed record SkillDto(
        Guid Id,
        string Name,
        string Description,
        string Agent,
        string Reach,
        int Version,
        bool Imported,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        DateTimeOffset? DeletedAt,
        IReadOnlyList<SkillVersionDto> Versions);

    internal sealed record AppStateDto(string Key, string ValueJson, DateTimeOffset UpdatedAt);

    internal sealed record AppFileDto(
        Guid Id,
        string FileName,
        string ContentType,
        long SizeBytes,
        string Sha256,
        DateTimeOffset CreatedAt,
        string ExportPath);

    internal sealed record AppDto(
        Guid Id,
        string Slug,
        string Name,
        string Description,
        string Icon,
        int CurrentVersion,
        long BundleBytes,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        int StateKeyCount,
        IReadOnlyList<AppFileDto> Files);

    internal sealed record KnowledgeCollectionDto(
        Guid Id,
        string Slug,
        string Name,
        string Description,
        string SourceKind,
        string? GitRepoUrl,
        string? GitBranch,
        string? PathPrefix,
        int SyncIntervalMinutes,
        int DocumentCount,
        int ChunkCount,
        long TotalBytes,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt);

    internal sealed record KnowledgeDocumentDto(
        Guid Id,
        string Path,
        string ExportPath,
        string Title,
        string? SourceUrl,
        string ContentType,
        IReadOnlyList<string> Tags,
        IReadOnlyList<string> Aliases,
        IReadOnlyList<string> Links,
        int ByteCount,
        DateTimeOffset UpdatedAt);

    internal sealed record SshWorkspaceTargetDto(
        Guid Id,
        string Name,
        string Host,
        int Port,
        string Username,
        string RootPath,
        string PublicKeyLine,
        string PinnedHostKeyType,
        string PinnedHostKeyFingerprint,
        bool IsInternalHost,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        DateTimeOffset? LastVerifiedAt);

    internal sealed record WorkspaceBindingDto(
        Guid Id,
        string WorkspaceKey,
        string TargetKind,
        Guid? DeviceId,
        Guid? SshTargetId,
        string RootAlias,
        string? WorktreeBranch,
        string GitCheckpointMode,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt);

    internal sealed record ExternalAgentSummaryDto(
        Guid DeviceId,
        string DeviceName,
        string AcpAgentSlug,
        string PresetKind,
        string? DefaultWorkspaceRootAlias,
        IReadOnlyList<string>? LoopbackMcpTools,
        bool EnableLoopbackMcp);

    internal sealed record PersonalAgentDto(
        string Id,
        string DisplayName,
        string Soul,
        string Role,
        string Runtime,
        DateTimeOffset? ArchivedAt,
        ExternalAgentSummaryDto? External);

    internal sealed record ListItemDto(Guid Id, string Text, bool Done, DateTimeOffset AddedAt);

    internal sealed record SharedListDto(Guid Id, string Name, DateTimeOffset UpdatedAt, IReadOnlyList<ListItemDto> Items);

    internal sealed record AcceptanceCriterionDto(Guid Id, string Text, bool Checked);

    internal sealed record BoardCommentDto(Guid Id, string AuthorKind, string AuthorName, string Body, DateTimeOffset CreatedAt);

    internal sealed record PersonalCardDto(
        Guid Id,
        int Number,
        string Title,
        string Description,
        string Column,
        int Position,
        string Priority,
        IReadOnlyList<string> Labels,
        IReadOnlyList<AcceptanceCriterionDto> AcceptanceCriteria,
        string? BlockedReason,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        IReadOnlyList<BoardCommentDto> Comments);

    internal sealed record PersonalBoardDto(
        Guid Id,
        string Name,
        string Description,
        bool Archived,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        IReadOnlyList<PersonalCardDto> Cards);

    internal sealed record SharedBoardCommentDto(Guid Id, Guid BoardId, Guid CardId, string Body, DateTimeOffset CreatedAt);

    internal sealed record RoomDto(Guid Id, string Name, string Kind, DateTimeOffset? JoinedAt, DateTimeOffset? ArchivedAt, int ChatRetentionDays = 0);

    internal sealed record SharedMessageAttachmentDto(string Id, string FileName, string MediaType, long Size, string ExportPath);

    internal sealed record SharedRoomMessageDto(
        Guid RoomId,
        string RoomName,
        Guid ThreadId,
        string ThreadTitle,
        Guid MessageId,
        DateTimeOffset At,
        DateTimeOffset? EditedAt,
        string Text,
        IReadOnlyList<SharedMessageAttachmentDto>? Attachments);

    internal sealed record SharedArtifactDto(
        string Id,
        Guid RoomId,
        string RoomName,
        Guid ThreadId,
        string ThreadTitle,
        string Title,
        string MediaType,
        long Size,
        DateTimeOffset At,
        string ExportPath);
}
