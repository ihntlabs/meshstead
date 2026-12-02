using JasperFx;
using Marten;
using Meshstead.Addressing;
using Meshstead.Agents;
using Meshstead.Channels;
using Meshstead.Delivery;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Marten;

namespace Meshstead.Web.Channels;

/// <summary>
/// Core sink processing normalized inbound messages and button interactions from any messaging channel.
/// Enforces sender identity binding (via one-time link codes), slash commands, swipe-to-reply routing,
/// transactional thread posting, and approval button decisions.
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
    ILogger<ChannelInboundProcessor> logger) : IChannelInboundSink
{
    public async Task HandleMessageAsync(ChannelInboundMessage msg, CancellationToken ct)
    {
        if (!msg.IsDirectMessage)
            return;

        var channel = channels.Find(msg.ChannelId);
        if (channel is null)
            return;

        var activeConfigs = await secretStore.ListActiveAsync(msg.ChannelId, ct);
        if (activeConfigs.Count == 0)
            return;

        var linkId = ChannelIds.MessageLinkId(msg.ChannelId, msg.ExternalSpaceId, msg.ExternalMessageId);
        var accountId = ChannelIds.AccountId(msg.ChannelId, msg.ExternalUserId);

        await using var readSession = store.QuerySession();
        var batch = readSession.CreateBatchQuery();
        var existingMsg = batch.Load<ChannelMessageLink>(linkId);
        var existingAccountTask = batch.Load<ChannelAccount>(accountId);
        await batch.Execute(ct);

        if (await existingMsg is not null)
            return;

        var account = await existingAccountTask;
        var defaultSecret = PickSecret(activeConfigs, account?.OrgId);

        // 1. Check for link code redemption (/start <code>, /link <code>, or bare code if unlinked).
        if (ChannelLinkCodeFormat.TryExtractCommandCode(msg.Text, out var codeToken)
            || (account is null && ChannelLinkCodeFormat.TryExtractBareCode(msg.Text, out codeToken)))
        {
            await RedeemLinkCodeAsync(msg, channel, activeConfigs, defaultSecret, account, codeToken, ct);
            return;
        }

        // 2. Unlinked senders receive a polite neutral message without leaking org/agent details.
        if (account is null)
        {
            await SendReplyTextAsync(channel, defaultSecret, msg.ExternalSpaceId, "Meshstead",
                "This account is not linked to Meshstead. Open Settings -> Notifications in Meshstead to get a link code, then send /link YOUR-CODE here.",
                msg.ExternalMessageId, ct);
            return;
        }

        var active = activeConfigs.FirstOrDefault(c => c.Config.OrgId == account.OrgId);
        if (active == default)
            return;

        var person = await readSession.LoadAsync<Person>(account.PersonId, ct);
        if (person is null || person.OrgId != account.OrgId)
            return;

        // 3. Handle slash commands from linked users.
        if (msg.Text.StartsWith('/'))
        {
            await HandleCommandAsync(msg, channel, active.Secret, account, person, ct);
            return;
        }

        // 4. Resolve target room + thread (explicit reply target first, else active conversation/agent).
        var target = await ResolveTargetConversationAsync(msg, channel, active.Secret, account, person, ct);
        if (target is null)
            return;

        var (room, threadId, agentId) = target.Value;
        var now = clock.GetUtcNow();

        // 5. Commit inbound link, account conversation window, and MessagePosted + RunTurn/BroadcastMessage atomically.
        var queuedTurns = 0;
        var committed = await CommitThreadPostAsync(async (session, outbox) =>
        {
            // Re-load account for store update.
            var trackedAccount = await session.LoadAsync<ChannelAccount>(account.Id, ct) ?? account;
            trackedAccount.ExternalSpaceId = msg.ExternalSpaceId;
            if (!string.IsNullOrWhiteSpace(msg.ExternalUserDisplay))
                trackedAccount.ExternalDisplay = msg.ExternalUserDisplay;
            trackedAccount.ActiveAgentId = agentId ?? trackedAccount.ActiveAgentId;
            trackedAccount.ActiveRoomId = room.Id;
            trackedAccount.ActiveThreadId = threadId;
            trackedAccount.LastInboundThreadId = threadId;
            trackedAccount.LastInboundAt = now;
            session.Store(trackedAccount);

            var (postedId, cascade, turns) = await ThreadPosting.PostAsync(
                session, room, threadId, person, msg.Text, clock, engagement, ct);
            if (postedId is null)
                return false;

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
            await SendReplyTextAsync(channel, active.Secret, msg.ExternalSpaceId, "Meshstead",
                "That conversation is no longer open. Send /new to start a fresh one.",
                msg.ExternalMessageId, ct);
            return;
        }

        if (queuedTurns > 0)
        {
            try
            {
                await channel.SendTypingAsync(active.Secret, msg.ExternalSpaceId, ct);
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

        var activeConfigs = await secretStore.ListActiveAsync(action.ChannelId, ct);
        if (activeConfigs.Count == 0)
            return;

        var accountId = ChannelIds.AccountId(action.ChannelId, action.ExternalUserId);
        await using var q = store.QuerySession();
        var account = await q.LoadAsync<ChannelAccount>(accountId, ct);
        var defaultSecret = PickSecret(activeConfigs, account?.OrgId);

        if (account is null)
        {
            await channel.AnswerInteractionAsync(defaultSecret, action.InteractionId, "Account not linked.", ct);
            return;
        }

        var active = activeConfigs.FirstOrDefault(c => c.Config.OrgId == account.OrgId);
        if (active == default)
            return;

        if (!ChannelApprovalAction.TryParseCallback(action.ActionData, out var grant, out var token))
        {
            await channel.AnswerInteractionAsync(active.Secret, action.InteractionId, "Unknown action.", ct);
            return;
        }

        var approvalAction = await q.LoadAsync<ChannelApprovalAction>(token, ct);
        var person = await q.LoadAsync<Person>(account.PersonId, ct);
        if (approvalAction is null
            || person is null
            || approvalAction.PersonId != person.Id
            || approvalAction.OrgId != account.OrgId)
        {
            await channel.AnswerInteractionAsync(active.Secret, action.InteractionId, "Approval not found.", ct);
            return;
        }

        var decisionLogger = logger;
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
            decisionLogger,
            ct,
            ApprovalMode.Once);

        var statusCode = (result as IStatusCodeHttpResult)?.StatusCode ?? 500;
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
                StatusCodes.Status204NoContent when grant => "✓ Approved from Telegram.",
                StatusCodes.Status204NoContent => "✕ Denied from Telegram.",
                StatusCodes.Status409Conflict => "Expired or no longer available.",
                _ => "Already decided.",
            };

            await channel.UpdateAsync(
                active.Secret,
                new ChannelMessageUpdate(action.ExternalSpaceId, action.ExternalMessageId, statusText, ClearActions: true),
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
            await SendReplyTextAsync(channel, fallbackSecret, msg.ExternalSpaceId, "Meshstead",
                "That link code is invalid or expired. Generate a fresh code in Settings -> Notifications.",
                msg.ExternalMessageId, ct);
            return;
        }

        var cfg = activeConfigs.FirstOrDefault(c => c.Config.OrgId == linkCode.OrgId);
        var secret = cfg != default ? cfg.Secret : fallbackSecret;

        var person = await session.LoadAsync<Person>(linkCode.PersonId, ct);
        if (person is null || person.OrgId != linkCode.OrgId)
        {
            await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, "Meshstead",
                "That link code is no longer valid.",
                msg.ExternalMessageId, ct);
            return;
        }

        if (existingAccount is not null && existingAccount.PersonId != person.Id)
        {
            await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, "Meshstead",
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

        linkCode.UsedAt = now;
        session.Store(linkCode);
        session.Store(account);

        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (ConcurrencyException)
        {
            await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, "Meshstead",
                "That link code was already used. Generate a new code if needed.",
                msg.ExternalMessageId, ct);
            return;
        }

        await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, "Meshstead",
            $"Linked to Meshstead as {person.DisplayName}. Messages you send here will go to your assistant. Send /help for commands.",
            msg.ExternalMessageId, ct);
    }

    private async Task HandleCommandAsync(
        ChannelInboundMessage msg,
        IMessagingChannel channel,
        string secret,
        ChannelAccount account,
        Person person,
        CancellationToken ct)
    {
        var trimmed = msg.Text.Trim();
        var parts = trimmed.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var command = parts[0].Split('@')[0].ToLowerInvariant();
        var argument = parts.Length > 1 ? parts[1].Trim() : "";

        switch (command)
        {
            case "/help":
            case "/start":
                await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, "Meshstead Commands",
                    "/agents — list available agents\n" +
                    "/use <agent> — switch active agent and start fresh\n" +
                    "/new — start a new conversation thread\n" +
                    "/unlink — disconnect this Telegram account\n\n" +
                    "Tip: swipe/reply to any bot message to continue that exact thread.",
                    msg.ExternalMessageId, ct);
                break;

            case "/agents":
            {
                await using var q = store.QuerySession();
                var agents = await q.Query<AgentDefinition>()
                    .Where(a => a.OrgId == account.OrgId)
                    .OrderBy(a => a.Id)
                    .ToListAsync(ct);

                if (agents.Count == 0)
                {
                    await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, "Agents",
                        "No agents are set up in Meshstead yet.", msg.ExternalMessageId, ct);
                    return;
                }

                var lines = agents.Select(a =>
                {
                    var marker = string.Equals(a.Id, account.ActiveAgentId, StringComparison.Ordinal) ? " (active)" : "";
                    return $"- {a.DisplayName} [{a.Id}]{marker}";
                });
                await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, "Agents",
                    string.Join('\n', lines), msg.ExternalMessageId, ct);
                break;
            }

            case "/use":
            case "/agent":
            {
                if (string.IsNullOrWhiteSpace(argument))
                {
                    await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, "Meshstead",
                        "Usage: /use <agent id or name>", msg.ExternalMessageId, ct);
                    return;
                }

                await using var session = store.LightweightSession();
                var agents = await session.Query<AgentDefinition>()
                    .Where(a => a.OrgId == account.OrgId)
                    .OrderBy(a => a.Id)
                    .ToListAsync(ct);

                var matched = agents.FirstOrDefault(a => string.Equals(a.Id, argument, StringComparison.OrdinalIgnoreCase))
                    ?? agents.FirstOrDefault(a => string.Equals(a.DisplayName, argument, StringComparison.OrdinalIgnoreCase));

                if (matched is null)
                {
                    await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, "Meshstead",
                        $"No agent named '{argument}' was found. Send /agents to see available agents.",
                        msg.ExternalMessageId, ct);
                    return;
                }

                var room = await EnsurePrivateRoomAsync(session, person, matched, ct);
                var tracked = await session.LoadAsync<ChannelAccount>(account.Id, ct) ?? account;
                tracked.ActiveAgentId = matched.Id;
                tracked.ActiveRoomId = room.Id;
                tracked.ActiveThreadId = null;
                session.Store(tracked);
                await session.SaveChangesAsync(ct);

                await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, "Meshstead",
                    $"Switched to {matched.DisplayName}. Send your next message to start a fresh chat.",
                    msg.ExternalMessageId, ct);
                break;
            }

            case "/new":
            {
                await using var session = store.LightweightSession();
                var tracked = await session.LoadAsync<ChannelAccount>(account.Id, ct) ?? account;
                tracked.ActiveThreadId = null;
                session.Store(tracked);
                await session.SaveChangesAsync(ct);

                await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, "Meshstead",
                    "Ready for a new conversation. Send your next message to start it.",
                    msg.ExternalMessageId, ct);
                break;
            }

            case "/unlink":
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

                await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, "Meshstead",
                    "Unlinked from Meshstead.", msg.ExternalMessageId, ct);
                break;
            }

            default:
                await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, "Meshstead",
                    "Unknown command. Send /help to see available commands.", msg.ExternalMessageId, ct);
                break;
        }
    }

    private async Task<(Room Room, Guid ThreadId, string? AgentId)?> ResolveTargetConversationAsync(
        ChannelInboundMessage msg,
        IMessagingChannel channel,
        string secret,
        ChannelAccount account,
        Person person,
        CancellationToken ct)
    {
        await using var session = store.LightweightSession();

        // Swipe-to-reply routes to the linked Meshstead thread (including shared rooms and job threads).
        if (!string.IsNullOrEmpty(msg.ReplyToExternalMessageId))
        {
            var replyLinkId = ChannelIds.MessageLinkId(msg.ChannelId, msg.ExternalSpaceId, msg.ReplyToExternalMessageId);
            var replyLink = await session.LoadAsync<ChannelMessageLink>(replyLinkId, ct);
            if (replyLink is null || replyLink.OrgId != account.OrgId || replyLink.PersonId != person.Id)
            {
                await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, "Meshstead",
                    "That conversation is no longer linked here. Send a new message (without replying) to continue.",
                    msg.ExternalMessageId, ct);
                return null;
            }

            var batch = session.CreateBatchQuery();
            var roomTask = batch.Load<Room>(replyLink.RoomId);
            var threadTask = batch.Load<ConversationThread>(replyLink.ThreadId);
            await batch.Execute(ct);

            var replyRoom = await roomTask;
            var replyThread = await threadTask;
            if (replyRoom is null || replyRoom.OrgId != account.OrgId || replyRoom.Gone || replyRoom.Archived || !replyRoom.People.Contains(person.Id)
                || replyThread is null || replyThread.Closed || replyThread.RoomId != replyRoom.Id)
            {
                await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, "Meshstead",
                    "That conversation is closed or no longer accessible.",
                    msg.ExternalMessageId, ct);
                return null;
            }

            var replyAgent = replyLink.AgentId
                ?? (replyRoom.Agents.Count == 1 ? replyRoom.Agents[0] : account.ActiveAgentId);
            return (replyRoom, replyThread.Id, replyAgent);
        }

        // Otherwise reuse open active thread if still valid.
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
                var activeAgent = account.ActiveAgentId
                    ?? (activeRoom.Agents.Count == 1 ? activeRoom.Agents[0] : null);
                return (activeRoom, activeThread.Id, activeAgent);
            }
        }

        // Start a fresh thread in the private room for the chosen (or first) agent.
        var orgAgents = await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == account.OrgId)
            .OrderBy(a => a.Id)
            .ToListAsync(ct);

        var agent = !string.IsNullOrEmpty(account.ActiveAgentId)
            ? orgAgents.FirstOrDefault(a => a.Id == account.ActiveAgentId) ?? orgAgents.FirstOrDefault()
            : orgAgents.FirstOrDefault();

        if (agent is null)
        {
            await SendReplyTextAsync(channel, secret, msg.ExternalSpaceId, "Meshstead",
                "No agents are set up in Meshstead yet.",
                msg.ExternalMessageId, ct);
            return null;
        }

        var room = await EnsurePrivateRoomAsync(session, person, agent, ct);
        var newThreadId = Guid.NewGuid();
        var title = DeliveryText.PlainPreview(msg.Text, 60);
        if (string.IsNullOrWhiteSpace(title))
            title = channel.DisplayName;

        session.Events.StartStream<ConversationThread>(
            newThreadId,
            new ThreadStarted(newThreadId, room.Id, room.OrgId, title, person.Id));

        await session.SaveChangesAsync(ct);
        return (room, newThreadId, agent.Id);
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
        string title,
        string body,
        string? replyToExternalMessageId,
        CancellationToken ct)
    {
        try
        {
            await channel.SendAsync(
                secret,
                new ChannelOutboundMessage(Guid.NewGuid(), spaceId, title, body, ReplyToExternalMessageId: replyToExternalMessageId),
                ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send channel reply on {ChannelId}.", channel.ChannelId);
        }
    }

    private static string PickSecret(IReadOnlyList<(ChannelConfig Config, string Secret)> activeConfigs, Guid? orgId)
    {
        if (orgId is { } id)
        {
            var match = activeConfigs.FirstOrDefault(c => c.Config.OrgId == id);
            if (match != default) return match.Secret;
        }
        return activeConfigs[0].Secret;
    }
}
