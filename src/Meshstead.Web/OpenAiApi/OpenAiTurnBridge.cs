using System.Security.Cryptography;
using System.Text;
using Marten;
using Meshstead.Addressing;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Meshstead.Web.Chat;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.OpenAiApi;

public sealed record OpenAiTurnTarget(
    AgentDefinition Agent,
    Room? ExistingRoom,
    Guid ThreadId,
    bool IsNewThread);

public sealed record ValidatedPrompt(string Text);

/// <summary>
/// Shared bridge for OpenAI-compatible endpoints: performs read-only target resolution in A-Frame
/// <c>LoadAsync</c>, then commits room creation, thread start/post, and <see cref="IMartenOutbox"/>
/// cascade in a single atomic Marten transaction.
/// </summary>
public static class OpenAiTurnBridge
{
    private const string ResponseIdPrefix = "resp_";

    public static async Task<(IResult, OpenAiTurnTarget?)> LoadTargetAsync(
        IQuerySession session,
        Person caller,
        string? model,
        string? defaultAgentId,
        string? sessionKey,
        string? previousResponseId,
        ISpendCapEnforcer spendCaps,
        CancellationToken ct)
    {
        var agent = await ResolveAgentAsync(session, caller, model, defaultAgentId, ct);
        if (agent is null)
            return (OpenAiInputFormat.Error(StatusCodes.Status404NotFound, $"Model '{model}' not found.", code: "model_not_found"), null);

        var privateRoomId = Room.PrivateRoomId(new PersonId(caller.Id), new AgentId(agent.Id));
        var existingRoom = await session.LoadAsync<Room>(privateRoomId, ct);

        if (!string.IsNullOrWhiteSpace(previousResponseId))
        {
            if (!TryParseResponseTurnId(previousResponseId, out var prevTurnId))
                return (OpenAiInputFormat.Error(StatusCodes.Status404NotFound, $"Previous response '{previousResponseId}' not found."), null);

            var prevTurn = await session.LoadAsync<TurnRecord>(prevTurnId, ct);
            if (prevTurn is null || existingRoom is null)
                return (OpenAiInputFormat.Error(StatusCodes.Status404NotFound, $"Previous response '{previousResponseId}' not found."), null);

            var thread = await session.LoadAsync<ConversationThread>(prevTurn.ThreadId, ct);
            if (thread is null || thread.Closed || thread.RoomId != existingRoom.Id)
                return (OpenAiInputFormat.Error(StatusCodes.Status404NotFound, $"Previous response '{previousResponseId}' not found."), null);

            var capError = await CheckNativeSpendCapAsync(spendCaps, caller, agent, ct);
            if (capError is not null)
                return (capError, null);

            return (WolverineContinue.Result(), new OpenAiTurnTarget(agent, existingRoom, prevTurn.ThreadId, IsNewThread: false));
        }

        var targetCapError = await CheckNativeSpendCapAsync(spendCaps, caller, agent, ct);
        if (targetCapError is not null)
            return (targetCapError, null);

        if (!string.IsNullOrWhiteSpace(sessionKey))
        {
            var derivedId = DeriveSessionThreadId(caller.Id, privateRoomId, sessionKey.Trim());
            var thread = await session.LoadAsync<ConversationThread>(derivedId, ct);
            if (thread is { Closed: false })
                return (WolverineContinue.Result(), new OpenAiTurnTarget(agent, existingRoom, derivedId, IsNewThread: false));

            var threadId = thread is null ? derivedId : Guid.NewGuid();
            return (WolverineContinue.Result(), new OpenAiTurnTarget(agent, existingRoom, threadId, IsNewThread: true));
        }

        return (WolverineContinue.Result(), new OpenAiTurnTarget(agent, existingRoom, Guid.NewGuid(), IsNewThread: true));
    }

    private static async Task<IResult?> CheckNativeSpendCapAsync(
        ISpendCapEnforcer spendCaps,
        Person caller,
        AgentDefinition agent,
        CancellationToken ct)
    {
        if (agent.Runtime != AgentRuntimeKind.Native)
            return null;

        var chain = agent.Chain.Select(c => (c.Provider, c.Model)).ToList();
        var (allowedEntry, primaryVerdict) = await spendCaps.FindFirstAllowedChainEntryAsync(
            caller.OrgId, caller.Id, chain, ct: ct);
        if (allowedEntry is null && primaryVerdict.Blocked)
        {
            return OpenAiInputFormat.Error(
                StatusCodes.Status429TooManyRequests,
                primaryVerdict.ApiMessage!,
                "insufficient_quota",
                "spend_cap_exceeded");
        }

        return null;
    }

