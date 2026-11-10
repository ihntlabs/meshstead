using System.Text;
using Marten;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Porchlight.Agents;
using Porchlight.Circles;
using Porchlight.Providers;
using Porchlight.Rooms;

namespace Porchlight.Turns;

/// <summary>
/// One agent turn. Writes are explicit and in two steps — TurnStarted first, then either the reply
/// with TurnCompleted or TurnFailed — so a failure is recorded and a partial reply never is.
/// </summary>
public static class RunTurnHandler
{
    public static async Task Handle(
        RunTurn cmd,
        IDocumentStore store,
        ICircleSnapshotSource snapshots,
        IConversationReader reader,
        IAgentChatClientFactory providers,
        ITurnNotifier notifier,
        TurnSettings settings,
        TimeProvider clock,
        ILogger<RunTurn> logger,
        CancellationToken ct)
    {
        TurnContext ctx;
        MessageRecord trigger;
        AgentDefinition agent;
        Dictionary<PersonId, string> names;
        Dictionary<string, string> agentNames;
        CircleSnapshot circle;

        await using (var q = store.QuerySession())
        {
            var found0 = await q.LoadAsync<MessageRecord>(cmd.TriggerMessageId, ct);
            var room = found0 is null ? null : await q.LoadAsync<Room>(found0.RoomId, ct);
            if (found0 is null || room is null || found0.ThreadId != cmd.ThreadId || !AgentId.TryParse(cmd.Agent, out var agentId))
            {
                logger.LogWarning("Turn for message {MessageId} skipped: trigger, room or agent missing.", cmd.TriggerMessageId);
                return;
            }

            trigger = found0;
            var found = await q.LoadAsync<AgentDefinition>(cmd.Agent, ct);
            if (found is null || found.CircleId != room.CircleId)
            {
                logger.LogWarning("Turn for message {MessageId} skipped: agent {Agent} not found.", cmd.TriggerMessageId, cmd.Agent);
                return;
            }
            agent = found;

            circle = await snapshots.GetAsync(new CircleId(room.CircleId), ct);
            try
            {
                ctx = TurnContextBuilder.Build(trigger, room, circle, agentId);
            }
            catch (InvalidOperationException e)
            {
                logger.LogWarning("Turn for message {MessageId} skipped: {Reason}", cmd.TriggerMessageId, e.Message);
                return;
            }

            names = (await q.Query<Person>().Where(p => p.CircleId == room.CircleId).ToListAsync(ct))
                .ToDictionary(p => new PersonId(p.Id), p => p.DisplayName);
            agentNames = (await q.Query<AgentDefinition>().Where(a => a.CircleId == room.CircleId).ToListAsync(ct))
                .ToDictionary(a => a.Id, a => a.DisplayName);
        }

        var optional = cmd.Mode == TurnMode.Optional;

        // Idempotency: a re-delivered or retried RunTurn has the same turn id as its first attempt.
        await using (var q = store.QuerySession())
        {
            var turn = ctx.Turn.Value;
            if (await q.Events.QueryRawEventDataOnly<TurnSkipped>().AnyAsync(e => e.TurnId == turn, ct)) return;
            if (await q.Events.QueryRawEventDataOnly<TurnStarted>().AnyAsync(e => e.TurnId == turn, ct))
            {
                var finished = await q.Events.QueryRawEventDataOnly<TurnCompleted>().AnyAsync(e => e.TurnId == turn, ct)
                    || await q.Events.QueryRawEventDataOnly<TurnPassed>().AnyAsync(e => e.TurnId == turn, ct)
                    || await q.Events.QueryRawEventDataOnly<TurnFailed>().AnyAsync(e => e.TurnId == turn, ct);
                if (finished)
                {
                    logger.LogInformation("Turn {TurnId} already finished; ignoring the repeat.", ctx.Turn);
                    return;
                }

                // Started but never finished (the process died mid-turn). Close it; never answer twice.
                logger.LogWarning("Turn {TurnId} was interrupted; marking it failed.", ctx.Turn);
                await AppendAsync(store, ctx.Thread, CancellationToken.None, new TurnFailed(turn, "interrupted"));
                await NotifyAsync(logger, () => notifier.TurnFailed(ctx, FailureMessage(agent), "interrupted", everyone: !optional));
                return;
            }

            // An optional turn only runs while the agent is still listening, and only for the newest
            // message queued for it (the debounce): a burst of messages is answered once.
            if (optional && await q.LoadAsync<ConversationThread>(cmd.ThreadId, ct) is { } thread)
            {
                var reason = !thread.Engaged.ContainsKey(cmd.Agent) ? "not-engaged"
                    : thread.LastQueued.TryGetValue(cmd.Agent, out var newest) && newest != cmd.TriggerMessageId ? "superseded"
                    : null;
                if (reason is not null)
                {
                    await AppendAsync(store, ctx.Thread, CancellationToken.None, new TurnSkipped(turn, cmd.Agent, cmd.TriggerMessageId, reason));
                    return;
                }
            }
        }

        await AppendAsync(store, ctx.Thread, ct, new TurnStarted(ctx.Turn.Value, ctx.Speaker.Value, ctx.Agent.Value, cmd.TriggerMessageId, cmd.Mode));
        // An optional turn shows nothing until the agent decides to speak: no typing bubble that ends in nothing.
        if (!optional) await NotifyAsync(logger, () => notifier.TurnStarted(ctx));

        // From here on the turn always ends: TurnCompleted with the reply, or TurnFailed and no reply.
        var ended = false;
        try
        {
            string? reply;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(settings.Timeout);

                var history = await reader.ReadAsync(ctx.Thread, ctx.Audience, circle, TurnSettings.HistoryLimit, timeout.Token);
                var prompt = PromptBuilder.Build(ctx, agent, names, PromptHistory.Arrange(history, trigger, includeLater: optional), agentNames, cmd.Mode, cmd.NamedPlainly);
                var client = providers.Create(agent);

                if (optional)
                {
                    reply = await AskOptionalAsync(client, prompt, timeout.Token);
                }
                else
                {
                    var text = new StringBuilder();
                    await foreach (var update in client.GetStreamingResponseAsync(prompt, cancellationToken: timeout.Token))
                    {
                        if (string.IsNullOrEmpty(update.Text)) continue;
                        text.Append(update.Text);
                        await NotifyAsync(logger, () => notifier.Delta(ctx, update.Text));
                    }

                    reply = text.ToString();
                    if (reply.Length == 0) throw new InvalidOperationException("The model returned an empty reply.");
                }
            }

            if (reply is null)
            {
                await AppendAsync(store, ctx.Thread, CancellationToken.None, new TurnPassed(ctx.Turn.Value));
                ended = true;
                return;
            }

            var posted = new MessagePosted(
                Guid.NewGuid(), ctx.Thread.Value, ctx.Room.Value, ctx.Circle.Value,
                AuthorKind.Agent, ctx.Agent.Value, reply,
                Scope.Room(ctx.Room).ToString(), [], [], false,
                clock.GetUtcNow(), ctx.Turn.Value, InReplyTo: cmd.TriggerMessageId);
            if (optional)
            {
                // Sent away while thinking: say nothing. The check and the reply share the stream lock,
                // so a send-away either lands first (silence) or after the reply is posted.
                await using var session = store.LightweightSession();
                var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(ctx.Thread.Value, CancellationToken.None);
                if (stream.Aggregate?.Engaged.ContainsKey(cmd.Agent) != true)
                {
                    stream.AppendOne(new TurnPassed(ctx.Turn.Value, "sent-away"));
                    await session.SaveChangesAsync(CancellationToken.None);
                    ended = true;
                    return;
                }
                stream.AppendMany(posted, new TurnCompleted(ctx.Turn.Value));
                await session.SaveChangesAsync(CancellationToken.None);
            }
            else
            {
                await AppendAsync(store, ctx.Thread, CancellationToken.None, posted, new TurnCompleted(ctx.Turn.Value));
            }
            ended = true;

            await NotifyAsync(logger, async () =>
            {
                await using var q = store.QuerySession();
                if (await q.LoadAsync<MessageRecord>(posted.MessageId, CancellationToken.None) is { } record)
                    await notifier.MessagePosted(record);
            });
            if (!optional) await NotifyAsync(logger, () => notifier.TurnCompleted(ctx));
        }
        catch (Exception e) when (!ended)
        {
            var reason = e is OperationCanceledException && !ct.IsCancellationRequested
                ? $"timeout: no reply within {settings.Timeout.TotalSeconds:0} seconds"
                : $"{e.GetType().Name}: {ProviderErrors.Describe(e)}";
            logger.LogWarning(e, "Turn {TurnId} failed: {Reason}", ctx.Turn, reason);
            await AppendAsync(store, ctx.Thread, CancellationToken.None, new TurnFailed(ctx.Turn.Value, Truncate(reason, 500)));
            await NotifyAsync(logger, () => notifier.TurnFailed(ctx, FailureMessage(agent), Truncate(reason, 500), everyone: !optional));
        }
    }

    private static readonly AIFunction SendMessage = AIFunctionFactory.Create(
        (string text) => text, PromptBuilder.SendMessageTool, "Post a message to the group conversation. Call it only when you have something to say.");

    /// <summary>
    /// One non-streamed call offering only <c>send_message</c>. Its text is the reply; no call (plain
    /// text included) is silence. The function is never invoked: Porchlight reads the call itself.
    /// </summary>
    private static async Task<string?> AskOptionalAsync(IChatClient client, IList<ChatMessage> prompt, CancellationToken ct)
    {
        var response = await client.GetResponseAsync(prompt, new ChatOptions { Tools = [SendMessage], ToolMode = ChatToolMode.Auto }, ct);
        var call = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()
            .FirstOrDefault(c => c.Name == PromptBuilder.SendMessageTool);
        var text = call?.Arguments is { } args && args.TryGetValue("text", out var value) ? value?.ToString() : null;
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string FailureMessage(AgentDefinition agent) => $"{agent.DisplayName} couldn't answer just now — try again.";

    /// <summary>Live updates are best-effort: a notification failure never fails or reopens a turn.</summary>
    private static async Task NotifyAsync(ILogger logger, Func<Task> send)
    {
        try { await send(); }
        catch (Exception e) { logger.LogWarning(e, "A live update could not be sent."); }
    }

    private static async Task AppendAsync(IDocumentStore store, ThreadId thread, CancellationToken ct, params object[] events)
    {
        // The thread stream has several writers; the exclusive append serializes them.
        await using var session = store.LightweightSession();
        await session.Events.AppendExclusive(thread.Value, ct, events);
        await session.SaveChangesAsync(ct);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
