using System.Text;
using Marten;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Meshstead.Circles;
using Meshstead.Providers;
using Meshstead.Rooms;
using Wolverine;

namespace Meshstead.Turns;

/// <summary>
/// One step of a turn: one model call, and its outcome written to the thread stream. The step runs only
/// while the turn is running, its last decided step is the one before, and no call is open; the same check
/// guards every write, under the thread lock, so a repeated or late message changes nothing. A transient
/// provider error is retried by scheduling this same message again: no worker waits out the delay. Writes
/// are explicit, so a failure is recorded and a partial reply never is.
/// </summary>
public static class DecideNextHandler
{
    public static async Task Handle(
        DecideNext cmd,
        IDocumentStore store,
        ICircleSnapshotSource snapshots,
        IConversationReader reader,
        IAgentChatClientFactory providers,
        ITurnNotifier notifier,
        TurnWriter writer,
        TurnSettings settings,
        TimeProvider clock,
        ILogger<DecideNext> logger,
        CancellationToken ct)
    {
        // The step's precondition, on the turn's record. Checked before the model call and again, under
        // the thread lock, by every write.
        bool Live(TurnRecord? r) => r is { Status: TurnStatus.Started, OpenCalls.Count: 0 } && r.Step == cmd.Step - 1;

        LoadedTurn? loaded;
        try
        {
            loaded = await TurnLoader.LoadAsync(store, snapshots, cmd.ThreadId, cmd.TurnId, ct);
        }
        catch (TurnCannotRunException e)
        {
            // The turn can no longer run as it was asked (the speaker left the room, say): end it.
            // Any other failure here (a database fault) propagates to the message's retry policy.
            logger.LogWarning("Turn {TurnId} cannot go on: {Reason}", cmd.TurnId, e.Message);
            await using (var q = store.QuerySession())
            {
                if (await q.LoadAsync<TurnRecord>(cmd.TurnId, ct) is not { } stuck || !Live(stuck)) return;
                if (await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, Live, Append(new TurnFailed(cmd.TurnId, Truncate(e.Message, 500))), CancellationToken.None)
                    && await TurnLoader.NoticeContextAsync(store, stuck, CancellationToken.None) is { } notice)
                {
                    await TurnNotices.NotifyAsync(logger, () => notifier.TurnFailed(notice, TurnNotices.FailureMessage("The agent"),
                        e.Message, everyone: stuck.Mode == TurnMode.Required));
                }
            }
            return;
        }

        if (loaded is null || !Live(loaded.Record))
        {
            logger.LogInformation("Step {Step} of turn {TurnId} has nothing to do; ignoring it.", cmd.Step, cmd.TurnId);
            return;
        }

        var (record, ctx, trigger, agent, circle, names, agentNames) = loaded;
        var mode = record.Mode ?? TurnMode.Required;
        var optional = mode == TurnMode.Optional;

        // From here on the step always ends: decided, retried, or the turn failed.
        string? reply;
        TokenUsage usage;
        List<string> sourceTags;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            timeout.CancelAfter(settings.Timeout);

            var history = PromptHistory.Arrange(
                await reader.ReadAsync(ctx.Thread, ctx.Audience, circle, TurnSettings.HistoryLimit, timeout.Token), trigger, includeLater: optional);
            sourceTags = history.SelectMany(m => m.Tags).Distinct(StringComparer.Ordinal).ToList();
            var prompt = PromptBuilder.Build(ctx, agent, names, history, agentNames, mode, record.NamedPlainly);
            var client = providers.Create(agent);