    public static (IResult, ValidatedPrompt?) ValidatePrompt(string? prompt, string emptyMessage)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return (OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, emptyMessage), null);

        if (prompt.Length > Chat.Messages.MaxLength)
            return (OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, Chat.PostMessageEndpoint.TextTitle), null);

        return (WolverineContinue.Result(), new ValidatedPrompt(prompt));
    }

    public static async Task<(Guid TurnId, OpenAiTurnTap.TurnSubscription? Subscription)> DispatchTurnAsync(
        IDocumentStore store,
        IServiceScopeFactory scopes,
        OpenAiTurnTap tap,
        OpenAiTurnTarget target,
        Person caller,
        string promptText,
        IOrgSnapshotSource snapshots,
        TimeProvider clock,
        EngagementSettings engagement,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IMartenOutbox>();
        await using var session = store.LightweightSession();
        outbox.Enroll(session);

        var room = target.ExistingRoom;
        if (room is null)
        {
            room = new Room
            {
                Id = Room.PrivateRoomId(new PersonId(caller.Id), new AgentId(target.Agent.Id)),
                OrgId = caller.OrgId,
                Kind = RoomKind.Private,
                Name = target.Agent.DisplayName,
                People = [caller.Id],
                Agents = [target.Agent.Id],
            };
            session.Store(room);
        }

        OpenAiTurnTap.TurnSubscription? subscription = null;
        try
        {
            Guid turnId;
            if (target.IsNewThread)
            {
                var now = clock.GetUtcNow();
                var names = await AuthorNames.LoadAsync(session, room.OrgId, ct);
                var started = new ThreadStarted(target.ThreadId, room.Id, room.OrgId, "API session", caller.Id);
                var events = new List<object> { started };
                var (messageId, cascade, queuedTurns) = ThreadPosting.AppendPost(
                    events, thread: null, target.ThreadId, room, caller, promptText, names, now, engagement);

                if (queuedTurns == 0)
                    return (Guid.Empty, null);

                turnId = TurnIds.ForTrigger(messageId, target.Agent.Id).Value;
                subscription = tap.Subscribe(turnId);

                session.Events.StartStream<ConversationThread>(target.ThreadId, events.ToArray());
                foreach (var msg in cascade)
                    await outbox.PublishAsync(msg);
            }
            else
            {
                var postResult = await ThreadPosting.PostWithAttachmentsAsync(
                    session, room, target.ThreadId, caller, promptText,
                    attachmentIds: null, snapshots, clock, engagement, ct);

                if (postResult.Status != ThreadPostStatus.Posted || postResult.MessageId is null || postResult.QueuedTurns == 0)
                    return (Guid.Empty, null);

                turnId = TurnIds.ForTrigger(postResult.MessageId.Value, target.Agent.Id).Value;
                subscription = tap.Subscribe(turnId);

                foreach (var msg in postResult.Cascade)
                    await outbox.PublishAsync(msg);
            }

            await session.SaveChangesAsync(ct);
            return (turnId, subscription);
        }
        catch
        {
            subscription?.Dispose();
            throw;
        }
    }

    public static async Task<(bool Ok, string Text, string? ErrorMessage, string? ErrorDetail)> CollectTurnAsync(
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
                    var text = !string.IsNullOrEmpty(c.FinalText) ? c.FinalText : sb.ToString();
                    return (true, text, null, null);
                case OpenAiStreamEvent.Failed f:
                    return (false, "", f.UserMessage, f.Detail);
            }
        }

        var fallback = !string.IsNullOrEmpty(subscription.FinalText) ? subscription.FinalText : sb.ToString();
        return (true, fallback, null, null);
    }

    private static async Task<AgentDefinition?> ResolveAgentAsync(
        IQuerySession session,
        Person caller,
        string? model,
        string? defaultAgentId,
        CancellationToken ct)
    {
        var callerGroupIds = caller.Role == OrgRole.Admin
            ? (IReadOnlySet<Guid>)new HashSet<Guid>()
            : await Meshstead.Web.Admin.RoomRules.CallerGroupIdsAsync(session, caller.OrgId, caller.Id, ct);

        var candidate = !string.IsNullOrWhiteSpace(model) ? model.Trim() : defaultAgentId;
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            if (!AgentId.TryParse(candidate, out var aid))
                return null;

            var agent = await session.LoadAsync<AgentDefinition>(aid.Value, ct);
            return agent is not null
                && agent.OrgId == caller.OrgId
                && agent.ArchivedAt is null
                && agent.Runtime != AgentRuntimeKind.ExternalAcp
                && (agent.OwnerPersonId is null || agent.OwnerPersonId == caller.Id)
                && GroupAccess.CanAccessAgent(agent, caller.Id, caller.Role, callerGroupIds)
                ? agent
                : null;
        }

        var candidates = await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId
                && a.ArchivedAt == null
                && a.Runtime != AgentRuntimeKind.ExternalAcp
                && (a.OwnerPersonId == null || a.OwnerPersonId == caller.Id))
            .OrderBy(a => a.Id)
            .ToListAsync(ct);

        return candidates.FirstOrDefault(a => GroupAccess.CanAccessAgent(a, caller.Id, caller.Role, callerGroupIds));
    }

    private static bool TryParseResponseTurnId(string raw, out Guid turnId)
    {
        turnId = Guid.Empty;
        var trimmed = raw.Trim();
        if (!trimmed.StartsWith(ResponseIdPrefix, StringComparison.Ordinal))
            return false;

        return Guid.TryParseExact(trimmed[ResponseIdPrefix.Length..], "N", out turnId);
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
