using Marten;
using Marten.Patching;
using Meshstead.Agent.Boards;
using Meshstead.Agents;
using Meshstead.ApiKeys;
using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Auth;
using Meshstead.Boards;
using Meshstead.Channels;
using Meshstead.Config;
using Meshstead.Connections;
using Meshstead.Delivery;
using Meshstead.Devices;
using Meshstead.Egress;
using Meshstead.Jobs;
using Meshstead.Knowledge;
using Meshstead.MailCalendar;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Messages.Apps;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Skills;
using Meshstead.Tools;
using Meshstead.Tools.BrowserProfiles;
using Meshstead.Tools.Mcp;
using Meshstead.Vault;
using Meshstead.Web.Chat;
using Meshstead.Web.Skills;
using Meshstead.WorkspaceBindings;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Lifecycle;

/// <summary>Durably erases a deactivated person's private data and anonymizes shared references. Safe to repeat.</summary>
[MessageIdentity("meshstead.person.erase.v1")]
public sealed record ErasePerson(Guid PersonId);

public static class ErasePersonHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<Exception>().ScheduleRetry(WorkspaceRemoval.Retries);

    public static void OnException(Exception e, ErasePerson m, Envelope envelope, ILogger<ErasePerson> log)
    {
        log.LogWarning(
            "Erasing person {PersonId} failed on attempt {Attempt}: {ExceptionType}",
            m.PersonId,
            envelope.Attempts,
            e.GetType().FullName);
        throw new PersonEraseFailedException(m.PersonId);
    }

    public static async Task<OutgoingMessages> Handle(
        ErasePerson m,
        IDocumentSession session,
        TimeProvider clock,
        CheckpointStore checkpoints,
        Preview.PreviewSessionStore previews,
        IArtifactFileStore files,
        IOrgSnapshotSource snapshots,
        ConnectionStore connectionStore,
        UserSecretStore userSecrets,
        McpServerStore mcpServers,
        McpOAuthTokenStore mcpTokens,
        MailCalAccountStore mailCalAccounts,
        BrowserProfileStore browserProfiles,
        SshWorkspaceTargetStore sshTargets,
        OAuthRevocationStore revocations,
        IOAuthAppCatalog oauthCatalog,
        IOAuthClientResolver oauthClients,
        IEnumerable<IConnectionKind> connectionKinds,
        CancellationToken ct)
    {
        var personId = m.PersonId;
        var erasure = await session.LoadAsync<PersonErasure>(personId, ct);
        if (erasure is null)
            return [];

        var orgId = erasure.OrgId;
        var now = clock.GetUtcNow();

        var batch1 = session.CreateBatchQuery();
        var memberRoomsRead = batch1.Query<Room>()
            .Where(r => r.OrgId == orgId && r.People.Contains(personId))
            .ToList();
        var orgPeopleRead = batch1.Query<Person>()
            .Where(p => p.OrgId == orgId)
            .ToList();
        await batch1.Execute(ct);

        var memberRooms = await memberRoomsRead;
        var orgPeople = await orgPeopleRead;
        var peopleById = orgPeople.ToDictionary(p => p.Id);

        var discoveredRoomsToErase = memberRooms
            .Where(r => r.Kind == RoomKind.Private
                || (r.Kind == RoomKind.Direct && AllParticipantsErased(r, personId, peopleById)))
            .ToList();
        var discoveredRoomsById = discoveredRoomsToErase.ToDictionary(r => r.Id);
        var roomsToEraseIds = erasure.ErasedRoomIds.ToHashSet();
        var erasureDirty = false;

        foreach (var room in discoveredRoomsToErase)
        {
            if (roomsToEraseIds.Add(room.Id))
            {
                erasure.ErasedRoomIds.Add(room.Id);
                erasureDirty = true;
            }
            if (room.DeletingAt is null)
            {
                room.DeletingAt = now;
                session.Update(room);
            }
        }

        if (await NextChatAsync(session, roomsToEraseIds, ct) is { } chat)
        {
            if (erasureDirty)
                session.Update(erasure);
            return await RetireChatAsync(chat, erasure, session, now, ct);
        }

        var personScope = Scope.Person(new PersonId(personId)).ToString();
        var erasedRoomScopes = roomsToEraseIds
            .Select(id => Scope.Room(new RoomId(id)).ToString())
            .ToHashSet(StringComparer.Ordinal);
        string[] allScopesToErase = [personScope, .. erasedRoomScopes];

        var batch2 = session.CreateBatchQuery();
        var targetPersonRead = batch2.Load<Person>(personId);
        var orgGroupsRead = batch2.Query<OrgGroup>()
            .Where(g => g.OrgId == orgId)
            .ToList();
        var orgAgentsRead = batch2.Query<AgentDefinition>()
            .Where(a => a.OrgId == orgId)
            .ToList();
        var standingRulesRead = batch2.Query<StandingApprovalRule>()
            .Where(r => r.OrgId == orgId && (r.Owner == personId || allScopesToErase.Contains(r.Target)))
            .ToList();
        var extConfigRead = batch2.Load<ExternalMemoryConfig>(orgId);
        var roomLinkedBoardsRead = roomsToEraseIds.Count > 0
            ? batch2.Query<WorkBoard>()
                .Where(b => b.OrgId == orgId)
                .ToList()
            : null;
        await batch2.Execute(ct);

        var targetPerson = await targetPersonRead;
        var orgGroups = await orgGroupsRead;
        var orgAgents = await orgAgentsRead;
        var standingRules = await standingRulesRead;
        var extConfig = await extConfigRead;
        var allOrgBoardsForRooms = roomLinkedBoardsRead is not null ? await roomLinkedBoardsRead : [];

        // Re-check for any thread created after the first check before staging final deletions.
        if (await NextChatAsync(session, roomsToEraseIds, ct) is { } lateChat)
        {
            if (erasureDirty)
                session.Update(erasure);
            return await RetireChatAsync(lateChat, erasure, session, now, ct);
        }

        var firstTime = erasure.CompletedAt is null;
        var messages = new OutgoingMessages();

        // 1. External memory cascades (evaluated BEFORE removing private BankMappings from ExternalMemoryConfig).
        var hasExternalMemory = extConfig is { ProviderKind: not ExternalMemoryProviderKind.None };
        if (hasExternalMemory)
        {
            var externalNoteIds = await MemoryStore.IdsInScopeAsync(session, orgId, personScope, ct);
            var externalPrivateLearned = await LearnedStore.ListForHomeEraseAsync(session, orgId, personScope, ct);
            var externalAboutLearned = await LearnedStore.ListAboutPersonForEraseAsync(session, orgId, personId, ct);
            var orgSnap = await snapshots.GetAsync(new OrgId(orgId), ct);

            var privateDocIds = externalNoteIds.Select(ExternalMemoryDocumentId.ForNote)
                .Concat(externalPrivateLearned.Select(r => ExternalMemoryDocumentId.ForLearned(r.Id)))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (firstTime || privateDocIds.Count > 0)
            {
                messages.Add(new ForgetExternalMemory(
                    orgId,
                    ExternalMemoryScopeKey.ForPrivate(orgId, personId),
                    privateDocIds,
                    PersonId: personId,
                    IsPrivateChat: true,
                    DeleteEntireBank: firstTime));
            }

            var mappedAgents = extConfig!.BankMappings
                .Where(bm => string.Equals(bm.TargetKind, "private", StringComparison.OrdinalIgnoreCase)
                    && bm.TargetId == personId
                    && !string.IsNullOrWhiteSpace(bm.AgentId))
                .Select(bm => bm.AgentId!.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var candidateAgentIds = orgAgents.Select(a => a.Id)
                .Concat(discoveredRoomsToErase.SelectMany(r => r.Agents))
                .Concat(externalPrivateLearned.Select(r => r.Agent))
                .Concat(mappedAgents)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            foreach (var agentId in candidateAgentIds)
            {
                if (!extConfig.IsolatePrivateByAgent && !mappedAgents.Contains(agentId))
                    continue;

                var agentDocIds = externalNoteIds.Select(ExternalMemoryDocumentId.ForNote)
                    .Concat(externalPrivateLearned.Where(r => string.Equals(r.Agent, agentId, StringComparison.Ordinal)).Select(r => ExternalMemoryDocumentId.ForLearned(r.Id)))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                if (firstTime || agentDocIds.Count > 0)
                {
                    messages.Add(new ForgetExternalMemory(
                        orgId,
                        ExternalMemoryScopeKey.ForPrivateAgent(orgId, personId, agentId),
                        agentDocIds,
                        AgentId: agentId,
                        PersonId: personId,
                        IsPrivateChat: true,
                        DeleteEntireBank: firstTime));
                }
            }

            var nonPrivateAboutRows = externalAboutLearned
                .Where(r => !string.Equals(r.Home, personScope, StringComparison.Ordinal) && !erasedRoomScopes.Contains(r.Home))
                .ToList();
            if (nonPrivateAboutRows.Count > 0)
            {
                var roomCache = memberRooms.ToDictionary(r => r.Id);
                foreach (var group in nonPrivateAboutRows.GroupBy(r => (r.Home, r.Agent)))
                {
                    IReadOnlySet<Guid>? audienceGroups = null;
                    if (Scope.TryParse(group.Key.Home, out var parsedHome)
                        && parsedHome.Kind == ScopeKind.Room
                        && Guid.TryParse(parsedHome.Id, out var homeRoomId))
                    {
                        if (!roomCache.TryGetValue(homeRoomId, out var homeRoom))
                        {
                            homeRoom = await session.LoadAsync<Room>(homeRoomId, ct);
                            if (homeRoom is not null)
                                roomCache[homeRoomId] = homeRoom;
                        }
                        if (homeRoom is not null)
                        {
                            audienceGroups = ExternalMemoryBankResolver.CommonGroupIds(
                                homeRoom.People.Select(p => new PersonId(p)).ToHashSet(),
                                orgSnap);
                        }
                    }

                    var target = ExternalMemoryBankResolver.ResolveTarget(orgId, group.Key.Home, group.Key.Agent, audienceGroups);
                    if (target is null)
                        continue;

                    messages.Add(new ForgetExternalMemory(
                        orgId,
                        target.ScopeKey,
                        [.. group.Select(r => ExternalMemoryDocumentId.ForLearned(r.Id)).Distinct(StringComparer.Ordinal)],
                        AgentId: target.AgentId,
                        PersonId: target.PersonId,
                        RoomId: target.RoomId,
                        IsPrivateChat: target.IsPrivateChat,
                        SharedAgentMemory: target.SharedAgentMemory,
                        ExcludePrivateWritesFromShared: target.ExcludePrivateWritesFromShared,
                        AudienceGroupIds: target.AudienceGroupIds,
                        DeleteEntireBank: false));
                }
            }

            foreach (var erasedRoomId in roomsToEraseIds)
            {
                if (discoveredRoomsById.TryGetValue(erasedRoomId, out var liveRoom) && liveRoom.Kind == RoomKind.Private)
                    continue;

                var roomScope = Scope.Room(new RoomId(erasedRoomId)).ToString();
                var roomNoteIds = await MemoryStore.IdsInScopeAsync(session, orgId, roomScope, ct);
                var roomLearned = await LearnedStore.ListForHomeEraseAsync(session, orgId, roomScope, ct);
                var roomDocIds = roomNoteIds.Select(ExternalMemoryDocumentId.ForNote)
                    .Concat(roomLearned.Select(r => ExternalMemoryDocumentId.ForLearned(r.Id)))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var isFirstPassDirect = firstTime && liveRoom is { Kind: RoomKind.Direct };
                if (isFirstPassDirect || roomDocIds.Count > 0)
                {
                    messages.Add(new ForgetExternalMemory(
                        orgId,
                        ExternalMemoryScopeKey.ForRoom(orgId, erasedRoomId),
                        roomDocIds,
                        RoomId: erasedRoomId,
                        IsPrivateChat: false,
                        DeleteEntireBank: isFirstPassDirect));
                }
            }
        }

        // 2. Person-scoped chat artifact files (any outside erased private/direct rooms).
        var personChatArtifacts = await ChatArtifactStore.ListInScopeForEraseAsync(session, orgId, personScope, ct);
        foreach (var artifact in personChatArtifacts)
        {
            if (ArtifactIds.IsValid(artifact.Id))
            {
                // Idiom deviation: matches DeleteThreadHandler — idempotent artifact file deletion runs pre-commit while
                // ChatArtifact rows still identify the files, inside this ScheduleRetry(WorkspaceRemoval.Retries) handler.
                await files.DeleteAsync(artifact.ThreadId, artifact.Id);
            }
            session.Delete<ChatArtifact>(artifact.Id);
        }

        // 3. Personal apps, knowledge collections, and Kanban boards.
        var personalApps = await AppStore.ListPersonalForEraseAsync(session, orgId, personId, ct);
        foreach (var app in personalApps)
        {
            AppStore.StageDeleteApp(session, app.Id);
            messages.Add(new DeleteAppBundles(app.Id));
        }

        var personalCollections = await KnowledgeStore.ListPersonalForEraseAsync(session, orgId, personId, ct);
        var personalCollectionIds = personalCollections.Select(c => c.Id).ToHashSet();
        foreach (var col in personalCollections)
        {
            KnowledgeStore.StageDeleteCollection(session, col.Id);
            if (col.Source.Kind == KnowledgeSourceKind.Git)
                messages.Add(new DeleteKnowledgeClone(col.Id));
        }

        var personalBoards = await BoardStore.ListPersonalForEraseAsync(session, orgId, personId, ct);
        var personalBoardIds = personalBoards.Select(b => b.Id).ToHashSet();
        var personalBoardIdArray = personalBoardIds.ToArray();
        var personalCards = await BoardStore.ListCardsForBoardsAsync(session, orgId, personalBoardIds, ct);
        if (personalBoardIdArray.Length > 0)
            session.DeleteWhere<WorkCardCommentRecord>(c => c.OrgId == orgId && personalBoardIdArray.Contains(c.BoardId));
        foreach (var card in personalCards)
        {
            messages.Add(new CardDeleted(card.Id));
            session.Delete<CardWorkflowSaga>(card.Id);
            session.Delete<WorkCard>(card.Id);
        }
        foreach (var board in personalBoards)
            session.Delete<WorkBoard>(board.Id);

        // 4. Secrets, connections, personal devices, agents, and workspaces.
        var orgIdVal = new OrgId(orgId);
        var personIdVal = new PersonId(personId);
        var personalConnections = await connectionStore.ListAsync(orgIdVal, personIdVal, ct);
        var personalMcpTokens = await mcpTokens.ListForPersonAsync(orgIdVal, personIdVal, ct);
        var personalMailCal = await mailCalAccounts.ListAsync(orgIdVal, personIdVal, ct);

        // Stage durable upstream OAuth grant revocations BEFORE deleting the source credentials.
        // PendingOAuthRevocation blobs use Owner = Guid.Empty so the person-owned SecretBlob backstop below preserves them.
        foreach (var conn in personalConnections)
        {
            if (await revocations.PrepareForConnectionAsync(conn, connectionStore, connectionKinds, oauthClients, now, ct) is { } rev)
            {
                rev.Execute(session);
                messages.Add(rev.Message);
            }
        }
        if (personalMcpTokens.Count > 0)
        {
            var serversById = (await mcpServers.ListAsync(orgIdVal, ct)).ToDictionary(s => s.Id);
            foreach (var rev in await revocations.PrepareForMcpTokensAsync(personalMcpTokens, serversById, mcpTokens, mcpServers, now, ct))
            {
                rev.Execute(session);
                messages.Add(rev.Message);
            }
        }
        foreach (var rev in await revocations.PrepareForMailCalAccountsAsync(personalMailCal, mailCalAccounts, oauthCatalog, now, ct))
        {
            rev.Execute(session);
            messages.Add(rev.Message);
        }

        foreach (var conn in personalConnections)
            ConnectionStore.RemoveOp(conn).Execute(session);
        foreach (var op in UserSecretStore.RemoveOps(await userSecrets.ListAsync(orgIdVal, personIdVal, ct)))
            op.Execute(session);
        foreach (var op in McpOAuthTokenStore.RemoveOps(personalMcpTokens))
            op.Execute(session);
        foreach (var op in MailCalAccountStore.RemoveOps(personalMailCal))
            op.Execute(session);
        foreach (var op in BrowserProfileStore.RemoveOps(await browserProfiles.ListForOwnerAsync(session, orgId, personId, ct)))
            op.Execute(session);

        var deviceStore = new UserDeviceStore(session);
        var personalDevices = await deviceStore.ListPersonalForEraseAsync(orgId, personId, ct);
        var personalDeviceIds = personalDevices.Select(d => d.Id).ToHashSet();

        var workspaceBindingStore = new WorkspaceBindingStore(session);
        var personalSshTargets = await sshTargets.ListPersonalAsync(orgId, personId, ct);
        var deletedBindingIds = new HashSet<Guid>();
        foreach (var sshTarget in personalSshTargets)
        {
            foreach (var sshBinding in await workspaceBindingStore.ListBySshTargetAsync(orgId, sshTarget.Id, ct))
            {
                if ((sshBinding.RoomId is null || roomsToEraseIds.Contains(sshBinding.RoomId.Value))
                    && deletedBindingIds.Add(sshBinding.Id))
                {
                    session.Delete<WorkspaceBinding>(sshBinding.Id);
                }
            }
            if (sshTarget.SecretBlobId != Guid.Empty)
                session.Delete<SecretBlob>(sshTarget.SecretBlobId);
            session.Delete<SshWorkspaceTarget>(sshTarget.Id);
        }

        // PutRoomWorkspaceBinding stamps OwnerPersonId = caller.Id on shared-room (r-*) bindings too.
        // Only tear down personal (RoomId == null, p-<personId>-*) or erased-room bindings; leave surviving
        // shared-room WorkspaceHost/org-SSH bindings untouched, and never add surviving r-* keys to workspaceKeys.
        var ownedBindings = await workspaceBindingStore.ListByOwnerAsync(orgId, personId, ct);
        var personalOrErasedRoomBindings = new List<WorkspaceBinding>();
        foreach (var binding in ownedBindings)
        {
            var isPersonalBinding = binding.RoomId is null
                && WorkspaceKey.PersonOf(binding.WorkspaceKey) == personId;
            var isErasedRoomBinding = binding.RoomId is { } boundRoomId
                && roomsToEraseIds.Contains(boundRoomId);
            var usesErasedPersonalDevice = binding.DeviceId != Guid.Empty
                && personalDeviceIds.Contains(binding.DeviceId);

            if (!isPersonalBinding && !isErasedRoomBinding && !usesErasedPersonalDevice)
                continue;

            if (binding.DeviceId != Guid.Empty
                && binding.TargetKind is WorkspaceTargetKind.NodeWorktree or WorkspaceTargetKind.NodeDirect or WorkspaceTargetKind.NodeClone)
            {
                messages.Add(new CleanupNodeWorkspace(
                    binding.OrgId,
                    binding.OwnerPersonId,
                    binding.DeviceId,
                    binding.WorkspaceKey,
                    (int)binding.TargetKind,
                    binding.RootAlias));
            }
            if (deletedBindingIds.Add(binding.Id))
                session.Delete<WorkspaceBinding>(binding.Id);

            if (isPersonalBinding || isErasedRoomBinding)
                personalOrErasedRoomBindings.Add(binding);
        }

        // Backstop for any remaining person-owned SecretBlob rows.
        session.DeleteWhere<SecretBlob>(b => b.OrgId == orgId && b.Owner == personId);

        foreach (var device in personalDevices)
        {
            if (device.RevokedAt is null)
                messages.Add(new UserDeviceRevoked(orgId, personId, device.Id));
            session.Delete<UserDevice>(device.Id);
        }

        var externalSessionStore = new ExternalAgentSessionStore(session);
        foreach (var op in ExternalAgentSessionStore.DeleteOps(await externalSessionStore.ListByOwnerAsync(orgId, personId, ct)))
            op.Execute(session);

        foreach (var agent in orgAgents)
        {
            if (agent.OwnerPersonId == personId && agent.Runtime == AgentRuntimeKind.ExternalAcp)
            {
                session.Delete<AgentDefinition>(agent.Id);
                continue;
            }

            if (personalCollectionIds.Count > 0 && agent.KnowledgeCollectionIds.RemoveAll(personalCollectionIds.Contains) > 0)
                session.Store(agent);
        }

        var workspaceKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var agent in orgAgents)
        {
            if (WorkspaceKey.IsValid(WorkspaceKey.ForPerson(personId, agent.Id)))
                workspaceKeys.Add(WorkspaceKey.ForPerson(personId, agent.Id));
        }
        foreach (var room in discoveredRoomsToErase)
        {
            foreach (var agentId in room.Agents.Concat(room.FormerAgents))
            {
                var candidate = room.Kind == RoomKind.Private
                    ? WorkspaceKey.ForPerson(personId, agentId)
                    : WorkspaceKey.ForRoom(room.Id, agentId);
                if (WorkspaceKey.IsValid(candidate))
                    workspaceKeys.Add(candidate);
            }
        }
        foreach (var erasedRoomId in roomsToEraseIds)
            workspaceKeys.Add(WorkspaceKey.ForRoom(erasedRoomId));
        foreach (var binding in personalOrErasedRoomBindings)
        {
            if (WorkspaceKey.IsValid(binding.WorkspaceKey))
                workspaceKeys.Add(binding.WorkspaceKey);
        }
        foreach (var checkpointWs in await checkpoints.WorkspacesOfScopeAsync(orgId, personScope, ct))
        {
            if (WorkspaceKey.IsValid(checkpointWs))
                workspaceKeys.Add(checkpointWs);
        }

        checkpoints.DeleteCheckpointsOfScope(session, personScope);
        foreach (var ws in workspaceKeys)
        {
            checkpoints.DeleteCheckpointsOfWorkspace(session, ws);
            session.DeleteWhere<WorkspaceEgressGrant>(g => g.OrgId == orgId && g.WorkspaceKey == ws);
            // Idiom deviation: idempotent in-memory preview-token revocation runs alongside the durable RemoveWorkspace cascade
            // so active preview tokens stop immediately even before the sandbox worker processes the message.
            previews.RevokeForWorkspace(ws);
            messages.Add(new RemoveWorkspace(ws));
            if (firstTime)
                messages.Add(new RemoveWorkspace(ws).DelayedFor(DeleteThreadHandler.SweepDelay));
        }

        // 5. Remaining EraseOwned Marten document families.
        session.DeleteWhere<UserSession>(s => s.PersonId == personId);
        session.DeleteWhere<UserTotp>(t => t.PersonId == personId);
        session.DeleteWhere<ExternalLoginLink>(l => l.OrgId == orgId && l.PersonId == personId);
        session.DeleteWhere<Invite>(i => i.PersonId == personId);
        session.DeleteWhere<EmailVerificationToken>(t => t.PersonId == personId);
        session.DeleteWhere<OidcFlowState>(s => s.OrgId == orgId && (s.LinkPersonId == personId || s.ReauthPersonId == personId));
        session.DeleteWhere<OAuthConnectFlowState>(s => s.OrgId == orgId && s.PersonId == personId);
        session.DeleteWhere<PersonalApiKey>(k => k.OrgId == orgId && k.PersonId == personId);

        session.DeleteWhere<VaultRequest>(v => v.OrgId == orgId && v.TargetPersonId == personId);
        session.DeleteWhere<AdminConfigRequest>(r => r.OrgId == orgId && r.TargetPersonId == personId);
        session.DeleteWhere<MailCalConfigRequest>(r => r.OrgId == orgId && r.TargetPersonId == personId);

        session.DeleteWhere<DevicePairingCode>(c => c.OrgId == orgId && c.PersonId == personId);
        session.DeleteWhere<PushDevice>(d => d.OrgId == orgId && d.PersonId == personId);
        session.DeleteWhere<ChannelAccount>(a => a.OrgId == orgId && a.PersonId == personId);
        session.DeleteWhere<ChannelLinkCode>(c => c.OrgId == orgId && c.PersonId == personId);
        session.DeleteWhere<ChannelApprovalAction>(a => a.OrgId == orgId && a.PersonId == personId);
        session.DeleteWhere<ChannelMessageLink>(l => l.OrgId == orgId && l.PersonId == personId);
        session.DeleteWhere<ChannelTopicLink>(t => t.OrgId == orgId && t.PersonId == personId);
        session.DeleteWhere<Meshstead.Delivery.Delivery>(d => d.PersonId == personId);

        session.DeleteWhere<HiddenThread>(h => h.PersonId == personId);
        session.DeleteWhere<ThreadReadCursor>(c => c.PersonId == personId);
        session.DeleteWhere<RoomNotificationPref>(p => p.PersonId == personId);
        session.DeleteWhere<ThreadNotificationPref>(p => p.PersonId == personId);
        session.DeleteWhere<SkillDigestRead>(r => r.PersonId == personId);
        session.Delete<JobInboxState>(personId);
        session.Delete<PersonChatOrganization>(personId);

        session.DeleteWhere<Job>(j => j.OrgId == orgId && j.Owner == personId);
        session.DeleteWhere<JobOutage>(o => o.Owner == personId);
        foreach (var rule in standingRules)
        {
            session.Events.TombstoneStream(rule.Id);
            session.Delete<StandingApprovalRule>(rule.Id);
        }

        session.DeleteWhere<Memory>(x => x.OrgId == orgId && x.Scope == personScope);
        LearnedStore.EraseHome(session, orgId, personScope);
        LearnedStore.EraseAboutPerson(session, orgId, personId);
        await SkillStore.ErasePersonPrivateAsync(session, orgId, personId, ct);

        session.DeleteWhere<SharedList>(l => l.OrgId == orgId && l.Scope == personScope);
        session.DeleteWhere<NetworkUse>(n => n.Scope == personScope);
        session.DeleteWhere<Artifact>(a => a.OrgId == orgId && a.Scope == personScope);

        // Room-scoped cleanup for erased private and all-erased direct rooms (including persisted ErasedRoomIds on sweep passes).
        foreach (var erasedRoomId in roomsToEraseIds)
        {
            var roomScope = Scope.Room(new RoomId(erasedRoomId)).ToString();
            SkillStore.EraseRoom(session, erasedRoomId);
            LearnedStore.EraseHome(session, orgId, roomScope);
            session.DeleteWhere<SharedList>(l => l.Scope == roomScope);
            session.DeleteWhere<Memory>(x => x.OrgId == orgId && x.Scope == roomScope);
            checkpoints.DeleteCheckpointsOfRoom(session, erasedRoomId);
            session.DeleteWhere<NetworkUse>(n => n.RoomId == erasedRoomId);
            session.DeleteWhere<RoomNotice>(n => n.RoomId == erasedRoomId);
            session.DeleteWhere<RoomNotificationPref>(p => p.RoomId == erasedRoomId);
            WorkspaceBindingStore.DeleteForRoom(session, orgId, erasedRoomId);
            session.DeleteWhere<ChannelTopicLink>(t => t.OrgId == orgId && t.RoomId == erasedRoomId);
            session.Patch<MeshsteadApp>(a => a.OrgId == orgId && a.SourceRoomId == erasedRoomId)
                .Delete(a => a.SourceRoomId!);
        }

        foreach (var board in allOrgBoardsForRooms)
        {
            if (personalBoardIds.Contains(board.Id))
                continue;

            var changed = false;
            if (board.RoomId is { } bRoomId && roomsToEraseIds.Contains(bRoomId) && !board.Archived)
            {
                board.Archived = true;
                board.LiveNameKey = $"{board.NameKey}|{board.Id:N}";
                changed = true;
            }
            if (board.WorkflowRoomId is { } wfRoomId && roomsToEraseIds.Contains(wfRoomId))
            {
                board.WorkflowRoomId = null;
                changed = true;
            }
            if (changed)
            {
                board.UpdatedAt = now;
                session.Update(board);
            }
        }

        // 6. AnonymizeShared: tombstone backstop, org groups, shared rooms, surviving direct rooms, shared boards/cards, and bank mappings.
        if (targetPerson is not null)
        {
            ErasePersonEndpoint.ScrubPersonToTombstone(targetPerson, erasure.RequestedAt);
            session.Store(targetPerson);
        }

        foreach (var group in orgGroups)
        {
            var removedMembers = group.Members.RemoveAll(id => id == personId);
            var removedManagers = group.Managers.RemoveAll(id => id == personId);
            var removedExternal = group.ExternalMembers.RemoveAll(id => id == personId);
            if (removedMembers > 0 || removedManagers > 0 || removedExternal > 0)
            {
                group.UpdatedAt = now;
                session.Store(group);
            }
        }

        var remainingActivePeople = orgPeople
            .Where(p => p.Id != personId && p.IsActive && Enum.IsDefined(p.Role))
            .ToList();
        var activeRoles = remainingActivePeople.ToDictionary(p => new PersonId(p.Id), p => p.Role);
        var fallbackAdmin = remainingActivePeople.Any(p => p.Role == OrgRole.Admin)
            ? RoomOwnership.FallbackAdmin(remainingActivePeople)
            : erasure.RequestedBy;

        foreach (var room in memberRooms)
        {
            if (roomsToEraseIds.Contains(room.Id) || room.DeletingAt is not null)
                continue;

            if (room.Kind == RoomKind.Shared)
            {
                List<Guid> before = [.. room.People];
                var wasInPeople = room.People.Contains(personId);
                RoomOwnership.Remove(room, personId);
                var changed = wasInPeople;
                if (room.Owner == personId)
                {
                    var successor = RoomOwnership.HandOn(room, personId, activeRoles, fallbackAdmin);
                    session.Insert(new RoomAudit
                    {
                        Id = Guid.NewGuid(),
                        RoomId = room.Id,
                        OrgId = room.OrgId,
                        Kind = RoomEventKind.OwnerChanged,
                        Actor = erasure.RequestedBy,
                        Subject = successor,
                        At = now,
                    });
                    changed = true;
                }

                if (changed)
                {
                    session.Update(room);
                    if (wasInPeople)
                    {
                        session.Insert(new RoomAudit
                        {
                            Id = Guid.NewGuid(),
                            RoomId = room.Id,
                            OrgId = room.OrgId,
                            Kind = RoomEventKind.PeopleChanged,
                            Actor = erasure.RequestedBy,
                            Subject = personId,
                            At = now,
                        });
                        messages.Add(new RoomPeopleChanged(room.Id, [personId]));
                    }
                    messages.Add(LifecycleNotice.RoomChanged(room, before));
                }
            }
            else if (room.Kind == RoomKind.Direct && room.ArchivedAt is null)
            {
                room.ArchivedAt = now;
                room.ArchivedBy ??= erasure.RequestedBy;
                session.Update(room);
            }
        }

        await BoardStore.ScrubErasedPersonAsync(session, orgId, personId, personalBoardIds, now, ct);

        // Defer removing private and erased-room BankMappings until the delayed sweep pass (!firstTime)
        // so post-commit ForgetExternalMemory handlers resolve any admin-mapped custom banks first.
        if (!firstTime && extConfig is not null)
        {
            var removedMappings = extConfig.BankMappings.RemoveAll(bm =>
                (string.Equals(bm.TargetKind, "private", StringComparison.OrdinalIgnoreCase) && bm.TargetId == personId)
                || (string.Equals(bm.TargetKind, "room", StringComparison.OrdinalIgnoreCase) && roomsToEraseIds.Contains(bm.TargetId)));
            if (removedMappings > 0)
            {
                extConfig.UpdatedAt = now;
                session.Store(extConfig);
            }
        }

        // Delete erased private / all-erased direct Room documents last so any failed step above still finds them on retry.
        foreach (var room in discoveredRoomsToErase)
            session.Delete<Room>(room.Id);

        messages.Add(new EraseIdentityUser(personId));

        if (firstTime)
        {
            erasure.CompletedAt = now;
            session.Update(erasure);
            messages.Add(new ErasePerson(personId).DelayedFor(DeleteThreadHandler.SweepDelay));
        }
        else if (erasureDirty)
        {
            session.Update(erasure);
        }

        return messages;
    }

    private static bool AllParticipantsErased(Room room, Guid currentErasingPersonId, IReadOnlyDictionary<Guid, Person> peopleById) =>
        room.People.All(pid =>
            pid == currentErasingPersonId
            || !peopleById.TryGetValue(pid, out var p)
            || p.ErasedAt is not null);

    private static async Task<ConversationThread?> NextChatAsync(
        IQuerySession session,
        IReadOnlySet<Guid> roomIds,
        CancellationToken ct)
    {
        if (roomIds.Count == 0)
            return null;
        var ids = roomIds.ToArray();
        return await session.Query<ConversationThread>()
            .Where(t => ids.Contains(t.RoomId))
            .OrderBy(t => t.Id)
            .FirstOrDefaultAsync(ct);
    }

    private static async Task<OutgoingMessages> RetireChatAsync(
        ConversationThread chat,
        PersonErasure erasure,
        IDocumentSession session,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(chat.Id, ct);
        var closedNow = ThreadCloser.Close(stream, erasure.RequestedBy, now);
        var own = closedNow ? null : await session.LoadAsync<ThreadDeletion>(chat.Id, ct);
        if (closedNow || own is null)
        {
            session.Store(ThreadDeletions.New(
                chat.Id,
                erasure.OrgId,
                chat.RoomId,
                erasure.RequestedBy,
                now,
                clearWorkspace: false));
        }

        var messages = new OutgoingMessages { new DeleteThread(chat.Id) };
        // First pass relies on DeleteThreadHandler re-queuing ErasePerson for Gone Private/Direct rooms once the chat
        // finishes erasing; late chats found after completion (or already-closed chats) schedule our own delayed follow-up.
        if (!closedNow || erasure.CompletedAt is not null)
            messages.Add(new ErasePerson(erasure.Id).DelayedFor(DeleteThreadHandler.SweepDelay));
        return messages;
    }
}
