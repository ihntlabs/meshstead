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
        AgentDefinition agent;
        Dictionary<PersonId, string> names;
        Dictionary<string, string> agentNames;
        CircleSnapshot circle;

        await using (var q = store.QuerySession())
        {
            var trigger = await q.LoadAsync<MessageRecord>(cmd.TriggerMessageId, ct);
            var room = trigger is null ? null : await q.LoadAsync<Room>(trigger.RoomId, ct);
            if (trigger is null || room is null || trigger.ThreadId != cmd.ThreadId || string.IsNullOrEmpty(room.DefaultAgent))
            {
                logger.LogWarning("Turn for message {MessageId} skipped: trigger or room missing, or no default agent.", cmd.TriggerMessageId);
                return;
            }

            var found = await q.LoadAsync<AgentDefinition>(room.DefaultAgent, ct);
            if (found is null || found.CircleId != room.CircleId)
            {
                logger.LogWarning("Turn for message {MessageId} skipped: agent {Agent} not found.", cmd.TriggerMessageId, room.DefaultAgent);
                return;
            }
            agent = found;

            circle = await snapshots.GetAsync(new CircleId(room.CircleId), ct);
            try
            {
                ctx = TurnContextBuilder.Build(trigger, room, circle);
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

        await AppendAsync(store, ctx.Thread, ct, new TurnStarted(ctx.Turn.Value, ctx.Speaker.Value, ctx.Agent.Value, cmd.TriggerMessageId));
        await notifier.TurnStarted(ctx);

        string reply;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(settings.Timeout);

            var history = await reader.ReadAsync(ctx.Thread, ctx.Audience, circle, TurnSettings.HistoryLimit, timeout.Token);
            var prompt = PromptBuilder.Build(ctx, agent, names, history, agentNames);

            var text = new StringBuilder();
            await foreach (var update in providers.Create(agent).GetStreamingResponseAsync(prompt, cancellationToken: timeout.Token))
            {
                if (string.IsNullOrEmpty(update.Text)) continue;
                text.Append(update.Text);
                await notifier.Delta(ctx, update.Text);
            }

            reply = text.ToString();
            if (reply.Length == 0) throw new InvalidOperationException("The model returned an empty reply.");
        }
        catch (Exception e)
        {
            var reason = e is OperationCanceledException && !ct.IsCancellationRequested ? "timeout" : $"{e.GetType().Name}: {e.Message}";
            logger.LogWarning(e, "Turn {TurnId} failed: {Reason}", ctx.Turn, reason);
            await AppendAsync(store, ctx.Thread, CancellationToken.None, new TurnFailed(ctx.Turn.Value, Truncate(reason, 500)));
            await notifier.TurnFailed(ctx, $"{agent.DisplayName} couldn't answer just now — try again.");
            return;
        }

        var posted = new MessagePosted(
            Guid.NewGuid(), ctx.Thread.Value, ctx.Room.Value, ctx.Circle.Value,
            AuthorKind.Agent, ctx.Agent.Value, reply,
            Scope.Room(ctx.Room).ToString(), [], [], false,
            clock.GetUtcNow(), ctx.Turn.Value);
        await AppendAsync(store, ctx.Thread, CancellationToken.None, posted, new TurnCompleted(ctx.Turn.Value));

        await using (var q = store.QuerySession())
        {
            if (await q.LoadAsync<MessageRecord>(posted.MessageId, CancellationToken.None) is { } record)
                await notifier.MessagePosted(record);
        }
        await notifier.TurnCompleted(ctx);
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
