using System.Text;
using Marten;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Porchlight.Agents;
using Porchlight.Circles;
using Porchlight.Providers;
using Porchlight.Rooms;
using Wolverine;

namespace Porchlight.Turns;

/// <summary>
/// One agent turn. Writes are explicit and in two steps — TurnStarted first, then either the reply
/// with TurnCompleted or TurnFailed — so a failure is recorded and a partial reply never is. The
/// second step lands only while the turn is still Started: a turn closed under its runner stays closed.
/// </summary>
public static class RunTurnHandler
{
    public static async Task<OutgoingMessages> Handle(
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
                return [];
            }

            trigger = found0;
            var found = await q.LoadAsync<AgentDefinition>(cmd.Agent, ct);
            if (found is null || found.CircleId != room.CircleId)
            {
                logger.LogWarning("Turn for message {MessageId} skipped: agent {Agent} not found.", cmd.TriggerMessageId, cmd.Agent);
                return [];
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
                return [];
            }

            names = (await q.Query<Person>().Where(p => p.CircleId == room.CircleId).ToListAsync(ct))
                .ToDictionary(p => new PersonId(p.Id), p => p.DisplayName);
            agentNames = (await q.Query<AgentDefinition>().Where(a => a.CircleId == room.CircleId).ToListAsync(ct))
                .ToDictionary(a => a.Id, a => a.DisplayName);
        }

        var optional = cmd.Mode == TurnMode.Optional;

        var claim = await ClaimAsync(store, cmd, ctx, TurnSettings.Lease(settings.Timeout), clock, logger, ct);
        foreach (var closed in claim.Interrupted)
        {
            var who = agentNames.TryGetValue(closed.Agent ?? "", out var name) ? name : "The agent";
            // An optional turn's failure reaches admins only; so does one whose mode is unknown.
            await NotifyAsync(logger, () => notifier.TurnFailed(ctx with { Turn = new TurnId(closed.TurnId) },
                FailureMessage(who), "interrupted", everyone: closed.Mode == TurnMode.Required));
        }
        switch (claim.Outcome)
        {
            case ClaimOutcome.RetryAfter:
                // Nothing written: the same message comes back later and claims again.
                return [cmd.DelayedFor(claim.Delay)];
            case ClaimOutcome.Done:
                return [];
        }

        // An optional turn shows nothing until the agent decides to speak: no typing bubble that ends in nothing.
        if (!optional) await NotifyAsync(logger, () => notifier.TurnStarted(ctx));

        // From here on the turn always ends: TurnCompleted with the reply, or TurnFailed and no reply.
        string? reply;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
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
        catch (Exception e)
        {
            var reason = e is OperationCanceledException && !ct.IsCancellationRequested
                ? $"timeout: no reply within {settings.Timeout.TotalSeconds:0} seconds"
                : $"{e.GetType().Name}: {ProviderErrors.Describe(e)}";
            logger.LogWarning(e, "Turn {TurnId} failed: {Reason}", ctx.Turn, reason);
            await FailAsync(Truncate(reason, 500));
            return [];
        }

        // The model has answered. The commit below can lose a lock race to another writer of the thread;
        // that is retried, because the reply cannot be bought twice. It is outside the catch above, so
        // an error here never reaches TurnFailed until the retries are spent.
        var posted = reply is null ? null : new MessagePosted(
            Guid.NewGuid(), ctx.Thread.Value, ctx.Room.Value, ctx.Circle.Value,
            AuthorKind.Agent, ctx.Agent.Value, reply,
            Scope.Room(ctx.Room).ToString(), [], [], false,
            clock.GetUtcNow(), ctx.Turn.Value, InReplyTo: cmd.TriggerMessageId);
        var spoke = false;
        var closedUnderUs = false;
        try
        {
            await CommitRetry.RunAsync(async () =>
            {
                // Each attempt re-reads the stream and the turn's record in a fresh session under the
                // thread lock, so neither check is ever stale.
                spoke = closedUnderUs = false;
                await using var session = store.LightweightSession();
                var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(ctx.Thread.Value, CancellationToken.None);
                if (!await StillStartedAsync(session, ctx.Turn))
                {
                    // Closed under us (another claim saw it past its lease): it has ended; add nothing.
                    closedUnderUs = true;
                    return;
                }

                if (posted is null)
                {
                    stream.AppendOne(new TurnPassed(ctx.Turn.Value));
                }
                else if (optional && stream.Aggregate?.Engaged.ContainsKey(cmd.Agent) != true)
                {
                    // Sent away while thinking: say nothing. The check and the reply share the stream lock,
                    // so a send-away either lands first (silence) or after the reply is posted.
                    stream.AppendOne(new TurnPassed(ctx.Turn.Value, "sent-away"));
                }
                else
                {
                    stream.AppendMany(posted, new TurnCompleted(ctx.Turn.Value));
                    spoke = true;
                }
                await session.SaveChangesAsync(CancellationToken.None);
            }, settings.CommitDelays, clock, ct);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Turn {TurnId} finished but its reply could not be saved.", ctx.Turn);
            await FailAsync("could not save the reply");
            return [];
        }

        if (closedUnderUs)
        {
            logger.LogWarning("Turn {TurnId} was closed before its reply could be saved; dropping it.", ctx.Turn);
            return [];
        }
        if (!spoke) return [];

        await NotifyAsync(logger, async () =>
        {
            await using var q = store.QuerySession();
            if (await q.LoadAsync<MessageRecord>(posted!.MessageId, CancellationToken.None) is { } record)
                await notifier.MessagePosted(record);
        });
        if (!optional) await NotifyAsync(logger, () => notifier.TurnCompleted(ctx));

        return [];

        async Task FailAsync(string reason)
        {
            // Under the thread lock, and only while the turn is still open: a turn already closed as
            // interrupted was failed (and announced) by whoever closed it.
            await using (var session = store.LightweightSession())
            {
                var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(ctx.Thread.Value, CancellationToken.None);
                if (!await StillStartedAsync(session, ctx.Turn))
                {
                    logger.LogWarning("Turn {TurnId} was closed before its failure could be recorded; leaving it closed.", ctx.Turn);
                    return;
                }
                stream.AppendOne(new TurnFailed(ctx.Turn.Value, reason));
                await session.SaveChangesAsync(CancellationToken.None);
            }
            await NotifyAsync(logger, () => notifier.TurnFailed(ctx, FailureMessage(agent.DisplayName), reason, everyone: !optional));
        }
    }

    /// <summary>
    /// Whether the turn is still open. Call it holding the thread lock: the record is projected inline
    /// with the thread's events, so under the lock it is current.
    /// </summary>
    private static async Task<bool> StillStartedAsync(IDocumentSession session, TurnId turn) =>
        (await session.LoadAsync<TurnRecord>(turn.Value, CancellationToken.None))?.Status == TurnStatus.Started;

    private enum ClaimOutcome { Claimed, Done, RetryAfter }

    /// <summary>A turn closed as interrupted during a claim. Agent and mode are null when no record says.</summary>
    private sealed record InterruptedTurn(Guid TurnId, string? Agent, TurnMode? Mode);

    private sealed record Claim(ClaimOutcome Outcome, TimeSpan Delay, IReadOnlyList<InterruptedTurn> Interrupted);

    /// <summary>How soon to look again when another turn holds the thread: it may end any moment.</summary>
    private static readonly TimeSpan BusyRetry = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Claims the thread for this turn, or decides it must not run (yet). Everything is read and
    /// written under the thread stream's exclusive lock, which every writer of a thread takes, so no
    /// two claims for one thread interleave — on this node or any other. The turn's own record
    /// (projected inline, so current under the lock) makes the repeat check O(1) and scoped to the
    /// turn. Each outcome commits once; a turn that only waits writes nothing.
    /// </summary>
    private static async Task<Claim> ClaimAsync(IDocumentStore store, RunTurn cmd, TurnContext ctx, TimeSpan lease,
        TimeProvider clock, ILogger logger, CancellationToken ct)
    {
        var turn = ctx.Turn.Value;
        await using var session = store.LightweightSession();
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(ctx.Thread.Value, ct);
        var thread = stream.Aggregate;
        var now = clock.GetUtcNow();
        // No start time means the turn started before turns had a lease: it is long gone.
        bool Expired(DateTimeOffset? startedAt) => startedAt is null || now - startedAt.Value >= lease;

        var record = await session.LoadAsync<TurnRecord>(turn, ct);
        // A turn started before TurnRecord existed has no record, but the thread still names it active.
        var status = record?.Status ?? (thread?.ActiveTurn == turn ? TurnStatus.Started : null);
        if (status is TurnStatus.Completed or TurnStatus.Failed or TurnStatus.Passed or TurnStatus.Skipped)
        {
            logger.LogInformation("Turn {TurnId} already finished; ignoring the repeat.", ctx.Turn);
            return new Claim(ClaimOutcome.Done, TimeSpan.Zero, []);
        }
        if (status == TurnStatus.Started)
        {
            if (!Expired(record?.StartedAt))
            {
                // Started and maybe still running elsewhere: never close a turn under its runner.
                var wait = record!.StartedAt!.Value + lease - now;
                logger.LogInformation("Turn {TurnId} is already running; looking again in {Wait}.", ctx.Turn, wait);
                return new Claim(ClaimOutcome.RetryAfter, wait, []);
            }

            // Started, never finished, and past its lease: the runner died. Close it; never answer twice.
            logger.LogWarning("Turn {TurnId} was interrupted; marking it failed.", ctx.Turn);
            stream.AppendOne(new TurnFailed(turn, "interrupted"));
            await session.SaveChangesAsync(ct);
            return new Claim(ClaimOutcome.Done, TimeSpan.Zero, [new InterruptedTurn(turn, cmd.Agent, record?.Mode ?? cmd.Mode)]);
        }

        var interrupted = new List<InterruptedTurn>();
        if (thread?.ActiveTurn is { } active && active != turn)
        {
            var other = await session.LoadAsync<TurnRecord>(active, ct);
            if (!Expired(other?.StartedAt))
            {
                logger.LogInformation("Turn {TurnId} waits: turn {Active} holds the thread.", ctx.Turn, active);
                return new Claim(ClaimOutcome.RetryAfter, BusyRetry, []);
            }

            // The thread is held by a turn past its lease. Free it, and carry on in this same commit.
            logger.LogWarning("Turn {Active} held the thread past its lease; marking it interrupted.", active);
            stream.AppendOne(new TurnFailed(active, "interrupted"));
            interrupted.Add(new InterruptedTurn(active, other?.Agent, other?.Mode));
        }

        // An optional turn only runs while the agent is still listening, and only for the newest
        // message queued for it (the debounce): a burst of messages is answered once.
        if (cmd.Mode == TurnMode.Optional && thread is not null)
        {
            var reason = !thread.Engaged.ContainsKey(cmd.Agent) ? "not-engaged"
                : thread.LastQueued.TryGetValue(cmd.Agent, out var newest) && newest != cmd.TriggerMessageId ? "superseded"
                : null;
            if (reason is not null)
            {
                stream.AppendOne(new TurnSkipped(turn, cmd.Agent, cmd.TriggerMessageId, reason));
                await session.SaveChangesAsync(ct);
                return new Claim(ClaimOutcome.Done, TimeSpan.Zero, interrupted);
            }
        }

        stream.AppendOne(new TurnStarted(turn, ctx.Speaker.Value, ctx.Agent.Value, cmd.TriggerMessageId, cmd.Mode, now));
        await session.SaveChangesAsync(ct);
        return new Claim(ClaimOutcome.Claimed, TimeSpan.Zero, interrupted);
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

    private static string FailureMessage(string agentName) => $"{agentName} couldn't answer just now — try again.";

    /// <summary>Live updates are best-effort: a notification failure never fails or reopens a turn.</summary>
    private static async Task NotifyAsync(ILogger logger, Func<Task> send)
    {
        try { await send(); }
        catch (Exception e) { logger.LogWarning(e, "A live update could not be sent."); }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
