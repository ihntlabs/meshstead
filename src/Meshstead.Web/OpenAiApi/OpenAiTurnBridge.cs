using System.Security.Cryptography;
using System.Text;
using Marten;
using Meshstead.Addressing;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Meshstead.Web.Chat;
using Wolverine;

namespace Meshstead.Web.OpenAiApi;

/// <summary>
/// Shared bridge for OpenAI-compatible endpoints: resolves the target agent, ensures the caller's
/// private room and conversation thread exist, posts via <see cref="ThreadPosting.PostWithAttachmentsAsync"/>,
/// dispatches the resulting cascade, and returns a live <see cref="OpenAiTurnTap.TurnSubscription"/>.
/// </summary>
public static class OpenAiTurnBridge
{
    public static async Task<AgentDefinition?> ResolveAgentAsync(
        IQuerySession session,
        Person caller,
        string? model,
        string? defaultAgentId,
        CancellationToken ct)
    {
        var candidate = !string.IsNullOrWhiteSpace(model) ? model.Trim() : defaultAgentId;
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            if (!AgentId.TryParse(candidate, out var aid))
                return null;

            var agent = await session.LoadAsync<AgentDefinition>(aid.Value, ct);
            return agent is not null && agent.OrgId == caller.OrgId ? agent : null;
        }

        return await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId)
            .OrderBy(a => a.Id)
            .FirstOrDefaultAsync(ct);
    }

    public static async Task<Room> EnsurePrivateRoomAsync(
        IDocumentSession session,
        Person caller,
        AgentDefinition agent,
        CancellationToken ct)
    {
        var roomId = Room.PrivateRoomId(new PersonId(caller.Id), new AgentId(agent.Id));
        var existing = await session.LoadAsync<Room>(roomId, ct);
        if (existing is not null)
            return existing;

        var room = new Room
        {
            Id = roomId,
            OrgId = caller.OrgId,
            Kind = RoomKind.Private,
            Name = agent.DisplayName,
            People = [caller.Id],
            Agents = [agent.Id],
        };
        session.Store(room);
        await session.SaveChangesAsync(ct);
        return room;
    }

    public static async Task<(Guid ThreadId, bool IsNew, bool NotFound)> ResolveOrCreateThreadAsync(
        IDocumentSession session,
        Person caller,
        Room room,
        string? sessionKey,
        Guid? existingThreadId,
        string? title,
        CancellationToken ct)
    {
        if (existingThreadId is { } tid)
        {
            var stream = await session.Events.FetchForWriting<ConversationThread>(tid, ct);
            if (stream.Aggregate is not { Closed: false } thread || thread.RoomId != room.Id)
                return (Guid.Empty, false, true);

            return (tid, false, false);
        }

        if (!string.IsNullOrWhiteSpace(sessionKey))
        {
            var derivedId = DeriveSessionThreadId(caller.Id, room.Id, sessionKey.Trim());
            var stream = await session.Events.FetchForWriting<ConversationThread>(derivedId, ct);
            if (stream.Aggregate is { Closed: false })
                return (derivedId, false, false);

            if (stream.Aggregate is null)
            {
                session.Events.StartStream<ConversationThread>(
                    derivedId,
                    new ThreadStarted(derivedId, room.Id, room.OrgId, NormalizeTitle(title), caller.Id));
                await session.SaveChangesAsync(ct);
                return (derivedId, true, false);
            }
        }

        var freshId = Guid.NewGuid();
        session.Events.StartStream<ConversationThread>(
            freshId,
            new ThreadStarted(freshId, room.Id, room.OrgId, NormalizeTitle(title), caller.Id));
        await session.SaveChangesAsync(ct);
        return (freshId, true, false);
    }

    public static async Task<(Guid TurnId, OpenAiTurnTap.TurnSubscription Subscription)> DispatchTurnAsync(
        IDocumentSession session,
        IServiceScopeFactory scopes,
        OpenAiTurnTap tap,
        Room room,
        Guid threadId,
        Person caller,
        AgentDefinition agent,
        string promptText,
        IOrgSnapshotSource snapshots,
        TimeProvider clock,
        EngagementSettings engagement,
        CancellationToken ct)
    {
        var result = await ThreadPosting.PostWithAttachmentsAsync(
            session, room, threadId, caller, promptText,
            attachmentIds: null, snapshots, clock, engagement, ct);

        if (result.Status != ThreadPostStatus.Posted || result.MessageId is null)
            throw new InvalidOperationException($"Failed to post message to thread {threadId}: {result.Status}");

        var turnId = TurnIds.ForTrigger(result.MessageId.Value, agent.Id).Value;
        var subscription = tap.Subscribe(turnId, threadId, agent.Id);

        try
        {
            await session.SaveChangesAsync(ct);
            await using var busScope = scopes.CreateAsyncScope();
            var bus = busScope.ServiceProvider.GetRequiredService<IMessageBus>();
            foreach (var msg in result.Cascade)
                await bus.PublishAsync(msg);
        }
        catch
        {
            subscription.Dispose();
            throw;
        }

        return (turnId, subscription);
    }

    public static async Task<(bool Ok, string Text, string? ErrorMessage)> CollectTurnAsync(
        OpenAiTurnTap.TurnSubscription subscription,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        await foreach (var evt in subscription.Reader.ReadAllAsync(ct))
        {
            switch (evt)
            {
                case OpenAiStreamEvent.Delta d:
                    sb.Append(d.Text);
                    break;
                case OpenAiStreamEvent.Reset:
                    sb.Clear();
                    break;
                case OpenAiStreamEvent.Completed c:
                    var text = sb.Length > 0 ? sb.ToString() : (c.FinalText ?? "");
                    return (true, text, null);
                case OpenAiStreamEvent.Failed f:
                    return (false, "", f.UserMessage);
            }
        }

        return (true, sb.Length > 0 ? sb.ToString() : (subscription.FinalText ?? ""), null);
    }

    private static string NormalizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return "API session";
        var trimmed = title.Trim();
        return trimmed.Length <= Chat.Messages.MaxTitleLength ? trimmed : trimmed[..Chat.Messages.MaxTitleLength];
    }

    private static Guid DeriveSessionThreadId(Guid personId, Guid roomId, string sessionKey)
    {
        var input = $"{personId:N}:{roomId:N}:{sessionKey}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        Span<byte> bytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(bytes);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }
}
