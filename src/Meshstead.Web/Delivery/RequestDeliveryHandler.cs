using JasperFx;
using Marten;
using Meshstead.Agents;
using Meshstead.Channels;
using Meshstead.Delivery;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Channels;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Delivery;

/// <summary>
/// Evaluates a committed notification intent (<see cref="RequestDelivery"/>), checks live authorization, job notify state,
/// source existence, and active thread presence, persists one deterministic <see cref="Meshstead.Delivery.Delivery"/> document,
/// and fans out per-device Web Push and eligible messaging-channel sends.
/// </summary>
public static class RequestDeliveryHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<DocumentAlreadyExistsException>().Discard();

    public static async Task<OutgoingMessages> Handle(
        RequestDelivery cmd,
        IDocumentSession session,
        ConnectionRegistry registry,
        ChannelDirectory channels,
        TimeProvider clock,
        CancellationToken ct)
    {
        var deliveryId = DeliveryIds.For(cmd.PersonId, cmd.SourceKey);

        var batch = session.CreateBatchQuery();
        var existing = batch.Load<Meshstead.Delivery.Delivery>(deliveryId);
        var personTask = batch.Load<Person>(cmd.PersonId);
        var roomTask = batch.Load<Room>(cmd.RoomId);
        var threadTask = batch.Load<ConversationThread>(cmd.ThreadId);
        var messageTask = cmd.MessageId is { } mid ? batch.Load<MessageRecord>(mid) : null;
        var devicesTask = batch.Query<PushDevice>()
            .Where(d => d.OrgId == cmd.OrgId && d.PersonId == cmd.PersonId)
            .ToList();
        var accountsTask = batch.Query<ChannelAccount>()
            .Where(a => a.OrgId == cmd.OrgId && a.PersonId == cmd.PersonId)
            .ToList();
        var configsTask = batch.Query<ChannelConfig>()
            .Where(c => c.OrgId == cmd.OrgId && c.Enabled)
            .ToList();
        var bridgesTask = batch.Query<ChannelBridgeConfig>()
            .Where(b => b.OrgId == cmd.OrgId && b.Enabled)
            .ToList();
        var threadPrefTask = batch.Load<ThreadNotificationPref>(ThreadNotificationPref.IdFor(cmd.PersonId, cmd.ThreadId));
        var roomPrefTask = batch.Load<RoomNotificationPref>(RoomNotificationPref.IdFor(cmd.PersonId, cmd.RoomId));
        await batch.Execute(ct);

        if (await existing is not null) return [];

        var now = clock.GetUtcNow();
        var effectiveLevel = ResolveNotificationLevel(await threadPrefTask, await roomPrefTask, now);
        if (!ShouldDeliver(effectiveLevel, cmd.Kind))
            return [];

        var viewingInWeb = registry.IsViewingThread(new PersonId(cmd.PersonId), cmd.ThreadId);

        var devices = await devicesTask;
        var enabledChannels = (await configsTask)
            .Select(c => c.ChannelId)
            .Concat((await bridgesTask).Select(b => b.ChannelId))
            .ToHashSet(StringComparer.Ordinal);
        var configuredAccounts = (await accountsTask)
            .Where(a => enabledChannels.Contains(a.ChannelId) && channels.Has(a.ChannelId))
            .ToList();

        var activeInboundAccount = configuredAccounts
            .Where(a => a.LastInboundThreadId == cmd.ThreadId
                && a.LastInboundAt is { } lastInbound
                && now - lastInbound <= ChannelAccount.ActiveConversationWindow)
            .OrderByDescending(a => a.LastInboundAt)
            .FirstOrDefault();

        bool webPushEligible;
        List<ChannelAccount> eligibleAccounts;
        if (activeInboundAccount is not null)
        {
            // Reply exclusively in the channel driving this conversation — never buzz Web Push or other channels.
            webPushEligible = false;
            eligibleAccounts = [activeInboundAccount];
        }
        else
        {
            webPushEligible = devices.Count > 0 && !viewingInWeb;
            // Never mirror ordinary web-originated agent replies into linked chat channels (Discord/Telegram/Slack)
            // just because the user switched tabs or closed the browser; reserve channel fan-out for proactive
            // notifications (jobs, approvals, mentions, person messages) or channel-initiated conversations above.
            eligibleAccounts = viewingInWeb || cmd.Kind == DeliveryKind.AgentReply
                ? []
                : configuredAccounts.Where(a => a.DeliveryEnabled).ToList();
        }

        var person = await personTask;
        var digestEligible = person is { EmailDigestEnabled: true } && !viewingInWeb;
        if (!webPushEligible && eligibleAccounts.Count == 0 && !digestEligible)
            return [];

        var room = await roomTask;
        var thread = await threadTask;
        if (person is null || person.DisabledAt is not null || person.OrgId != cmd.OrgId || !Enum.IsDefined(person.Role)) return [];
        if (room is null || room.Gone || room.OrgId != cmd.OrgId || !room.People.Contains(cmd.PersonId)) return [];
        if (thread is null || thread.Closed || thread.RoomId != room.Id) return [];

        // Read Job exclusively through JobStore (enforced by ReadPathTests).
        Job? job = cmd.JobId is { } jid ? await JobStore.LoadAsync(session, jid, ct) : null;
        if (cmd.Kind == DeliveryKind.JobPost && (job is null || !job.Notify))
            return [];
        if (cmd.Kind == DeliveryKind.ApprovalRequested && cmd.JobId is not null && (job is null || !job.Notify))
            return [];

        var orgSnapshot = await new MartenOrgSnapshotSource(session).GetAsync(new OrgId(cmd.OrgId), ct);

        MessageRecord? message = messageTask is not null ? await messageTask : null;
        if (cmd.MessageId is not null)
        {
            if (message is null || message.ThreadId != thread.Id) return [];
            if (!VisibilityPolicy.CanSee(new PersonId(cmd.PersonId), message.ToVisibility(), orgSnapshot))
                return [];
        }

        PendingApproval? pending = null;
        if (cmd.Kind == DeliveryKind.ApprovalRequested)
        {
            if (cmd.TurnId is not { } turnId || string.IsNullOrEmpty(cmd.CallId)) return [];
            var key = TurnStepRecord.CallKey(turnId, cmd.CallId);
            if (!thread.PendingApprovals.TryGetValue(key, out pending)) return [];
            if (!ApprovalAuthority.CanSeeCard(new PersonId(cmd.PersonId), pending, new RoomId(room.Id), orgSnapshot))
                return [];
        }

        var agentId = cmd.Kind switch
        {
            DeliveryKind.ApprovalRequested => pending!.Agent,
            DeliveryKind.JobPost when job is not null => job.Agent,
            _ when message?.AuthorKind == AuthorKind.Agent => message.AuthorId,
            _ when job is not null => job.Agent,
            _ => null,
        };
        var agent = !string.IsNullOrEmpty(agentId) ? await session.LoadAsync<AgentDefinition>(agentId, ct) : null;
        var agentName = agent?.DisplayName ?? agentId;

        string? senderName = null;
        if (cmd.Kind is DeliveryKind.PersonMention or DeliveryKind.PersonMessage
            && message?.AuthorKind == AuthorKind.Person
            && Guid.TryParse(message.AuthorId, out var senderId))
        {
            var sender = await session.LoadAsync<Person>(senderId, ct);
            senderName = sender?.DisplayName;
        }

        var (title, body) = FormatContent(cmd.Kind, agentName, senderName, job?.Name, room, message, pending);

        var delivery = new Meshstead.Delivery.Delivery
        {
            Id = deliveryId,
            OrgId = cmd.OrgId,
            PersonId = cmd.PersonId,
            RoomId = room.Id,
            ThreadId = thread.Id,
            SourceKey = cmd.SourceKey,
            Kind = cmd.Kind,
            Title = title,
            Body = body,
            Url = $"/rooms/{room.Id}/threads/{thread.Id}",
            MessageId = cmd.MessageId,
            TurnId = cmd.TurnId,
            CallId = cmd.CallId,
            CreatedAt = now,
        };

        if (webPushEligible)
            delivery.Channels[WebPushChannel.Id] = new ChannelDeliveryStatus(ChannelDeliveryState.Pending, now);

        foreach (var account in eligibleAccounts)
            delivery.Channels[account.ChannelId] = new ChannelDeliveryStatus(ChannelDeliveryState.Pending, now);

        session.Insert(delivery);

        var outgoing = new OutgoingMessages();
        if (webPushEligible)
        {
            foreach (var device in devices)
                outgoing.Add(new SendWebPush(delivery.Id, device.Id));
        }

        foreach (var account in eligibleAccounts)
            outgoing.Add(new SendChannelDelivery(delivery.Id, account.Id));

        return outgoing;
    }

    private static NotificationLevel ResolveNotificationLevel(
        ThreadNotificationPref? threadPref,
        RoomNotificationPref? roomPref,
        DateTimeOffset now)
    {
        if (threadPref is not null)
        {
            var expired = threadPref.Level != NotificationLevel.All
                && threadPref.MutedUntil is { } until
                && until <= now;
            if (!expired)
                return threadPref.Level;
        }
        return roomPref?.EffectiveAt(now).Level ?? NotificationLevel.All;
    }

    private static bool ShouldDeliver(NotificationLevel level, DeliveryKind kind) => level switch
    {
        NotificationLevel.Muted => false,
        NotificationLevel.MentionsOnly => kind is DeliveryKind.PersonMention or DeliveryKind.ApprovalRequested,
        _ => true,
    };

    private static (string Title, string Body) FormatContent(
        DeliveryKind kind,
        string? agentName,
        string? senderName,
        string? jobName,
        Room room,
        MessageRecord? message,
        PendingApproval? pending) => kind switch
    {
        DeliveryKind.JobPost => (
            DeliveryText.JobPostTitle(agentName, jobName),
            DeliveryText.PlainPreview(message?.Text)),
        DeliveryKind.ApprovalRequested => (
            DeliveryText.ApprovalTitle(agentName),
            DeliveryText.PlainPreview(pending?.Reason)),
        DeliveryKind.AgentReply => (
            DeliveryText.AgentReplyTitle(agentName, room.Name, room.Kind == RoomKind.Shared),
            DeliveryText.PlainPreview(message?.Text)),
        DeliveryKind.JobNotice => (
            DeliveryText.JobNoticeTitle(),
            DeliveryText.PlainPreview(message?.Text)),
        DeliveryKind.PersonMention => (
            DeliveryText.PersonMentionTitle(senderName, room.Name, room.Kind == RoomKind.Shared),
            DeliveryText.PlainPreview(message?.Text)),
        DeliveryKind.PersonMessage => (
            DeliveryText.PersonMessageTitle(senderName, room.Name, room.Kind == RoomKind.Shared),
            DeliveryText.PlainPreview(message?.Text)),
        _ => ("Meshstead", DeliveryText.PlainPreview(message?.Text)),
    };
}
