using JasperFx.Core;
using Marten;
using Meshstead.Agents;
using Meshstead.Artifacts;
using Meshstead.Channels;
using Meshstead.Delivery;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Channels;
using Microsoft.Extensions.Logging;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Delivery;

/// <summary>
/// Dispatches one authorized <see cref="Delivery"/> over a linked <see cref="ChannelAccount"/>,
/// routing to a dedicated per-agent bot or Private-Chat Topic when configured and re-verifying
/// live room membership, visibility, and approval state immediately before sending.
/// </summary>
public static class SendChannelDeliveryHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<ChannelTransientException>()
            .ScheduleRetry(5.Seconds(), 30.Seconds(), 2.Minutes())
            .Then.Discard();

    public static async Task<RecordDeliveryChannelStatus?> Handle(
        SendChannelDelivery cmd,
        IDocumentSession session,
        ChannelDirectory channels,
        ChannelSecretStore secretStore,
        ChatArtifactStore chatArtifacts,
        IArtifactFileStore artifactFiles,
        ArtifactSettings artifactSettings,
        PublicUrl publicUrl,
        TimeProvider clock,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger(typeof(SendChannelDeliveryHandler));

        var batch = session.CreateBatchQuery();
        var deliveryTask = batch.Load<Meshstead.Delivery.Delivery>(cmd.DeliveryId);
        var accountTask = batch.Load<ChannelAccount>(cmd.AccountId);
        await batch.Execute(ct);

        var delivery = await deliveryTask;
        var account = await accountTask;
        var now = clock.GetUtcNow();
        var isActiveInbound = account is not null
            && delivery is not null
            && account.LastInboundThreadId == delivery.ThreadId
            && account.LastInboundAt is { } lastInbound
            && now - lastInbound <= ChannelAccount.ActiveConversationWindow;

        if (delivery is null || account is null || (!account.DeliveryEnabled && !isActiveInbound)
            || account.PersonId != delivery.PersonId || account.OrgId != delivery.OrgId)
            return null;

        var channel = channels.Find(account.ChannelId);
        if (channel is null)
            return null;

        var metaBatch = session.CreateBatchQuery();
        var personTask = metaBatch.Load<Person>(delivery.PersonId);
        var roomTask = metaBatch.Load<Room>(delivery.RoomId);
        var threadTask = metaBatch.Load<ConversationThread>(delivery.ThreadId);
        var messageTask = delivery.MessageId is { } mid ? metaBatch.Load<MessageRecord>(mid) : null;
        await metaBatch.Execute(ct);

        var person = await personTask;
        if (person is null || person.DisabledAt is not null || person.OrgId != delivery.OrgId || !Enum.IsDefined(person.Role))
            return null;

        var room = await roomTask;
        var thread = await threadTask;
        if (room is null || room.Gone || !room.People.Contains(delivery.PersonId))
            return null;
        if (thread is null || thread.Closed || thread.RoomId != room.Id)
            return null;

        var orgSnapshot = await new MartenOrgSnapshotSource(session).GetAsync(new OrgId(delivery.OrgId), ct);

        MessageRecord? message = messageTask is not null ? await messageTask : null;
        if (delivery.MessageId is not null)
        {
            if (message is null || message.ThreadId != thread.Id)
                return null;
            if (!VisibilityPolicy.CanSee(new PersonId(delivery.PersonId), message.ToVisibility(), orgSnapshot))
                return null;
        }

        PendingApproval? pending = null;
        if (delivery.Kind == DeliveryKind.ApprovalRequested)
        {
            if (delivery.TurnId is not { } turnId || string.IsNullOrEmpty(delivery.CallId))
                return null;
            var key = TurnStepRecord.CallKey(turnId, delivery.CallId);
            if (!thread.PendingApprovals.TryGetValue(key, out pending))
                return null;
            if (pending.ExpiresAt <= now)
                return null;
            if (!ApprovalAuthority.CanSeeCard(new PersonId(delivery.PersonId), pending, new RoomId(room.Id), orgSnapshot))
                return null;
        }

        var agentId = delivery.Kind switch
        {
            DeliveryKind.ApprovalRequested => pending!.Agent,
            _ when message?.AuthorKind == AuthorKind.Agent => message.AuthorId,
            _ when room.Agents.Count == 1 => room.Agents[0],
            _ => null,
        };
        var agent = !string.IsNullOrEmpty(agentId) ? await session.LoadAsync<AgentDefinition>(agentId, ct) : null;

        var resolvedBot = await secretStore.TryResolveBotForDeliveryAsync(
            delivery.OrgId,
            account.ChannelId,
            account,
            agentId,
            room.Kind == RoomKind.Private,
            ct);
        if (resolvedBot is not { } bot)
            return null;

        string body;
        IReadOnlyList<ChannelActionButton>? buttons = null;

        if (delivery.Kind == DeliveryKind.ApprovalRequested)
        {
            var token = ChannelApprovalAction.NewToken();
            var action = new ChannelApprovalAction
            {
                Id = token,
                OrgId = delivery.OrgId,
                PersonId = delivery.PersonId,
                RoomId = delivery.RoomId,
                ThreadId = delivery.ThreadId,
                TurnId = delivery.TurnId!.Value,
                CallId = delivery.CallId!,
                ExpiresAt = pending!.ExpiresAt,
            };
            session.Insert(action);

            var reason = string.IsNullOrWhiteSpace(pending.Reason) ? delivery.Body : pending.Reason.Trim();
            var mailExcerpt = FormatMailApprovalExcerpt(pending);
            body = string.IsNullOrWhiteSpace(pending.Tool)
                ? $"{reason}{mailExcerpt}"
                : $"{reason}{mailExcerpt}\nTool: {pending.Tool}";
            buttons =
            [
                new("Approve", ChannelApprovalAction.GrantData(token)),
                new("Deny", ChannelApprovalAction.DenyData(token)),
            ];
        }
        else
        {
            body = !string.IsNullOrWhiteSpace(message?.Text) ? message.Text : delivery.Body;
        }

        // Resolve or auto-create a Private-Chat Topic when the org bot has Threaded Mode enabled.
        ChannelTopicLink? topicLink = null;
        if (!bot.IsDedicatedAgentBot && bot.Config.HasTopicsEnabled)
        {
            var topicLinkId = ChannelIds.TopicLinkId(account.ChannelId, bot.Config.BotKey, account.ExternalSpaceId, room.Id);
            topicLink = await session.LoadAsync<ChannelTopicLink>(topicLinkId, ct);
            if (topicLink is null)
            {
                var topicTitle = room.Kind == RoomKind.Private
                    ? (agent?.DisplayName ?? room.Name)
                    : $"# {room.Name}";
                var createdTopicId = await channel.CreateTopicAsync(bot.Secret, account.ExternalSpaceId, topicTitle, ct);
                if (!string.IsNullOrEmpty(createdTopicId))
                {
                    topicLink = new ChannelTopicLink
                    {
                        Id = topicLinkId,
                        OrgId = delivery.OrgId,
                        PersonId = delivery.PersonId,
                        ChannelId = account.ChannelId,
                        BotKey = bot.Config.BotKey,
                        ExternalSpaceId = account.ExternalSpaceId,
                        ExternalThreadId = createdTopicId,
                        RoomId = room.Id,
                        AgentId = room.Kind == RoomKind.Private ? agentId : null,
                        ActiveThreadId = delivery.ThreadId,
                        CreatedAt = now,
                    };
                }
            }
            else
            {
                topicLink.ActiveThreadId = delivery.ThreadId;
            }

            if (topicLink is not null)
                session.Store(topicLink);
        }

        var isPrivateReply = delivery.Kind == DeliveryKind.AgentReply && room.Kind == RoomKind.Private;
        var omitHeader = isPrivateReply && (bot.IsDedicatedAgentBot || topicLink is not null);
        var omitUrl = isPrivateReply;

        var fullUrl = $"{publicUrl.Value.ToString().TrimEnd('/')}{delivery.Url}";
        var outbound = new ChannelOutboundMessage(
            delivery.Id,
            account.ExternalSpaceId,
            delivery.Title,
            body,
            fullUrl,
            buttons,
            ExternalThreadId: topicLink?.ExternalThreadId,
            OmitHeader: omitHeader,
            OmitUrl: omitUrl);

        var result = await channel.SendAsync(bot.Secret, outbound, ct);
        switch (result.Outcome)
        {
            case ChannelSendOutcome.Sent:
                account.LastDeliveredAt = now;
                session.Store(account);

                if (!string.IsNullOrEmpty(result.ExternalMessageId))
                {
                    var spaceKey = bot.IsDedicatedAgentBot ? $"{bot.Config.BotKey}:{account.ExternalSpaceId}" : account.ExternalSpaceId;
                    session.Store(new ChannelMessageLink
                    {
                        Id = ChannelIds.MessageLinkId(account.ChannelId, spaceKey, result.ExternalMessageId),
                        OrgId = delivery.OrgId,
                        PersonId = delivery.PersonId,
                        ChannelId = account.ChannelId,
                        ExternalSpaceId = account.ExternalSpaceId,
                        ExternalMessageId = result.ExternalMessageId,
                        RoomId = delivery.RoomId,
                        ThreadId = delivery.ThreadId,
                        AgentId = agentId,
                        Direction = ChannelMessageDirection.Outbound,
                        CreatedAt = now,
                    });
                }

                if (delivery.Kind is DeliveryKind.AgentReply or DeliveryKind.JobPost && delivery.TurnId is { } replyTurnId)
                {
                    await SendTurnArtifactsAsync(
                        channel,
                        bot,
                        account,
                        delivery,
                        replyTurnId,
                        agentId,
                        orgSnapshot,
                        result.ExternalMessageId,
                        topicLink?.ExternalThreadId,
                        session,
                        chatArtifacts,
                        artifactFiles,
                        artifactSettings,
                        now,
                        logger,
                        ct);
                }

                return new RecordDeliveryChannelStatus(delivery.Id, account.ChannelId, ChannelDeliveryState.Sent, now);

            case ChannelSendOutcome.Unreachable:
                if (bot.IsDedicatedAgentBot && !string.IsNullOrEmpty(agentId))
                {
                    account.ActivatedAgentBots.RemoveAll(a => string.Equals(a, agentId, StringComparison.Ordinal));
                }
                else
                {
                    account.DeliveryEnabled = false;
                }
                session.Store(account);
                logger.LogInformation(
                    "Disabled {ChannelId} delivery ({BotKey}) for account {AccountId} after unreachable response ({StatusCode}).",
                    account.ChannelId, bot.Config.BotKey, account.Id, result.StatusCode);
                return new RecordDeliveryChannelStatus(
                    delivery.Id, account.ChannelId, ChannelDeliveryState.Failed, now, result.Reason ?? "Unreachable");

            case ChannelSendOutcome.TransientFailure:
                logger.LogWarning(
                    "Transient {ChannelId} delivery failure for delivery {DeliveryId} account {AccountId}: status {StatusCode}.",
                    account.ChannelId, delivery.Id, account.Id, result.StatusCode);
                throw new ChannelTransientException(account.ChannelId, result.StatusCode, result.Reason);

            case ChannelSendOutcome.PermanentFailure:
                logger.LogWarning(
                    "Permanent {ChannelId} delivery failure for delivery {DeliveryId} account {AccountId}: status {StatusCode} ({Reason}).",
                    account.ChannelId, delivery.Id, account.Id, result.StatusCode, result.Reason);
                return new RecordDeliveryChannelStatus(
                    delivery.Id, account.ChannelId, ChannelDeliveryState.Failed, now, result.Reason);

            default:
                return null;
        }
    }

    private static async Task SendTurnArtifactsAsync(
        IMessagingChannel channel,
        (ChannelConfig Config, string Secret, bool IsDedicatedAgentBot) bot,
        ChannelAccount account,
        Meshstead.Delivery.Delivery delivery,
        Guid turnId,
        string? agentId,
        OrgSnapshot orgSnapshot,
        string? replyToExternalMessageId,
        string? externalThreadId,
        IDocumentSession session,
        ChatArtifactStore chatArtifacts,
        IArtifactFileStore artifactFiles,
        ArtifactSettings artifactSettings,
        DateTimeOffset now,
        ILogger logger,
        CancellationToken ct)
    {
        var visible = await chatArtifacts.ListForViewerAsync(
            delivery.ThreadId,
            new PersonId(delivery.PersonId),
            orgSnapshot,
            ct);

        var turnArtifacts = visible.Where(a => a.TurnId == turnId).ToList();
        if (turnArtifacts.Count == 0)
            return;

        foreach (var artifact in turnArtifacts)
        {
            if (artifact.Size <= 0 || artifact.Size > artifactSettings.MaxUploadBytes)
            {
                logger.LogDebug(
                    "Skipping outbound channel artifact {ArtifactId} ({Size} bytes) outside upload limit {MaxUploadBytes}.",
                    artifact.Id, artifact.Size, artifactSettings.MaxUploadBytes);
                continue;
            }

            try
            {
                await using var stream = await artifactFiles.OpenReadAsync(delivery.ThreadId, artifact.Id, ct);
                if (stream is null)
                    continue;

                var fileName = ArtifactFileNames.DownloadName(
                    string.IsNullOrWhiteSpace(artifact.Title) ? "file" : artifact.Title,
                    artifact.FileExtension);
                var contentType = string.IsNullOrWhiteSpace(artifact.MediaType)
                    ? "application/octet-stream"
                    : artifact.MediaType;
                var caption = string.IsNullOrWhiteSpace(artifact.Title) ? null : artifact.Title;

                var fileResult = await channel.SendFileAsync(
                    bot.Secret,
                    account.ExternalSpaceId,
                    new ChannelOutboundFile(fileName, contentType, stream, caption),
                    replyToExternalMessageId,
                    externalThreadId,
                    ct);

                if (fileResult.Outcome == ChannelSendOutcome.Sent && !string.IsNullOrEmpty(fileResult.ExternalMessageId))
                {
                    var spaceKey = bot.IsDedicatedAgentBot
                        ? $"{bot.Config.BotKey}:{account.ExternalSpaceId}"
                        : account.ExternalSpaceId;
                    session.Store(new ChannelMessageLink
                    {
                        Id = ChannelIds.MessageLinkId(account.ChannelId, spaceKey, fileResult.ExternalMessageId),
                        OrgId = delivery.OrgId,
                        PersonId = delivery.PersonId,
                        ChannelId = account.ChannelId,
                        ExternalSpaceId = account.ExternalSpaceId,
                        ExternalMessageId = fileResult.ExternalMessageId,
                        RoomId = delivery.RoomId,
                        ThreadId = delivery.ThreadId,
                        AgentId = agentId,
                        Direction = ChannelMessageDirection.Outbound,
                        CreatedAt = now,
                    });
                }
                else if (fileResult.Outcome != ChannelSendOutcome.Sent)
                {
                    logger.LogWarning(
                        "Failed to send outbound artifact {ArtifactId} on {ChannelId}: {Outcome} ({Reason}).",
                        artifact.Id, account.ChannelId, fileResult.Outcome, fileResult.Reason);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Unexpected error sending outbound artifact {ArtifactId} on {ChannelId}.",
                    artifact.Id, account.ChannelId);
            }
        }
    }

    internal static string FormatMailApprovalExcerpt(PendingApproval pending)
    {
        if (pending.Tool is not ("mail_send" or "mail_draft") || string.IsNullOrWhiteSpace(pending.ArgumentsJson))
            return "";
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(pending.ArgumentsJson);
            if (!doc.RootElement.TryGetProperty("body", out var bodyEl) || bodyEl.ValueKind != System.Text.Json.JsonValueKind.String)
                return "";
            var raw = bodyEl.GetString();
            if (string.IsNullOrWhiteSpace(raw)) return "";

            var cleaned = new string([.. raw.Trim().Where(c => c == '\n' || c == '\t' || !char.IsControl(c))]);
            if (string.IsNullOrWhiteSpace(cleaned)) return "";

            const int maxChars = 500;
            var excerpt = cleaned.Length <= maxChars
                ? cleaned
                : $"{cleaned[..maxChars].TrimEnd()}\n… (truncated — open web UI for full email)";
            return $"\n\nBody:\n{excerpt}";
        }
        catch (System.Text.Json.JsonException)
        {
            return "";
        }
    }
}
