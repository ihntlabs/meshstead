using System.Globalization;
using Marten;
using Meshstead.Addressing;
using Meshstead.Agents;
using Meshstead.Artifacts;
using Meshstead.Channels;
using Meshstead.Delivery;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Meshstead.Voice;
using Meshstead.Web.Chat;
using Meshstead.Web.Voice;
using Wolverine;
using Wolverine.Marten;
using JasperFx;

namespace Meshstead.Web.Channels;

/// <summary>
/// Core sink processing normalized inbound messages and interactive callbacks across both
/// the org-wide bot and optional dedicated per-agent bots.
/// </summary>
public sealed class ChannelInboundProcessor(
    IDocumentStore store,
    IServiceScopeFactory scopes,
    ChannelDirectory channels,
    ChannelSecretStore secretStore,
    TurnWriter writer,
    ITurnNotifier notifier,
    TurnSettings turnSettings,
    EngagementSettings engagement,
    TimeProvider clock,
    ILogger<ChannelInboundProcessor> logger,
    VoiceService? voiceService = null,
    IArtifactFileStore? artifactFiles = null,
    ArtifactSettings? artifactSettings = null,
    IAcpPermissionCoordinator? acpCoordinator = null) : IChannelInboundSink
{
    private static bool IsVisibleToPerson([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] AgentDefinition? agent, Guid orgId, Guid personId) =>
        agent is not null
        && agent.OrgId == orgId
        && agent.ArchivedAt is null
        && (agent.OwnerPersonId is null || agent.OwnerPersonId == personId)
        && !(agent.Runtime == AgentRuntimeKind.ExternalAcp && agent.OwnerPersonId is null);
    public async Task HandleMessageAsync(ChannelInboundMessage msg, CancellationToken ct)
    {
        if (!msg.IsDirectMessage)
            return;

        var channel = channels.Find(msg.ChannelId);
        if (channel is null)
            return;

        var activeConfigs = (await secretStore.ListActiveAsync(msg.ChannelId, ct))
            .Where(c => string.Equals(c.Config.AgentId, msg.TargetAgentId, StringComparison.Ordinal))
            .ToList();
        if (activeConfigs.Count == 0)
            return;

        var isDedicatedBot = !string.IsNullOrEmpty(msg.TargetAgentId);
        var defaultBot = activeConfigs[0];
        var spaceKey = isDedicatedBot ? $"{defaultBot.Config.BotKey}:{msg.ExternalSpaceId}" : msg.ExternalSpaceId;
        var linkId = ChannelIds.MessageLinkId(msg.ChannelId, spaceKey, msg.ExternalMessageId);
        var accountId = ChannelIds.AccountId(msg.ChannelId, msg.ExternalUserId);

        await using var readSession = store.QuerySession();
        var batch = readSession.CreateBatchQuery();
        var existingMsg = batch.Load<ChannelMessageLink>(linkId);
        var existingAccountTask = batch.Load<ChannelAccount>(accountId);
        await batch.Execute(ct);

        if (await existingMsg is not null)
            return;

        var account = await existingAccountTask;
        var fallbackBot = PickBot(activeConfigs, account?.OrgId);

        // 1. One-time link code redemption (/start <code>, /link <code>, or bare code if unlinked).
        if (ChannelLinkCodeFormat.TryExtractCommandCode(msg.Text, out var codeToken)
            || (account is null && ChannelLinkCodeFormat.TryExtractBareCode(msg.Text, out codeToken)))
        {
            await RedeemLinkCodeAsync(msg, channel, activeConfigs, fallbackBot.Secret, account, codeToken, ct);
            return;
        }

        // 2. Unlinked senders receive a polite neutral message without leaking org/agent details.
        if (account is null)
        {
            await SendReplyTextAsync(channel, fallbackBot.Secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                "This account is not linked to Meshstead. Open Account & Channels -> Channels in Meshstead to get a link code, then send /link YOUR-CODE here.",
                msg.ExternalMessageId, ct);
            return;
        }

        var active = activeConfigs.FirstOrDefault(c => c.Config.OrgId == account.OrgId);
        if (active == default)
            return;

        var person = await readSession.LoadAsync<Person>(account.PersonId, ct);
        if (person is null || person.DisabledAt is not null || person.ErasedAt is not null || person.OrgId != account.OrgId || !Enum.IsDefined(person.Role))
        {
            await SendReplyTextAsync(channel, active.Secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                "This account is currently unavailable.",
                msg.ExternalMessageId, ct);
            return;
        }

        // Auto-activate per-agent bot access for already-linked users on first /start or message.
        if (isDedicatedBot && !account.ActivatedAgentBots.Contains(msg.TargetAgentId!, StringComparer.Ordinal))
        {
            await using var activateSession = store.LightweightSession();
            var tracked = await activateSession.LoadAsync<ChannelAccount>(account.Id, ct) ?? account;
            if (!tracked.ActivatedAgentBots.Contains(msg.TargetAgentId!, StringComparer.Ordinal))
                tracked.ActivatedAgentBots.Add(msg.TargetAgentId!);
            tracked.ExternalSpaceId = msg.ExternalSpaceId;
            if (!string.IsNullOrWhiteSpace(msg.ExternalUserDisplay))
                tracked.ExternalDisplay = msg.ExternalUserDisplay;
            activateSession.Store(tracked);
            await activateSession.SaveChangesAsync(ct);
            account = tracked;
        }

        // 3. Slash commands.
        if (msg.Text.StartsWith('/'))
        {
            await HandleCommandAsync(msg, channel, active.Config, active.Secret, account, person, ct);
            return;
        }

        // 3.5. Optional voice note transcription (Telegram voice/audio & Discord/Slack audio attachments)
        // and inbound media attachments (photos, PDFs, allow-listed text/docs).
        var (resolvedText, audioHandledError) = await ResolveInboundTextAsync(msg, channel, active.Secret, account.OrgId, person.Id, ct);
        var mediaAttachments = msg.Attachments?
            .Where(a => !string.Equals(a.Kind, "audio", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var hasMedia = mediaAttachments is { Count: > 0 };

        if (string.IsNullOrWhiteSpace(resolvedText) && !hasMedia)
        {
            if (audioHandledError is not null)
                await SendReplyTextAsync(channel, active.Secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead", audioHandledError, msg.ExternalMessageId, ct);
            return;
        }

        // 4. Resolve target room + thread (+ optional topic binding).
        var target = await ResolveTargetConversationAsync(msg, channel, active.Config, active.Secret, account, person, ct);
        if (target is null)
            return;

        var (room, threadId, agentId, topicLink, switchedAgentId) = target.Value;
        var now = clock.GetUtcNow();

        // 4.5. Download, store, and magic-byte validate inbound photos/PDFs/documents as draft ChatAttachments.
        IReadOnlyList<string>? attachmentIds = null;
        if (hasMedia)
        {
            var (ingestedIds, _) = await IngestInboundMediaAsync(
                channel, active.Secret, room, threadId, person, mediaAttachments!, now, ct);

            if (ingestedIds.Count == 0 && string.IsNullOrWhiteSpace(resolvedText))
            {
                await SendReplyTextAsync(
                    channel,
                    active.Secret,
                    msg.ExternalSpaceId,
                    msg.ExternalThreadId,
                    "Meshstead",
                    "Sorry, that attachment could not be uploaded (unsupported file type or over the size limit). Supported types include PNG, JPEG, GIF, WebP, PDF, and plain text/Markdown/CSV/JSON files.",
                    msg.ExternalMessageId,
                    ct);
                return;
            }

            if (ingestedIds.Count > 0)
                attachmentIds = ingestedIds;
        }

        // 5. Commit inbound link, account conversation window, and MessagePosted + RunTurn/BroadcastMessage atomically.
        var queuedTurns = 0;
        var committed = await CommitThreadPostAsync(async (session, outbox) =>
        {
            var trackedAccount = await session.LoadAsync<ChannelAccount>(account.Id, ct) ?? account;
            trackedAccount.ExternalSpaceId = msg.ExternalSpaceId;
            if (!string.IsNullOrWhiteSpace(msg.ExternalUserDisplay))
                trackedAccount.ExternalDisplay = msg.ExternalUserDisplay;

            if (isDedicatedBot)
            {
                if (!trackedAccount.ActivatedAgentBots.Contains(msg.TargetAgentId!, StringComparer.Ordinal))
                    trackedAccount.ActivatedAgentBots.Add(msg.TargetAgentId!);
                trackedAccount.AgentActiveThreads[msg.TargetAgentId!] = threadId;
            }
            else if (topicLink is not null)
            {
                topicLink.ActiveThreadId = threadId;
                session.Store(topicLink);
            }
            else
            {
                if (!string.IsNullOrEmpty(switchedAgentId))
                    trackedAccount.ActiveAgentId = switchedAgentId;
                else if (agentId is not null && string.IsNullOrEmpty(trackedAccount.ActiveAgentId))
                    trackedAccount.ActiveAgentId = agentId;

                trackedAccount.ActiveRoomId = room.Id;
                trackedAccount.ActiveThreadId = threadId;
                if (room.Kind == RoomKind.Private && !string.IsNullOrEmpty(agentId))
                    trackedAccount.AgentActiveThreads[agentId] = threadId;
            }

            trackedAccount.LastInboundThreadId = threadId;
            trackedAccount.LastInboundAt = now;
            session.Store(trackedAccount);

            Guid? postedId;
            OutgoingMessages cascade;
            int turns;
            if (attachmentIds is { Count: > 0 })
            {
                var postResult = await ThreadPosting.PostWithAttachmentsAsync(
                    session,
                    room,
                    threadId,
                    person,
                    resolvedText,
                    attachmentIds,
                    new MartenOrgSnapshotSource(session),
                    clock,
                    engagement,
                    ct);
                if (postResult.Status != ThreadPostStatus.Posted || postResult.MessageId is null)
                    return false;
                postedId = postResult.MessageId;
                cascade = postResult.Cascade;
                turns = postResult.QueuedTurns;
            }
            else
            {
                (postedId, cascade, turns) = await ThreadPosting.PostAsync(
                    session, room, threadId, person, resolvedText, clock, engagement, ct);
                if (postedId is null)
                    return false;
            }

            queuedTurns = turns;
            session.Insert(new ChannelMessageLink
            {
                Id = linkId,
                OrgId = account.OrgId,
                PersonId = person.Id,
                ChannelId = msg.ChannelId,
                ExternalSpaceId = msg.ExternalSpaceId,
                ExternalMessageId = msg.ExternalMessageId,
                RoomId = room.Id,
                ThreadId = threadId,
                AgentId = agentId,
                Direction = ChannelMessageDirection.Inbound,
                CreatedAt = now,
            });

            foreach (var outboundMsg in cascade)
                await outbox.PublishAsync(outboundMsg);

            return true;
        }, ct);

        if (!committed)
        {
            if (attachmentIds is { Count: > 0 })
                await CleanupUnclaimedDraftsAsync(threadId, attachmentIds, ct);

            await SendReplyTextAsync(channel, active.Secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                "That conversation is no longer open. Send /new to start a fresh one.",
                msg.ExternalMessageId, ct);
            return;
        }

        if (queuedTurns > 0)
        {
            try
            {
                await channel.SendTypingAsync(active.Secret, msg.ExternalSpaceId, msg.ExternalThreadId ?? topicLink?.ExternalThreadId, ct);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Typing indicator failed for channel {ChannelId}.", msg.ChannelId);
            }
        }
    }

    public async Task HandleActionAsync(ChannelInboundAction action, CancellationToken ct)
    {
        var channel = channels.Find(action.ChannelId);
        if (channel is null)
            return;

        var activeConfigs = (await secretStore.ListActiveAsync(action.ChannelId, ct))
            .Where(c => string.Equals(c.Config.AgentId, action.TargetAgentId, StringComparison.Ordinal))
            .ToList();
        if (activeConfigs.Count == 0)
            return;

        var accountId = ChannelIds.AccountId(action.ChannelId, action.ExternalUserId);
        await using var q = store.QuerySession();
        var account = await q.LoadAsync<ChannelAccount>(accountId, ct);
        var fallbackBot = PickBot(activeConfigs, account?.OrgId);

        if (account is null)
        {
            await channel.AnswerInteractionAsync(fallbackBot.Secret, action.InteractionId, "Account not linked.", ct);
            return;
        }

        var active = activeConfigs.FirstOrDefault(c => c.Config.OrgId == account.OrgId);
        if (active == default)
            return;

        var person = await q.LoadAsync<Person>(account.PersonId, ct);
        if (person is null || person.DisabledAt is not null || person.ErasedAt is not null || person.OrgId != account.OrgId || !Enum.IsDefined(person.Role))
        {
            await channel.AnswerInteractionAsync(active.Secret, action.InteractionId, "Account unavailable.", ct);
            return;
        }

        // Interactive picker / command callbacks
        if (action.ActionData.StartsWith("ag:", StringComparison.Ordinal))
        {
            var requestedAgentId = action.ActionData[3..];
            await HandleAgentSwitchActionAsync(action, channel, active.Config, active.Secret, account, person, requestedAgentId, ct);
            return;
        }

        if (action.ActionData.StartsWith("rm:", StringComparison.Ordinal))
        {
            var rawRoomId = action.ActionData[3..];
            await HandleRoomSwitchActionAsync(action, channel, active.Config, active.Secret, account, person, rawRoomId, ct);
            return;
        }

        if (action.ActionData == "cmd:new")
        {
            await ResetActiveThreadForScopeAsync(account, active.Config, action.TargetAgentId, action.ExternalThreadId, action.ExternalSpaceId, ct);
            await channel.AnswerInteractionAsync(active.Secret, action.InteractionId, "Started fresh", ct);
            if (action.ExternalMessageId is not null)
            {
                await channel.UpdateAsync(
                    active.Secret,
                    new ChannelMessageUpdate(action.ExternalSpaceId, action.ExternalMessageId, "Ready for a new conversation. Send your next message to start it.", ClearActions: true),
                    ct);
            }
            return;
        }

        if (action.ActionData == "cmd:agents")
        {
            await channel.AnswerInteractionAsync(active.Secret, action.InteractionId, null, ct);
            await SendAgentPickerAsync(channel, active.Secret, action.ExternalSpaceId, action.ExternalThreadId, account, null, ct);
            return;
        }

        if (action.ActionData == "cmd:yolo:cancel")
        {
            await channel.AnswerInteractionAsync(active.Secret, action.InteractionId, "Cancelled", ct);
            if (action.ExternalMessageId is not null)
            {
                await channel.UpdateAsync(
                    active.Secret,
                    new ChannelMessageUpdate(action.ExternalSpaceId, action.ExternalMessageId, "Cancelled. Yolo mode stays off.", ClearActions: true),
                    ct);
            }
            return;
        }

        if (action.ActionData.StartsWith("cmd:yolo:on:", StringComparison.Ordinal))
        {
            var payload = action.ActionData["cmd:yolo:on:".Length..];
            var colon = payload.IndexOf(':');
            var rawTid = colon >= 0 ? payload[..colon] : payload;
            int? durationMinutes = null;
            if (colon >= 0)
            {
                if (!int.TryParse(payload[(colon + 1)..], CultureInfo.InvariantCulture, out var parsedMins))
                {
                    await channel.AnswerInteractionAsync(active.Secret, action.InteractionId, "Invalid duration.", ct);
                    return;
                }
                durationMinutes = parsedMins;
            }
            if (!Guid.TryParseExact(rawTid, "N", out var targetThreadId))
            {
                await channel.AnswerInteractionAsync(active.Secret, action.InteractionId, "Invalid thread.", ct);
                return;
            }

            ThreadYoloOutcome yoloOutcome = ThreadYoloOutcome.NotFound;
            DateTimeOffset? until = null;
            await CommitThreadPostAsync(async (session, outbox) =>
            {
                var (outcome, exp, cascade) = await ThreadYolo.SetAsync(session, targetThreadId, person, enabled: true, clock, ct, durationMinutes);
                yoloOutcome = outcome;
                until = exp;
                if (outcome != ThreadYoloOutcome.Ok)
                    return false;

                foreach (var outbound in cascade)
                    await outbox.PublishAsync(outbound);
                return true;
            }, ct);

            var toastText = yoloOutcome switch
            {
                ThreadYoloOutcome.Ok => "Yolo on",
                ThreadYoloOutcome.Archived => "Room archived",
                ThreadYoloOutcome.DisabledByRoom => "Disabled in room",
                _ => "Unavailable",
            };
            await channel.AnswerInteractionAsync(active.Secret, action.InteractionId, toastText, ct);

            if (action.ExternalMessageId is not null)
            {
                var updatedText = yoloOutcome switch
                {
                    ThreadYoloOutcome.Ok when until is { } exp =>
                        $"Yolo mode is on for this chat until {FormatTimeInZone(exp, person.TimeZone)}. Hardline safeguards still apply. Send /yolo off anytime.",
                    ThreadYoloOutcome.Archived => "This room is archived.",
                    ThreadYoloOutcome.DisabledByRoom => ThreadYolo.DisabledByRoomMessage,
                    _ => "That conversation is no longer open.",
                };
                await channel.UpdateAsync(
                    active.Secret,
                    new ChannelMessageUpdate(action.ExternalSpaceId, action.ExternalMessageId, updatedText, ClearActions: true),
                    ct);
            }
            return;
        }

        // Approval card callbacks (ap:g:<token> / ap:d:<token>)
        if (!ChannelApprovalAction.TryParseCallback(action.ActionData, out var grant, out var token))
        {
            await channel.AnswerInteractionAsync(active.Secret, action.InteractionId, "Unknown action.", ct);
            return;
        }

        var approvalAction = await q.LoadAsync<ChannelApprovalAction>(token, ct);
        if (approvalAction is null || approvalAction.PersonId != person.Id || approvalAction.OrgId != account.OrgId)
        {
            await channel.AnswerInteractionAsync(active.Secret, action.InteractionId, "Approval not found.", ct);
            return;
        }

        var result = await ApprovalDecisions.DecideAsync(
            grant,
            approvalAction.ThreadId,
            approvalAction.TurnId,
            approvalAction.CallId,
            person,
            store,
            writer,
            notifier,
            turnSettings,
            clock,
            logger,
            ct,
            ApprovalMode.Once,
            acpCoordinator);

        var statusCode = (result as IStatusCodeHttpResult)?.StatusCode ?? 500;
        if (statusCode == StatusCodes.Status204NoContent)
        {
            await using var refreshSession = store.LightweightSession();
            var tracked = await refreshSession.LoadAsync<ChannelAccount>(account.Id, ct);
            if (tracked is not null)
            {
                tracked.LastInboundThreadId = approvalAction.ThreadId;
                tracked.LastInboundAt = clock.GetUtcNow();
                refreshSession.Store(tracked);
                await refreshSession.SaveChangesAsync(ct);
            }
        }

        var toast = statusCode switch
        {
            StatusCodes.Status204NoContent => grant ? "Approved" : "Denied",
            StatusCodes.Status403Forbidden => "Not allowed",
            StatusCodes.Status409Conflict => "Expired or unavailable",
            StatusCodes.Status404NotFound => "Already decided",
            _ => "Could not apply decision",
        };

        await channel.AnswerInteractionAsync(active.Secret, action.InteractionId, toast, ct);

        if (action.ExternalMessageId is not null
            && statusCode is StatusCodes.Status204NoContent or StatusCodes.Status404NotFound or StatusCodes.Status409Conflict)
        {
            var statusText = statusCode switch
            {
                StatusCodes.Status204NoContent when grant => $"✓ Approved from {channel.DisplayName}.",
                StatusCodes.Status204NoContent => $"✕ Denied from {channel.DisplayName}.",
                StatusCodes.Status409Conflict => "Expired or no longer available.",
                _ => "Already decided.",
            };

            await channel.UpdateAsync(
                active.Secret,
                new ChannelMessageUpdate(action.ExternalSpaceId, action.ExternalMessageId, statusText, ClearActions: true),
                ct);
        }
    }

    private async Task HandleAgentSwitchActionAsync(
        ChannelInboundAction action,
        IMessagingChannel channel,
        ChannelConfig cfg,
        string secret,
        ChannelAccount account,
        Person person,
        string requestedAgentId,
        CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        var agent = await session.LoadAsync<AgentDefinition>(requestedAgentId, ct);
        if (!IsVisibleToPerson(agent, account.OrgId, person.Id))
        {
            await channel.AnswerInteractionAsync(secret, action.InteractionId, "Agent not found.", ct);
            return;
        }

        var room = await EnsurePrivateRoomAsync(session, person, agent, ct);
        var tracked = await session.LoadAsync<ChannelAccount>(account.Id, ct) ?? account;
        tracked.ActiveAgentId = agent.Id;
        tracked.ActiveRoomId = room.Id;

        Guid? resumeThreadId = null;
        if (tracked.AgentActiveThreads.TryGetValue(agent.Id, out var prevThreadId))
        {
            var prevThread = await session.LoadAsync<ConversationThread>(prevThreadId, ct);
            if (prevThread is { Closed: false } && prevThread.RoomId == room.Id)
                resumeThreadId = prevThread.Id;
        }
        tracked.ActiveThreadId = resumeThreadId;
        session.Store(tracked);
        await session.SaveChangesAsync(ct);

        await channel.AnswerInteractionAsync(secret, action.InteractionId, $"Switched to {agent.DisplayName}", ct);
        if (action.ExternalMessageId is not null)
        {
            await channel.UpdateAsync(
                secret,
                new ChannelMessageUpdate(action.ExternalSpaceId, action.ExternalMessageId, $"✓ Talking to {agent.DisplayName}.", ClearActions: true),
                ct);
        }
    }

    private async Task HandleRoomSwitchActionAsync(
        ChannelInboundAction action,
        IMessagingChannel channel,
        ChannelConfig cfg,
        string secret,
        ChannelAccount account,
        Person person,
        string rawRoomId,
        CancellationToken ct)
    {
        if (!Guid.TryParse(rawRoomId, out var roomId))
        {
            await channel.AnswerInteractionAsync(secret, action.InteractionId, "Room not found.", ct);
            return;
        }

        await using var session = store.LightweightSession();
        var room = await session.LoadAsync<Room>(roomId, ct);
        if (room is null || room.OrgId != account.OrgId || room.Gone || room.Archived || !room.People.Contains(person.Id))
        {
            await channel.AnswerInteractionAsync(secret, action.InteractionId, "Room unavailable.", ct);
            return;
        }

        var latestThread = await session.Query<ConversationThread>()
            .Where(t => t.RoomId == room.Id && t.ClosedAt == null)
            .OrderByDescending(t => t.StartedAt)
            .FirstOrDefaultAsync(ct);

        var tracked = await session.LoadAsync<ChannelAccount>(account.Id, ct) ?? account;
        tracked.ActiveRoomId = room.Id;
        tracked.ActiveThreadId = latestThread?.Id;
        session.Store(tracked);
        await session.SaveChangesAsync(ct);

        await channel.AnswerInteractionAsync(secret, action.InteractionId, $"Switched to {room.Name}", ct);
        if (action.ExternalMessageId is not null)
        {
            await channel.UpdateAsync(
                secret,
                new ChannelMessageUpdate(
                    action.ExternalSpaceId,
                    action.ExternalMessageId,
                    $"✓ Now in shared room {room.Name}. Mention an agent (e.g. @jules) to ask them.",
                    ClearActions: true),
                ct);
        }
    }

    private async Task RedeemLinkCodeAsync(
        ChannelInboundMessage msg,
        IMessagingChannel channel,
        IReadOnlyList<(ChannelConfig Config, string Secret)> activeConfigs,
        string fallbackSecret,
        ChannelAccount? existingAccount,
        string normalizedCode,
        CancellationToken ct)
    {
        var hash = ChannelLinkCodeFormat.Hash(normalizedCode);
        await using var session = store.LightweightSession();
        var linkCode = await session.LoadAsync<ChannelLinkCode>(hash, ct);
        var now = clock.GetUtcNow();

        if (linkCode is null || linkCode.ChannelId != msg.ChannelId || !linkCode.IsUsableAt(now))
        {
            await SendReplyTextAsync(channel, fallbackSecret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                "That link code is invalid or expired. Generate a fresh code in Account & Channels -> Channels.",
                msg.ExternalMessageId, ct);
            return;
        }

        var cfg = activeConfigs.FirstOrDefault(c => c.Config.OrgId == linkCode.OrgId);
        var secret = cfg != default ? cfg.Secret : fallbackSecret;

        var person = await session.LoadAsync<Person>(linkCode.PersonId, ct);
        if (person is null || person.DisabledAt is not null || person.ErasedAt is not null || person.OrgId != linkCode.OrgId || !Enum.IsDefined(person.Role))
        {
            await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                "That link code is no longer valid.",
                msg.ExternalMessageId, ct);
            return;
        }

        if (existingAccount is not null && existingAccount.PersonId != person.Id)
        {
            await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                "This external account is already linked to another person in Meshstead. Unlink it first.",
                msg.ExternalMessageId, ct);
            return;
        }

        var priorPersonAccounts = await session.Query<ChannelAccount>()
            .Where(a => a.OrgId == linkCode.OrgId && a.PersonId == person.Id && a.ChannelId == msg.ChannelId)
            .ToListAsync(ct);

        var accountId = ChannelIds.AccountId(msg.ChannelId, msg.ExternalUserId);
        foreach (var old in priorPersonAccounts.Where(a => a.Id != accountId))
            session.Delete(old);

        var account = existingAccount ?? new ChannelAccount
        {
            Id = accountId,
            OrgId = linkCode.OrgId,
            PersonId = person.Id,
            ChannelId = msg.ChannelId,
            ExternalUserId = msg.ExternalUserId,
            LinkedAt = now,
        };

        account.ExternalSpaceId = msg.ExternalSpaceId;
        account.ExternalDisplay = msg.ExternalUserDisplay ?? account.ExternalDisplay;
        account.DeliveryEnabled = true;
        if (!string.IsNullOrEmpty(msg.TargetAgentId) && !account.ActivatedAgentBots.Contains(msg.TargetAgentId, StringComparer.Ordinal))
            account.ActivatedAgentBots.Add(msg.TargetAgentId);

        var agents = await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == linkCode.OrgId
                && a.ArchivedAt == null
                && (a.OwnerPersonId == null || a.OwnerPersonId == person.Id)
                && !(a.Runtime == AgentRuntimeKind.ExternalAcp && a.OwnerPersonId == null))
            .OrderBy(a => a.DisplayName)
            .ToListAsync(ct);

        if (agents.Count == 1 && string.IsNullOrEmpty(account.ActiveAgentId))
        {
            var soleRoom = await EnsurePrivateRoomAsync(session, person, agents[0], ct);
            account.ActiveAgentId = agents[0].Id;
            account.ActiveRoomId = soleRoom.Id;
        }

        linkCode.UsedAt = now;
        session.Store(linkCode);
        session.Store(account);

        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (ConcurrencyException)
        {
            await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                "That link code was already used. Generate a new code if needed.",
                msg.ExternalMessageId, ct);
            return;
        }

        if (!string.IsNullOrEmpty(msg.TargetAgentId))
        {
            var targetAgent = agents.FirstOrDefault(a => a.Id == msg.TargetAgentId);
            await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                $"Linked to Meshstead as {person.DisplayName}. You're talking with {targetAgent?.DisplayName ?? msg.TargetAgentId}. Send /help for commands.",
                msg.ExternalMessageId, ct);
            return;
        }

        if (agents.Count > 1)
        {
            var buttons = agents.Select(a => new ChannelActionButton(a.DisplayName, $"ag:{a.Id}")).ToList();
            await channel.SendAsync(
                secret,
                new ChannelOutboundMessage(
                    Guid.NewGuid(),
                    msg.ExternalSpaceId,
                    "Meshstead",
                    $"Linked to Meshstead as {person.DisplayName}.\n\nChoose an agent below to start chatting (you can switch anytime with /agents or @name):",
                    Actions: buttons,
                    ReplyToExternalMessageId: msg.ExternalMessageId,
                    ExternalThreadId: msg.ExternalThreadId),
                ct);
        }
        else if (agents.Count == 1)
        {
            await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                $"Linked to Meshstead as {person.DisplayName}. Connected to {agents[0].DisplayName} — type a message or send /help for commands.",
                msg.ExternalMessageId, ct);
        }
        else
        {
            await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                $"Linked to Meshstead as {person.DisplayName}. Send /help for commands.",
                msg.ExternalMessageId, ct);
        }
    }

    private async Task HandleCommandAsync(
        ChannelInboundMessage msg,
        IMessagingChannel channel,
        ChannelConfig cfg,
        string secret,
        ChannelAccount account,
        Person person,
        CancellationToken ct)
    {
        var trimmed = msg.Text.Trim();
        var parts = trimmed.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var command = parts[0].Split('@')[0].ToLowerInvariant();
        var argument = parts.Length > 1 ? parts[1].Trim() : "";
        var isDedicatedBot = !string.IsNullOrEmpty(msg.TargetAgentId);

        switch (command)
        {
            case "/start" when isDedicatedBot:
            {
                await using var q = store.QuerySession();
                var agent = await q.LoadAsync<AgentDefinition>(msg.TargetAgentId!, ct);
                if (!IsVisibleToPerson(agent, account.OrgId, person.Id)) agent = null;
                await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                    $"Hi {person.DisplayName}! You're talking directly with {agent?.DisplayName ?? msg.TargetAgentId}. Send /new for a fresh conversation or /help for commands.",
                    msg.ExternalMessageId, ct);
                break;
            }

            case "/help":
            case "/start":
                if (isDedicatedBot)
                {
                    await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Commands",
                        "/new — start a new conversation thread\n" +
                        "/status — show current thread status\n" +
                        "/stop — stop an active turn\n" +
                        "/yolo [1h|8h|off] — auto-approve eligible actions in this thread (1h or 8h)\n" +
                        "/help — show this menu",
                        msg.ExternalMessageId, ct);
                }
                else
                {
                    await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead Commands",
                        "/agents — pick or view active agent\n" +
                        "/rooms — switch to a shared room\n" +
                        "/use <agent> — switch active agent by name\n" +
                        "/new — start a new conversation thread\n" +
                        "/status — show active agent, room, and thread\n" +
                        "/stop — stop the running turn\n" +
                        "/yolo [1h|8h|off] — auto-approve eligible actions in this thread (1h or 8h)\n" +
                        $"/unlink — disconnect this {channel.DisplayName} account\n\n" +
                        "Tips: Start a DM with @agent (like @jules check status) to message them right away, or swipe/reply to any bot message to continue that exact thread.",
                        msg.ExternalMessageId, ct);
                }
                break;

            case "/agents" when !isDedicatedBot:
                await SendAgentPickerAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, account, msg.ExternalMessageId, ct);
                break;

            case "/rooms" when !isDedicatedBot:
                await SendRoomPickerAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, account, msg.ExternalMessageId, ct);
                break;

            case "/use" when !isDedicatedBot:
            case "/agent" when !isDedicatedBot:
            {
                if (string.IsNullOrWhiteSpace(argument))
                {
                    await SendAgentPickerAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, account, msg.ExternalMessageId, ct);
                    return;
                }

                await using var session = store.LightweightSession();
                var agents = await session.Query<AgentDefinition>()
                    .Where(a => a.OrgId == account.OrgId
                        && a.ArchivedAt == null
                        && (a.OwnerPersonId == null || a.OwnerPersonId == account.PersonId)
                        && !(a.Runtime == AgentRuntimeKind.ExternalAcp && a.OwnerPersonId == null))
                    .OrderBy(a => a.Id)
                    .ToListAsync(ct);

                var matched = agents.FirstOrDefault(a => string.Equals(a.Id, argument, StringComparison.OrdinalIgnoreCase))
                    ?? agents.FirstOrDefault(a => string.Equals(a.DisplayName, argument, StringComparison.OrdinalIgnoreCase));

                if (matched is null)
                {
                    await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                        $"No agent named '{argument}' was found. Send /agents to pick one.",
                        msg.ExternalMessageId, ct);
                    return;
                }

                var room = await EnsurePrivateRoomAsync(session, person, matched, ct);
                var tracked = await session.LoadAsync<ChannelAccount>(account.Id, ct) ?? account;
                tracked.ActiveAgentId = matched.Id;
                tracked.ActiveRoomId = room.Id;
                tracked.ActiveThreadId = null;
                tracked.AgentActiveThreads.Remove(matched.Id);
                session.Store(tracked);

                string? topicThreadId = msg.ExternalThreadId;
                if (cfg.HasTopicsEnabled && string.IsNullOrEmpty(topicThreadId))
                {
                    var topicLinkId = ChannelIds.TopicLinkId(msg.ChannelId, cfg.BotKey, msg.ExternalSpaceId, room.Id);
                    var topicLink = await session.LoadAsync<ChannelTopicLink>(topicLinkId, ct);
                    if (topicLink is null)
                    {
                        var created = await channel.CreateTopicAsync(secret, msg.ExternalSpaceId, matched.DisplayName, ct);
                        if (!string.IsNullOrEmpty(created))
                        {
                            topicLink = new ChannelTopicLink
                            {
                                Id = topicLinkId,
                                OrgId = account.OrgId,
                                PersonId = person.Id,
                                ChannelId = msg.ChannelId,
                                BotKey = cfg.BotKey,
                                ExternalSpaceId = msg.ExternalSpaceId,
                                ExternalThreadId = created,
                                RoomId = room.Id,
                                AgentId = matched.Id,
                                CreatedAt = clock.GetUtcNow(),
                            };
                            session.Store(topicLink);
                        }
                    }
                    topicThreadId = topicLink?.ExternalThreadId;
                }

                await session.SaveChangesAsync(ct);

                await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, topicThreadId, "Meshstead",
                    $"Switched to {matched.DisplayName}. Send your next message to start a fresh chat.",
                    msg.ExternalMessageId, ct);
                break;
            }

            case "/status":
                await HandleStatusCommandAsync(msg, channel, cfg, secret, account, isDedicatedBot, ct);
                break;

            case "/stop":
                await HandleStopCommandAsync(msg, channel, cfg, secret, account, person, isDedicatedBot, ct);
                break;

            case "/yolo":
                await HandleYoloCommandAsync(msg, channel, cfg, secret, account, person, isDedicatedBot, argument, ct);
                break;

            case "/new":
                await ResetActiveThreadForScopeAsync(account, cfg, msg.TargetAgentId, msg.ExternalThreadId, msg.ExternalSpaceId, ct);
                await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                    "Ready for a new conversation. Send your next message to start it.",
                    msg.ExternalMessageId, ct);
                break;

            case "/unlink" when !isDedicatedBot:
            {
                await using var session = store.LightweightSession();
                var tracked = await session.LoadAsync<ChannelAccount>(account.Id, ct);
                if (tracked is not null)
                    session.Delete(tracked);

                var unusedCodes = await session.Query<ChannelLinkCode>()
                    .Where(c => c.PersonId == account.PersonId && c.ChannelId == account.ChannelId && c.UsedAt == null)
                    .ToListAsync(ct);
                foreach (var code in unusedCodes)
                    session.Delete(code);

                await session.SaveChangesAsync(ct);

                await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                    "Unlinked from Meshstead.", msg.ExternalMessageId, ct);
                break;
            }

            default:
                await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                    "Unknown command. Send /help to see available commands.", msg.ExternalMessageId, ct);
                break;
        }
    }

    private async Task SendAgentPickerAsync(
        IMessagingChannel channel,
        string secret,
        string spaceId,
        string? externalThreadId,
        ChannelAccount account,
        string? replyToMsgId,
        CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var agents = await q.Query<AgentDefinition>()
            .Where(a => a.OrgId == account.OrgId
                && a.ArchivedAt == null
                && (a.OwnerPersonId == null || a.OwnerPersonId == account.PersonId)
                && !(a.Runtime == AgentRuntimeKind.ExternalAcp && a.OwnerPersonId == null))
            .OrderBy(a => a.DisplayName)
            .ToListAsync(ct);

        if (agents.Count == 0)
        {
            await SendReplyTextAsync(channel, secret, spaceId, externalThreadId, "Agents",
                "No agents are set up in Meshstead yet.", replyToMsgId, ct);
            return;
        }

        var current = agents.FirstOrDefault(a => a.Id == account.ActiveAgentId);
        var headerText = current is not null
            ? $"Active agent: **{current.DisplayName}**\n\nTap an agent below to switch:"
            : "Tap an agent below to chat with them:";

        var buttons = agents
            .Select(a => new ChannelActionButton(
                string.Equals(a.Id, account.ActiveAgentId, StringComparison.Ordinal) ? $"✓ {a.DisplayName}" : a.DisplayName,
                $"ag:{a.Id}"))
            .ToList();

        await channel.SendAsync(
            secret,
            new ChannelOutboundMessage(
                Guid.NewGuid(),
                spaceId,
                "Agents",
                headerText,
                Actions: buttons,
                ReplyToExternalMessageId: replyToMsgId,
                ExternalThreadId: externalThreadId),
            ct);
    }

    private async Task SendRoomPickerAsync(
        IMessagingChannel channel,
        string secret,
        string spaceId,
        string? externalThreadId,
        ChannelAccount account,
        string? replyToMsgId,
        CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var rooms = await q.Query<Room>()
            .Where(r => r.OrgId == account.OrgId && r.Kind == RoomKind.Shared && r.ArchivedAt == null && r.DeletingAt == null)
            .OrderBy(r => r.Name)
            .ToListAsync(ct);

        var myRooms = rooms.Where(r => r.People.Contains(account.PersonId)).ToList();
        if (myRooms.Count == 0)
        {
            await SendReplyTextAsync(channel, secret, spaceId, externalThreadId, "Rooms",
                "You aren't in any open shared rooms right now.", replyToMsgId, ct);
            return;
        }

        var buttons = myRooms
            .Select(r => new ChannelActionButton(
                account.ActiveRoomId == r.Id ? $"✓ {r.Name}" : r.Name,
                $"rm:{r.Id:N}"))
            .ToList();

        await channel.SendAsync(
            secret,
            new ChannelOutboundMessage(
                Guid.NewGuid(),
                spaceId,
                "Shared Rooms",
                "Tap a shared room below to switch there:",
                Actions: buttons,
                ReplyToExternalMessageId: replyToMsgId,
                ExternalThreadId: externalThreadId),
            ct);
    }

    private async Task HandleStatusCommandAsync(
        ChannelInboundMessage msg,
        IMessagingChannel channel,
        ChannelConfig cfg,
        string secret,
        ChannelAccount account,
        bool isDedicatedBot,
        CancellationToken ct)
    {
        await using var q = store.QuerySession();
        Guid? roomId = account.ActiveRoomId;
        Guid? threadId = account.ActiveThreadId;
        string? agentId = isDedicatedBot ? msg.TargetAgentId : account.ActiveAgentId;

        if (isDedicatedBot)
        {
            roomId = Room.PrivateRoomId(new PersonId(account.PersonId), new AgentId(msg.TargetAgentId!));
            threadId = account.AgentActiveThreads.TryGetValue(msg.TargetAgentId!, out var tid) ? tid : null;
        }
        else if (!string.IsNullOrEmpty(msg.ExternalThreadId))
        {
            var topic = await q.Query<ChannelTopicLink>()
                .FirstOrDefaultAsync(t => t.ChannelId == msg.ChannelId
                    && t.BotKey == cfg.BotKey
                    && t.ExternalSpaceId == msg.ExternalSpaceId
                    && t.ExternalThreadId == msg.ExternalThreadId, ct);
            if (topic is not null)
            {
                roomId = topic.RoomId;
                threadId = topic.ActiveThreadId;
                agentId = topic.AgentId;
            }
        }

        var room = roomId is { } rid ? await q.LoadAsync<Room>(rid, ct) : null;
        var thread = threadId is { } tid2 ? await q.LoadAsync<ConversationThread>(tid2, ct) : null;
        var agent = !string.IsNullOrEmpty(agentId) ? await q.LoadAsync<AgentDefinition>(agentId, ct) : null;
        var person = await q.LoadAsync<Person>(account.PersonId, ct);

        var where = room is { Kind: RoomKind.Shared }
            ? $"Shared room: **{room.Name}**"
            : $"Agent: **{agent?.DisplayName ?? agentId ?? "Not selected"}**";
        var threadLine = thread is { Closed: false }
            ? $"Thread: {thread.Title}"
            : "Thread: next message starts a fresh thread";
        var notifyLine = $"Notifications: {(account.DeliveryEnabled ? "On" : "Off")}";
        var yoloLine = thread is { Closed: false }
            && thread.YoloUntil.TryGetValue(account.PersonId, out var yoloUntil)
            && yoloUntil > clock.GetUtcNow()
            ? $"\nYolo: On until {FormatTimeInZone(yoloUntil, person?.TimeZone)}"
            : "";

        var buttons = isDedicatedBot
            ? new List<ChannelActionButton> { new("New chat", "cmd:new") }
            : new List<ChannelActionButton> { new("Switch agent", "cmd:agents"), new("New chat", "cmd:new") };

        await channel.SendAsync(
            secret,
            new ChannelOutboundMessage(
                Guid.NewGuid(),
                msg.ExternalSpaceId,
                "Status",
                $"{where}\n{threadLine}\n{notifyLine}{yoloLine}",
                Actions: buttons,
                ReplyToExternalMessageId: msg.ExternalMessageId,
                ExternalThreadId: msg.ExternalThreadId),
            ct);
    }

    private async Task HandleStopCommandAsync(
        ChannelInboundMessage msg,
        IMessagingChannel channel,
        ChannelConfig cfg,
        string secret,
        ChannelAccount account,
        Person person,
        bool isDedicatedBot,
        CancellationToken ct)
    {
        var targetThreadId = await ResolveActiveThreadIdAsync(msg, cfg, account, isDedicatedBot, ct);

        if (targetThreadId is not { } threadId)
        {
            await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                "Nothing is running right now.", msg.ExternalMessageId, ct);
            return;
        }

        var stoppedCount = 0;
        await CommitThreadPostAsync(async (session, outbox) =>
        {
            var (found, stopped, cascade) = await ThreadStopping.StopAllRunningAsync(
                session, threadId, person.Id, clock, ct);
            if (!found || stopped == 0)
                return false;

            stoppedCount = stopped;
            foreach (var outbound in cascade)
                await outbox.PublishAsync(outbound);
            return true;
        }, ct);

        await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
            stoppedCount > 0 ? "Stopped the active turn." : "Nothing is running right now.",
            msg.ExternalMessageId, ct);
    }

    private async Task HandleYoloCommandAsync(
        ChannelInboundMessage msg,
        IMessagingChannel channel,
        ChannelConfig cfg,
        string secret,
        ChannelAccount account,
        Person person,
        bool isDedicatedBot,
        string argument,
        CancellationToken ct)
    {
        var arg = argument.Trim().ToLowerInvariant();
        if (arg is not ("" or "on" or "off" or "1h" or "8h"))
        {
            await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                "Use /yolo (8h), /yolo 1h, /yolo 8h, or /yolo off.",
                msg.ExternalMessageId, ct);
            return;
        }

        var targetThreadId = await ResolveActiveThreadIdAsync(msg, cfg, account, isDedicatedBot, ct);
        if (targetThreadId is not { } threadId)
        {
            await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                "No active conversation yet. Send a message first, then send /yolo.",
                msg.ExternalMessageId, ct);
            return;
        }

        if (arg == "off")
        {
            var outcome = ThreadYoloOutcome.NotFound;
            await CommitThreadPostAsync(async (session, outbox) =>
            {
                var (result, _, cascade) = await ThreadYolo.SetAsync(session, threadId, person, enabled: false, clock, ct);
                outcome = result;
                if (result != ThreadYoloOutcome.Ok)
                    return false;

                foreach (var outbound in cascade)
                    await outbox.PublishAsync(outbound);
                return true;
            }, ct);

            var reply = outcome switch
            {
                ThreadYoloOutcome.Ok => "Yolo mode is off for this chat.",
                ThreadYoloOutcome.Archived => "This room is archived.",
                _ => "That conversation is no longer open.",
            };
            await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                reply, msg.ExternalMessageId, ct);
            return;
        }

        await using var q = store.QuerySession();
        var thread = await q.LoadAsync<ConversationThread>(threadId, ct);
        var room = thread is { Closed: false } ? await q.LoadAsync<Room>(thread.RoomId, ct) : null;
        if (thread is not { Closed: false } || room is null || room.Gone || room.OrgId != person.OrgId || !room.People.Contains(person.Id))
        {
            await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                "That conversation is no longer open.", msg.ExternalMessageId, ct);
            return;
        }
        if (room.Archived)
        {
            await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                "This room is archived.", msg.ExternalMessageId, ct);
            return;
        }
        if (room.Kind == RoomKind.Shared && !room.AllowMemberYolo)
        {
            await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                ThreadYolo.DisabledByRoomMessage, msg.ExternalMessageId, ct);
            return;
        }

        var requestedLabel = arg == "1h" ? "1 hour" : "8 hours";
        var buttons = arg == "1h"
            ? new List<ChannelActionButton>
            {
                new("Enable yolo (1h)", $"cmd:yolo:on:{threadId:N}:60"),
                new("8h instead", $"cmd:yolo:on:{threadId:N}:480"),
                new("Cancel", "cmd:yolo:cancel"),
            }
            : new List<ChannelActionButton>
            {
                new("Enable yolo (8h)", $"cmd:yolo:on:{threadId:N}:480"),
                new("1h instead", $"cmd:yolo:on:{threadId:N}:60"),
                new("Cancel", "cmd:yolo:cancel"),
            };

        await channel.SendAsync(
            secret,
            new ChannelOutboundMessage(
                Guid.NewGuid(),
                msg.ExternalSpaceId,
                "Yolo mode",
                $"Turn on yolo mode for this chat for {requestedLabel}?\n\nYour agent will auto-approve eligible workspace, trusted MCP, list, knowledge, and draft actions on your turns. Hardlines (`rm -rf`, `git push --force`), untrusted MCP servers, `mail_send`, irreversible deletes, and org admin changes still ask.",
                Actions: buttons,
                ReplyToExternalMessageId: msg.ExternalMessageId,
                ExternalThreadId: msg.ExternalThreadId),
            ct);
    }

    private async Task<Guid?> ResolveActiveThreadIdAsync(
        ChannelInboundMessage msg,
        ChannelConfig cfg,
        ChannelAccount account,
        bool isDedicatedBot,
        CancellationToken ct)
    {
        await using var q = store.QuerySession();
        if (isDedicatedBot)
            return account.AgentActiveThreads.TryGetValue(msg.TargetAgentId!, out var tid) ? tid : null;

        if (!string.IsNullOrEmpty(msg.ExternalThreadId))
        {
            var topic = await q.Query<ChannelTopicLink>()
                .FirstOrDefaultAsync(t => t.ChannelId == msg.ChannelId
                    && t.BotKey == cfg.BotKey
                    && t.ExternalSpaceId == msg.ExternalSpaceId
                    && t.ExternalThreadId == msg.ExternalThreadId, ct);
            return topic?.ActiveThreadId;
        }

        return account.ActiveThreadId;
    }

    private static string FormatTimeInZone(DateTimeOffset timestamp, string? timeZoneId)
    {
        var zone = TimeZoneInfo.Utc;
        if (!string.IsNullOrWhiteSpace(timeZoneId))
        {
            try
            {
                zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
            }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }

        return TimeZoneInfo.ConvertTime(timestamp, zone).ToString("h:mm tt", CultureInfo.InvariantCulture);
    }

    private async Task ResetActiveThreadForScopeAsync(
        ChannelAccount account,
        ChannelConfig cfg,
        string? targetAgentId,
        string? externalThreadId,
        string externalSpaceId,
        CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        var tracked = await session.LoadAsync<ChannelAccount>(account.Id, ct) ?? account;

        if (!string.IsNullOrEmpty(targetAgentId))
        {
            tracked.AgentActiveThreads.Remove(targetAgentId);
        }
        else if (!string.IsNullOrEmpty(externalThreadId))
        {
            var topic = await session.Query<ChannelTopicLink>()
                .FirstOrDefaultAsync(t => t.ChannelId == account.ChannelId
                    && t.BotKey == cfg.BotKey
                    && t.ExternalSpaceId == externalSpaceId
                    && t.ExternalThreadId == externalThreadId, ct);
            if (topic is not null)
            {
                topic.ActiveThreadId = null;
                session.Store(topic);
            }
        }
        else
        {
            tracked.ActiveThreadId = null;
            if (!string.IsNullOrEmpty(tracked.ActiveAgentId))
                tracked.AgentActiveThreads.Remove(tracked.ActiveAgentId);
        }

        session.Store(tracked);
        await session.SaveChangesAsync(ct);
    }

    private async Task<(Room Room, Guid ThreadId, string? AgentId, ChannelTopicLink? TopicLink, string? SwitchedAgentId)?> ResolveTargetConversationAsync(
        ChannelInboundMessage msg,
        IMessagingChannel channel,
        ChannelConfig cfg,
        string secret,
        ChannelAccount account,
        Person person,
        CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        var isDedicatedBot = !string.IsNullOrEmpty(msg.TargetAgentId);

        // 1. Swipe-to-reply routes straight into that exact linked room/thread when a turn message link exists;
        // if the user replied to an unlinked bot confirmation/command message (e.g. room switcher), fall through to active context.
        if (!string.IsNullOrEmpty(msg.ReplyToExternalMessageId))
        {
            var spaceKey = isDedicatedBot ? $"{cfg.BotKey}:{msg.ExternalSpaceId}" : msg.ExternalSpaceId;
            var replyLinkId = ChannelIds.MessageLinkId(msg.ChannelId, spaceKey, msg.ReplyToExternalMessageId);
            var replyLink = await session.LoadAsync<ChannelMessageLink>(replyLinkId, ct);
            if (replyLink is not null && replyLink.OrgId == account.OrgId && replyLink.PersonId == person.Id)
            {
                var batch = session.CreateBatchQuery();
                var roomTask = batch.Load<Room>(replyLink.RoomId);
                var threadTask = batch.Load<ConversationThread>(replyLink.ThreadId);
                await batch.Execute(ct);

                var replyRoom = await roomTask;
                var replyThread = await threadTask;
                if (replyRoom is null || replyRoom.OrgId != account.OrgId || replyRoom.Gone || replyRoom.Archived || !replyRoom.People.Contains(person.Id)
                    || replyThread is null || replyThread.Closed || replyThread.RoomId != replyRoom.Id)
                {
                    await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                        "That conversation is closed or no longer accessible.",
                        msg.ExternalMessageId, ct);
                    return null;
                }

                if (isDedicatedBot && (replyRoom.Kind != RoomKind.Private || !replyRoom.Agents.Contains(msg.TargetAgentId!)))
                {
                    await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                        "This bot handles only that agent's private chats.",
                        msg.ExternalMessageId, ct);
                    return null;
                }

                var replyAgent = replyLink.AgentId
                    ?? (replyRoom.Agents.Count == 1 ? replyRoom.Agents[0] : account.ActiveAgentId);
                return (replyRoom, replyThread.Id, replyAgent, null, null);
            }
        }

        // 2. Dedicated per-agent bot routes strictly to that agent's private room.
        if (isDedicatedBot)
        {
            var agent = await session.LoadAsync<AgentDefinition>(msg.TargetAgentId!, ct);
            if (!IsVisibleToPerson(agent, account.OrgId, person.Id))
            {
                await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                    "This agent is no longer available.", msg.ExternalMessageId, ct);
                return null;
            }

            var room = await EnsurePrivateRoomAsync(session, person, agent, ct);
            if (account.AgentActiveThreads.TryGetValue(agent.Id, out var existingTid))
            {
                var existingThread = await session.LoadAsync<ConversationThread>(existingTid, ct);
                if (existingThread is { Closed: false } && existingThread.RoomId == room.Id)
                    return (room, existingThread.Id, agent.Id, null, agent.Id);
            }

            var createdTid = await StartNewThreadAsync(session, room, person, msg.Text, agent.DisplayName, ct);
            return (room, createdTid, agent.Id, null, agent.Id);
        }

        // 3. Private-Chat Topic routing (when Telegram Threaded Mode supplies ExternalThreadId).
        if (!string.IsNullOrEmpty(msg.ExternalThreadId))
        {
            var existingTopic = await session.Query<ChannelTopicLink>()
                .FirstOrDefaultAsync(t => t.ChannelId == msg.ChannelId
                    && t.BotKey == cfg.BotKey
                    && t.ExternalSpaceId == msg.ExternalSpaceId
                    && t.ExternalThreadId == msg.ExternalThreadId, ct);

            if (existingTopic is not null && existingTopic.PersonId == person.Id)
            {
                var topicRoom = await session.LoadAsync<Room>(existingTopic.RoomId, ct);
                if (topicRoom is not null && topicRoom.OrgId == account.OrgId && !topicRoom.Gone && !topicRoom.Archived && topicRoom.People.Contains(person.Id))
                {
                    if (existingTopic.ActiveThreadId is { } topicTid)
                    {
                        var existingThread = await session.LoadAsync<ConversationThread>(topicTid, ct);
                        if (existingThread is { Closed: false } && existingThread.RoomId == topicRoom.Id)
                            return (topicRoom, existingThread.Id, existingTopic.AgentId, existingTopic, null);
                    }

                    var newTopicThread = await StartNewThreadAsync(session, topicRoom, person, msg.Text, channel.DisplayName, ct);
                    return (topicRoom, newTopicThread, existingTopic.AgentId, existingTopic, null);
                }
            }

            var fallbackAgent = await ResolveDefaultAgentAsync(session, account.OrgId, person.Id, account.ActiveAgentId, ct);
            if (fallbackAgent is null)
            {
                await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                    "No agents are set up in Meshstead yet.", msg.ExternalMessageId, ct);
                return null;
            }

            var newTopicRoom = await EnsurePrivateRoomAsync(session, person, fallbackAgent, ct);
            var newTid = await StartNewThreadAsync(session, newTopicRoom, person, msg.Text, channel.DisplayName, ct);
            var topicLink = new ChannelTopicLink
            {
                Id = ChannelIds.TopicLinkId(msg.ChannelId, cfg.BotKey, msg.ExternalSpaceId, newTopicRoom.Id),
                OrgId = account.OrgId,
                PersonId = person.Id,
                ChannelId = msg.ChannelId,
                BotKey = cfg.BotKey,
                ExternalSpaceId = msg.ExternalSpaceId,
                ExternalThreadId = msg.ExternalThreadId,
                RoomId = newTopicRoom.Id,
                AgentId = fallbackAgent.Id,
                ActiveThreadId = newTid,
                CreatedAt = clock.GetUtcNow(),
            };
            return (newTopicRoom, newTid, fallbackAgent.Id, topicLink, null);
        }

        // 4. Smart @agent routing in flat org-bot DM.
        var orgAgents = await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == account.OrgId
                && a.ArchivedAt == null
                && (a.OwnerPersonId == null || a.OwnerPersonId == person.Id)
                && !(a.Runtime == AgentRuntimeKind.ExternalAcp && a.OwnerPersonId == null))
            .OrderBy(a => a.DisplayName)
            .ToListAsync(ct);

        if (TryMatchLeadingMention(msg.Text, orgAgents) is { } mentionedAgent)
        {
            var currentRoom = account.ActiveRoomId is { } crid ? await session.LoadAsync<Room>(crid, ct) : null;
            var keepSharedRoom = currentRoom is { Kind: RoomKind.Shared, Gone: false, Archived: false }
                && currentRoom.People.Contains(person.Id)
                && currentRoom.Agents.Contains(mentionedAgent.Id);

            if (!keepSharedRoom)
            {
                var targetRoom = await EnsurePrivateRoomAsync(session, person, mentionedAgent, ct);
                if (account.AgentActiveThreads.TryGetValue(mentionedAgent.Id, out var resumeTid))
                {
                    var resumeThread = await session.LoadAsync<ConversationThread>(resumeTid, ct);
                    if (resumeThread is { Closed: false } && resumeThread.RoomId == targetRoom.Id)
                        return (targetRoom, resumeThread.Id, mentionedAgent.Id, null, mentionedAgent.Id);
                }

                var freshTid = await StartNewThreadAsync(session, targetRoom, person, msg.Text, channel.DisplayName, ct);
                return (targetRoom, freshTid, mentionedAgent.Id, null, mentionedAgent.Id);
            }
        }

        // 5. Reuse open active room/thread if still valid.
        if (account.ActiveRoomId is { } activeRoomId && account.ActiveThreadId is { } activeThreadId)
        {
            var batch = session.CreateBatchQuery();
            var roomTask = batch.Load<Room>(activeRoomId);
            var threadTask = batch.Load<ConversationThread>(activeThreadId);
            await batch.Execute(ct);

            var activeRoom = await roomTask;
            var activeThread = await threadTask;
            if (activeRoom is not null && activeRoom.OrgId == account.OrgId && !activeRoom.Gone && !activeRoom.Archived
                && activeRoom.People.Contains(person.Id)
                && activeThread is not null && !activeThread.Closed && activeThread.RoomId == activeRoom.Id)
            {
                var activeAgent = activeRoom.Kind == RoomKind.Private && activeRoom.Agents.Count == 1
                    ? activeRoom.Agents[0]
                    : account.ActiveAgentId;
                return (activeRoom, activeThread.Id, activeAgent, null, null);
            }
        }

        // 6. Start a fresh thread in the active room (if shared & valid) or active/first agent's private room.
        if (account.ActiveRoomId is { } savedRoomId)
        {
            var savedRoom = await session.LoadAsync<Room>(savedRoomId, ct);
            if (savedRoom is not null && savedRoom.OrgId == account.OrgId && !savedRoom.Gone && !savedRoom.Archived && savedRoom.People.Contains(person.Id))
            {
                var tid = await StartNewThreadAsync(session, savedRoom, person, msg.Text, channel.DisplayName, ct);
                var agentInRoom = savedRoom.Kind == RoomKind.Private && savedRoom.Agents.Count == 1
                    ? savedRoom.Agents[0]
                    : account.ActiveAgentId;
                return (savedRoom, tid, agentInRoom, null, agentInRoom);
            }
        }

        var agentToUse = !string.IsNullOrEmpty(account.ActiveAgentId)
            ? orgAgents.FirstOrDefault(a => a.Id == account.ActiveAgentId) ?? orgAgents.FirstOrDefault()
            : orgAgents.FirstOrDefault();

        if (agentToUse is null)
        {
            await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, msg.ExternalThreadId, "Meshstead",
                "No agents are set up in Meshstead yet.",
                msg.ExternalMessageId, ct);
            return null;
        }

        var privateRoom = await EnsurePrivateRoomAsync(session, person, agentToUse, ct);
        var newThreadId = await StartNewThreadAsync(session, privateRoom, person, msg.Text, channel.DisplayName, ct);
        return (privateRoom, newThreadId, agentToUse.Id, null, agentToUse.Id);
    }

    private static AgentDefinition? TryMatchLeadingMention(string text, IReadOnlyList<AgentDefinition> agents)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.StartsWith('@'))
            return null;

        var rest = text[1..];
        var end = 0;
        while (end < rest.Length && !char.IsWhiteSpace(rest[end]) && rest[end] is not (':' or ',' or ';' or '!' or '?'))
            end++;

        if (end == 0)
            return null;

        var token = rest[..end];
        return agents.FirstOrDefault(a => string.Equals(a.Id, token, StringComparison.OrdinalIgnoreCase))
            ?? agents.FirstOrDefault(a => string.Equals(a.DisplayName, token, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<AgentDefinition?> ResolveDefaultAgentAsync(
        IDocumentSession session,
        Guid orgId,
        Guid personId,
        string? preferredAgentId,
        CancellationToken ct)
    {
        var orgAgents = await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == orgId
                && a.ArchivedAt == null
                && (a.OwnerPersonId == null || a.OwnerPersonId == personId)
                && !(a.Runtime == AgentRuntimeKind.ExternalAcp && a.OwnerPersonId == null))
            .OrderBy(a => a.DisplayName)
            .ToListAsync(ct);

        return !string.IsNullOrEmpty(preferredAgentId)
            ? orgAgents.FirstOrDefault(a => a.Id == preferredAgentId) ?? orgAgents.FirstOrDefault()
            : orgAgents.FirstOrDefault();
    }

    private static async Task<Guid> StartNewThreadAsync(
        IDocumentSession session,
        Room room,
        Person person,
        string messageText,
        string fallbackTitle,
        CancellationToken ct)
    {
        var threadId = Guid.NewGuid();
        var title = DeliveryText.PlainPreview(messageText, 60);
        if (string.IsNullOrWhiteSpace(title))
            title = fallbackTitle;

        session.Events.StartStream<ConversationThread>(
            threadId,
            new ThreadStarted(threadId, room.Id, room.OrgId, title, person.Id));

        await session.SaveChangesAsync(ct);
        return threadId;
    }

    private static async Task<Room> EnsurePrivateRoomAsync(
        IDocumentSession session,
        Person person,
        AgentDefinition agent,
        CancellationToken ct)
    {
        var roomId = Room.PrivateRoomId(new PersonId(person.Id), new AgentId(agent.Id));
        var existing = await session.LoadAsync<Room>(roomId, ct);
        if (existing is not null)
            return existing;

        var room = new Room
        {
            Id = roomId,
            OrgId = person.OrgId,
            Kind = RoomKind.Private,
            Name = agent.DisplayName,
            People = [person.Id],
            Agents = [agent.Id],
        };
        session.Store(room);
        await session.SaveChangesAsync(ct);
        return room;
    }

    private async Task<bool> CommitThreadPostAsync(
        Func<IDocumentSession, IMartenOutbox, Task<bool>> write,
        CancellationToken ct)
    {
        var committed = false;
        await CommitRetry.RunAsync(async () =>
        {
            committed = false;
            await using var scope = scopes.CreateAsyncScope();
            var outbox = scope.ServiceProvider.GetRequiredService<IMartenOutbox>();
            await using var session = store.LightweightSession();
            outbox.Enroll(session);

            if (!await write(session, outbox))
                return;

            await session.SaveChangesAsync(ct);
            committed = true;
        }, turnSettings.CommitDelays, clock, ct);

        return committed;
    }

    private async Task SendReplyTextAsync(
        IMessagingChannel channel,
        string secret,
        string spaceId,
        string? externalThreadId,
        string title,
        string body,
        string? replyToExternalMessageId,
        CancellationToken ct)
    {
        try
        {
            await channel.SendAsync(
                secret,
                new ChannelOutboundMessage(
                    Guid.NewGuid(),
                    spaceId,
                    title,
                    body,
                    ReplyToExternalMessageId: replyToExternalMessageId,
                    ExternalThreadId: externalThreadId),
                ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send channel reply on {ChannelId}.", channel.ChannelId);
        }
    }

    private async Task<(string Text, string? FallbackNotice)> ResolveInboundTextAsync(
        ChannelInboundMessage msg,
        IMessagingChannel channel,
        string secret,
        Guid orgId,
        Guid personId,
        CancellationToken ct)
    {
        var baseText = msg.Text?.Trim() ?? "";
        var audioAttachments = msg.Attachments?.Where(a => string.Equals(a.Kind, "audio", StringComparison.OrdinalIgnoreCase)).ToList();
        if (audioAttachments is not { Count: > 0 })
            return (baseText, null);

        if (voiceService is null)
            return (baseText, string.IsNullOrEmpty(baseText) ? "Voice transcription is not available." : null);

        var settings = await voiceService.GetSettingsAsync(orgId, ct);
        if (settings is not { SttEnabled: true })
            return (baseText, string.IsNullOrEmpty(baseText) ? "Voice messages cannot be transcribed because speech-to-text is disabled." : null);

        var maxBytes = settings.MaxAudioBytes > 0 ? settings.MaxAudioBytes : VoiceSettings.DefaultMaxAudioBytes;
        var transcripts = new List<string>(audioAttachments.Count);

        foreach (var att in audioAttachments)
        {
            if (att.SizeBytes is { } sz && sz > maxBytes)
            {
                logger.LogWarning("Skipping inbound audio attachment {FileName} ({SizeBytes} bytes) exceeding limit {MaxBytes}", att.FileName, sz, maxBytes);
                continue;
            }

            try
            {
                await using var audioStream = await channel.DownloadAttachmentAsync(secret, att, maxBytes, ct);
                if (audioStream is null)
                    continue;

                var length = audioStream.CanSeek ? audioStream.Length : (long?)null;
                var result = await voiceService.TranscribeAsync(
                    orgId,
                    personId,
                    audioStream,
                    length,
                    att.FileName,
                    att.ContentType ?? "audio/ogg",
                    modelOverride: null,
                    language: null,
                    prompt: null,
                    responseFormat: "json",
                    ct);

                if (result.Succeeded && !string.IsNullOrWhiteSpace(result.Value!.Text))
                {
                    transcripts.Add(result.Value.Text.Trim());
                }
                else if (result.FailureKind == VoiceFailureKind.SpendCapExceeded)
                {
                    logger.LogInformation("Inbound voice note transcription paused by spend cap for org {OrgId}: {Error}", orgId, result.ErrorMessage);
                    if (transcripts.Count == 0)
                        return (baseText, string.IsNullOrEmpty(baseText) ? result.ErrorMessage : null);
                    break;
                }
                else if (!result.Succeeded)
                {
                    logger.LogWarning("Inbound voice note transcription failed: {Error}", result.ErrorMessage);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unexpected error transcribing inbound voice note {FileName}", att.FileName);
            }
        }

        if (transcripts.Count == 0)
            return (baseText, string.IsNullOrEmpty(baseText) ? "Sorry, I couldn't transcribe that voice message." : null);

        var voiceText = string.Join("\n", transcripts.Select(t => $"[Voice note]: {t}"));
        var combined = string.IsNullOrEmpty(baseText) ? voiceText : $"{baseText}\n\n{voiceText}";
        return (combined, null);
    }

    private async Task<(IReadOnlyList<string> AttachmentIds, int RejectedCount)> IngestInboundMediaAsync(
        IMessagingChannel channel,
        string secret,
        Room room,
        Guid threadId,
        Person person,
        IReadOnlyList<ChannelInboundAttachment> mediaAttachments,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (artifactFiles is null || artifactSettings is null || mediaAttachments.Count == 0)
            return ([], mediaAttachments.Count);

        await using var session = store.LightweightSession();
        var orgSnapshot = await new MartenOrgSnapshotSource(session).GetAsync(new OrgId(room.OrgId), ct);
        if (!AttachmentAuthority.CanUpload(new PersonId(person.Id), room, orgSnapshot))
            return ([], mediaAttachments.Count);

        var chatArtifacts = new ChatArtifactStore(session);
        var (_, artifactBytes) = await chatArtifacts.UsageAsync(threadId, Guid.Empty, ct);
        var attachmentBytes = await session.Query<ChatAttachment>()
            .Where(a => a.ThreadId == threadId)
            .SumAsync(a => a.Size, ct);
        var remaining = artifactSettings.MaxThreadBytes - (artifactBytes + attachmentBytes);

        var accepted = new List<ChatAttachment>();
        var rejected = 0;

        foreach (var att in mediaAttachments.Take(artifactSettings.MaxAttachmentsPerMessage))
        {
            var maxAllowed = Math.Min(artifactSettings.MaxUploadBytes, remaining);
            if (maxAllowed <= 0)
            {
                rejected++;
                continue;
            }

            if (att.SizeBytes is { } declared && declared > maxAllowed)
            {
                logger.LogWarning(
                    "Skipping inbound channel attachment {FileName} ({SizeBytes} bytes) exceeding limit {MaxBytes}.",
                    att.FileName, declared, maxAllowed);
                rejected++;
                continue;
            }

            string? attachmentId = null;
            try
            {
                await using var downloadStream = await channel.DownloadAttachmentAsync(secret, att, maxAllowed, ct);
                if (downloadStream is null)
                {
                    rejected++;
                    continue;
                }

                attachmentId = ArtifactIds.New();
                var stored = await artifactFiles.WriteAsync(threadId, attachmentId, downloadStream, maxAllowed, ct);
                if (stored is null)
                {
                    rejected++;
                    continue;
                }

                ValidatedAttachment? validated;
                string? validationError;
                await using (var readBack = await artifactFiles.OpenReadAsync(threadId, attachmentId, ct))
                {
                    if (readBack is null)
                    {
                        await DeleteArtifactQuietlyAsync(artifactFiles, threadId, attachmentId);
                        rejected++;
                        continue;
                    }

                    (validated, validationError) = await ChatAttachmentPolicy.ValidateAsync(
                        readBack, att.ContentType, att.FileName, stored.Size, ct);
                }

                if (validated is null)
                {
                    logger.LogInformation(
                        "Rejected inbound channel attachment {FileName} on {ChannelId}: {Reason}",
                        att.FileName, channel.ChannelId, validationError ?? "Unsupported file type");
                    await DeleteArtifactQuietlyAsync(artifactFiles, threadId, attachmentId);
                    rejected++;
                    continue;
                }

                var cleanName = ArtifactTitles.Clean(att.FileName, "attachment");
                var extension = ArtifactFileNames.Extension(att.FileName ?? "");
                accepted.Add(new ChatAttachment
                {
                    Id = attachmentId,
                    ThreadId = threadId,
                    RoomId = room.Id,
                    OrgId = room.OrgId,
                    UploadedBy = person.Id,
                    MessageId = null,
                    FileName = cleanName,
                    FileExtension = extension,
                    MediaType = validated.MediaType,
                    Kind = validated.Kind,
                    Size = stored.Size,
                    Sha256 = stored.Sha256,
                    Scope = Scope.Room(new RoomId(room.Id)).ToString(),
                    CreatedAt = now,
                });
                remaining -= stored.Size;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (attachmentId is not null)
                    await DeleteArtifactQuietlyAsync(artifactFiles, threadId, attachmentId);
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unexpected error ingesting inbound channel attachment {FileName} on {ChannelId}.", att.FileName, channel.ChannelId);
                if (attachmentId is not null)
                    await DeleteArtifactQuietlyAsync(artifactFiles, threadId, attachmentId);
                rejected++;
            }
        }

        if (accepted.Count > 0)
        {
            try
            {
                foreach (var item in accepted)
                    session.Insert(item);
                await session.SaveChangesAsync(ct);
            }
            catch
            {
                foreach (var item in accepted)
                    await DeleteArtifactQuietlyAsync(artifactFiles, threadId, item.Id);
                throw;
            }
        }

        return (accepted.Select(a => a.Id).ToList(), rejected);
    }

    private async Task CleanupUnclaimedDraftsAsync(Guid threadId, IReadOnlyList<string> attachmentIds, CancellationToken ct)
    {
        if (artifactFiles is null || attachmentIds.Count == 0)
            return;

        try
        {
            await using var session = store.LightweightSession();
            var loaded = await session.LoadManyAsync<ChatAttachment>(ct, attachmentIds);
            var toDelete = loaded.Where(a => a.ThreadId == threadId && a.MessageId is null).ToList();
            foreach (var item in toDelete)
                session.Delete(item);
            if (toDelete.Count > 0)
                await session.SaveChangesAsync(ct);

            foreach (var item in toDelete)
                await DeleteArtifactQuietlyAsync(artifactFiles, threadId, item.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not clean up unclaimed inbound draft attachments in thread {ThreadId}.", threadId);
        }
    }

    private async Task DeleteArtifactQuietlyAsync(IArtifactFileStore files, Guid threadId, string attachmentId)
    {
        try
        {
            await files.DeleteAsync(threadId, attachmentId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not delete rejected inbound attachment {AttachmentId} in thread {ThreadId}.", attachmentId, threadId);
        }
    }

    private static (ChannelConfig Config, string Secret) PickBot(
        IReadOnlyList<(ChannelConfig Config, string Secret)> activeConfigs,
        Guid? orgId)
    {
        if (orgId is { } id)
        {
            var match = activeConfigs.FirstOrDefault(c => c.Config.OrgId == id);
            if (match != default) return match;
        }
        return activeConfigs[0];
    }
}