            UsageDetails? reported;
            if (optional)
            {
                (reply, reported) = await AskOptionalAsync(client, prompt, timeout.Token);
            }
            else
            {
                var text = new StringBuilder();
                reported = null;
                await foreach (var update in client.GetStreamingResponseAsync(prompt, cancellationToken: timeout.Token))
                {
                    foreach (var u in update.Contents.OfType<UsageContent>()) (reported ??= new UsageDetails()).Add(u.Details);
                    if (string.IsNullOrEmpty(update.Text)) continue;
                    text.Append(update.Text);
                    await TurnNotices.NotifyAsync(logger, () => notifier.Delta(ctx, update.Text));
                }

                reply = text.ToString();
                if (reply.Length == 0) throw new InvalidOperationException("The model returned an empty reply.");
            }
            usage = new TokenUsage(agent.Provider, agent.Model, reported?.InputTokenCount, reported?.OutputTokenCount, reported?.CachedInputTokenCount);
        }
        catch (Exception e)
        {
            // Timed out is decided by whose token fired, not by the exception's type: an HTTP stack cancelled
            // mid-call may throw a transport error, which on its own would be retried.
            var timedOut = timeout.IsCancellationRequested && !ct.IsCancellationRequested;
            var reason = Truncate(timedOut
                ? $"timeout: no reply within {settings.Timeout.TotalSeconds:0} seconds"
                : $"{e.GetType().Name}: {ProviderErrors.Describe(e)}", 500);

            // Compress is treated as Fail until the turn can compact its thread.
            if (!timedOut && ErrorDecisions.Decide(e) == ErrorDecision.Retry && cmd.Attempt < settings.RetryDelays.Count)
            {
                logger.LogWarning(e, "Step {Step} of turn {TurnId} failed; trying again: {Reason}", cmd.Step, ctx.Turn, reason);
                var delay = settings.RetryDelays[cmd.Attempt];
                // The retry event renews the lease, so the wait and the next attempt are inside it.
                var retrying = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, Live, async w =>
                {
                    w.Stream.AppendOne(new TurnStepRetried(cmd.TurnId, cmd.Step, cmd.Attempt + 1, reason, clock.GetUtcNow()));
                    await w.Outbox.ScheduleAsync(cmd with { Attempt = cmd.Attempt + 1 }, delay);
                }, CancellationToken.None);
                if (retrying) await TurnNotices.NotifyAsync(logger, () => notifier.StepRetrying(ctx));
                else logger.LogWarning("Turn {TurnId} was closed before its retry could be recorded; leaving it closed.", ctx.Turn);
                return;
            }

            logger.LogWarning(e, "Turn {TurnId} failed: {Reason}", ctx.Turn, reason);
            await FailAsync(reason);
            return;
        }

        // The model has answered. The commit below can lose a lock race to another writer of the thread;
        // that is retried, because the reply cannot be bought twice. It is outside the catch above, so
        // an error here never reaches TurnFailed until the retries are spent.
        var now = clock.GetUtcNow();
        var decided = new TurnStepDecided(cmd.TurnId, cmd.Step, record.TriggerMessageId, ctx.Agent.Value, reply, [], usage, sourceTags, now);
        var posted = reply is null ? null : new MessagePosted(
            Guid.NewGuid(), ctx.Thread.Value, ctx.Room.Value, ctx.Circle.Value,
            AuthorKind.Agent, ctx.Agent.Value, reply,
            Scope.Room(ctx.Room).ToString(), [], [], false,
            now, ctx.Turn.Value, InReplyTo: record.TriggerMessageId);
        var spoke = false;
        bool saved;
        try
        {
            saved = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, Live, w =>
            {
                spoke = false;
                w.Stream.AppendOne(decided);
                if (posted is null)
                {
                    w.Stream.AppendOne(new TurnPassed(ctx.Turn.Value));
                }
                else if (optional && w.Stream.Aggregate?.Engaged.ContainsKey(ctx.Agent.Value) != true)
                {
                    // Sent away while thinking: say nothing. The check and the reply share the stream lock,
                    // so a send-away either lands first (silence) or after the reply is posted.
                    w.Stream.AppendOne(new TurnPassed(ctx.Turn.Value, "sent-away"));
                }
                else
                {
                    w.Stream.AppendMany(posted, new TurnCompleted(ctx.Turn.Value));
                    spoke = true;
                }
                return ValueTask.CompletedTask;
            }, ct);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Turn {TurnId} finished but its reply could not be saved.", ctx.Turn);
            await FailAsync("could not save the reply");
            return;
        }

        if (!saved)
        {
            // Closed under us (another claim or the watchdog saw it past its lease): it has ended; add nothing.
            logger.LogWarning("Turn {TurnId} was closed before its reply could be saved; dropping it.", ctx.Turn);
            return;
        }
        if (!spoke) return;

        await TurnNotices.NotifyAsync(logger, async () =>
        {
            await using var q = store.QuerySession();
            if (await q.LoadAsync<MessageRecord>(posted!.MessageId, CancellationToken.None) is { } message)
                await notifier.MessagePosted(message);
        });
        if (!optional) await TurnNotices.NotifyAsync(logger, () => notifier.TurnCompleted(ctx));

        async Task FailAsync(string reason)
        {
            // Only while the step is still the turn's: a turn already closed as interrupted was failed
            // (and announced) by whoever closed it.
            bool failed;
            try
            {
                failed = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, Live, Append(new TurnFailed(cmd.TurnId, reason)), CancellationToken.None);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Turn {TurnId} failed, and its failure could not be recorded.", ctx.Turn);
                return;
            }
            if (!failed)
            {
                logger.LogWarning("Turn {TurnId} was closed before its failure could be recorded; leaving it closed.", ctx.Turn);
                return;
            }
            await TurnNotices.NotifyAsync(logger, () => notifier.TurnFailed(ctx, TurnNotices.FailureMessage(agent.DisplayName), reason, everyone: !optional));
        }
    }

    private static Func<TurnWrite, ValueTask> Append(object e) => w =>
    {
        w.Stream.AppendOne(e);
        return ValueTask.CompletedTask;
    };

    private static readonly AIFunction SendMessage = AIFunctionFactory.Create(
        (string text) => text, PromptBuilder.SendMessageTool, "Post a message to the group conversation. Call it only when you have something to say.");

    /// <summary>
    /// One non-streamed call offering only <c>send_message</c>. Its text is the reply; no call (plain
    /// text included) is silence. The function is never invoked: Meshstead reads the call itself.
    /// </summary>
    private static async Task<(string? Reply, UsageDetails? Usage)> AskOptionalAsync(IChatClient client, IList<ChatMessage> prompt, CancellationToken ct)
    {
        var response = await client.GetResponseAsync(prompt, new ChatOptions { Tools = [SendMessage], ToolMode = ChatToolMode.Auto }, ct);
        var call = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()
            .FirstOrDefault(c => c.Name == PromptBuilder.SendMessageTool);
        var text = call?.Arguments is { } args && args.TryGetValue("text", out var value) ? value?.ToString() : null;
        return (string.IsNullOrWhiteSpace(text) ? null : text, response.Usage);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
