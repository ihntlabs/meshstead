using JasperFx;
using Marten;
using Meshstead.Agents;
using Meshstead.Delivery;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Delivery;

/// <summary>
/// Evaluates a committed notification intent (<see cref="RequestDelivery"/>), checks live authorization, job notify state,
/// source existence, and active thread presence, persists one deterministic <see cref="Meshstead.Delivery.Delivery"/> document,
/// and fans out one <see cref="SendWebPush"/> per registered device.
/// </summary>
public static class RequestDeliveryHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<DocumentAlreadyExistsException>().Discard();

    public static async Task<OutgoingMessages> Handle(
        RequestDelivery cmd,
        IDocumentSession session,
        ConnectionRegistry registry,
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
        await batch.Execute(ct);

        if (await existing is not null) return [];

        var devices = await devicesTask;
        if (devices.Count == 0) return [];

        var person = await personTask;
        var room = await roomTask;
        var thread = await threadTask;
        if (person is null || person.OrgId != cmd.OrgId) return [];
        if (room is null || room.Gone || room.OrgId != cmd.OrgId || !room.People.Contains(cmd.PersonId)) return [];
        if (thread is null || thread.Closed || thread.RoomId != room.Id) return [];

        // Check active thread presence (suppressed if user currently has this exact thread open & visible).
        if (registry.IsViewingThread(new PersonId(cmd.PersonId), cmd.ThreadId))
            return [];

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

        var (title, body) = FormatContent(cmd.Kind, agentName, job?.Name, room, message, pending);
        var now = clock.GetUtcNow();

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
            CreatedAt = now,
            Channels =
            {
                [WebPushChannel.Id] = new ChannelDeliveryStatus(ChannelDeliveryState.Pending, now),
            },
        };

        session.Insert(delivery);

        var outgoing = new OutgoingMessages();
        foreach (var device in devices)
            outgoing.Add(new SendWebPush(delivery.Id, device.Id));
        return outgoing;
    }

    private static (string Title, string Body) FormatContent(
        DeliveryKind kind,
        string? agentName,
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
        _ => ("Meshstead", DeliveryText.PlainPreview(message?.Text)),
    };
}
