using System.Security.Cryptography;
using System.Text;
using Marten;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Meshstead.Agents;
using Meshstead.Circles;
using Meshstead.Providers;
using Meshstead.Rooms;

namespace Meshstead.Turns;

/// <summary>
/// Summarises a thread's older history for the audience of the turn that needs it, then hands the step back to
/// <see cref="DecideNext"/> with <c>Compacted</c> set, whether or not anything was summarised. It runs only while the
/// step is still due, under the same guard as <see cref="DecideNext"/>.
/// <para>
/// The input is the same context the turn reads (<see cref="IConversationReader.ReadContextAsync"/> for its audience),
/// so a summary only ever holds what the whole audience may see. The newest part of the thread stays word for word
/// (<see cref="CompactionPlan.Boundary"/>, within <see cref="CompactionSettings.TailShare"/> of the window); the
/// trigger and the turn's own steps are always in it. Tool results are cleared before anything is sent. The summary
/// is stored for that audience (<see cref="ThreadCompacted"/>), with every tag its sources carried and whether a guest
/// was present, so the reader can tell who else may use it. A summary call that fails fails the turn.
/// </para>
/// </summary>
public static class CompactThreadHandler
{
    public static async Task Handle(
        CompactThread cmd,
        IDocumentStore store,
        ICircleSnapshotSource snapshots,
        IConversationReader reader,
        IAgentChatClientFactory providers,
        ITurnNotifier notifier,
        TurnWriter writer,
        TurnSettings settings,
        CompactionSettings compaction,
        ContextWindows windows,
        TimeProvider clock,
        ILogger<CompactThread> logger,
        CancellationToken ct)
    {
        bool Live(TurnRecord? r) => r is { Status: TurnStatus.Started, OpenCalls.Count: 0 } && r.Step == cmd.Step - 1;
        var next = new DecideNext(cmd.ThreadId, cmd.TurnId, cmd.Step, cmd.Attempt, Compacted: true);

        LoadedTurn? loaded;
        try
        {
            loaded = await TurnLoader.LoadAsync(store, snapshots, cmd.ThreadId, cmd.TurnId, ct);
        }
        catch (TurnCannotRunException e)
        {
            // The step that comes next finds the same and ends the turn, with the notice that goes with it.
            logger.LogWarning("Turn {TurnId} cannot be summarized for: {Reason}", cmd.TurnId, e.Message);
            await HandOnAsync();
            return;
        }
        if (loaded is null || !Live(loaded.Record))
        {
            logger.LogInformation("Compaction before step {Step} of turn {TurnId} has nothing to do; ignoring it.", cmd.Step, cmd.TurnId);
            return;
        }

        var (record, ctx, trigger, agent, circle, names, agentNames, _) = loaded;
        var summaryId = SummaryIdFor(cmd.TurnId, cmd.Step);
        await using (var q = store.QuerySession())
        {
            // A repeat of this message: the summary is already written, and the step was already handed on with it.
            if (await q.LoadAsync<ThreadSummaryRecord>(summaryId, ct) is not null) return;
        }

        var window = await windows.WindowAsync(agent, providers, compaction.AssumedWindow, ct);
        var tailBudget = (int)(window * compaction.TailShare);

        // The summary call is sized to the model that makes it: the configured summarizer, else the agent's own model.
        // An agent's own window setting applies only to its own model; any other is looked up as the provider reports it.
        var provider = compaction.Provider ?? agent.Provider;
        var model = compaction.Model ?? agent.Model;
        var ownModel = string.Equals(provider, agent.Provider, StringComparison.OrdinalIgnoreCase) && model == agent.Model;
        var summarizer = new AgentDefinition
        {
            Id = agent.Id,
            CircleId = agent.CircleId,
            DisplayName = agent.DisplayName,
            Provider = provider,
            Model = model,
            ContextWindow = ownModel ? agent.ContextWindow : null,
        };
        var budget = CompactionPolicy.SummarizerBudget(
            await windows.WindowAsync(summarizer, providers, compaction.AssumedWindow, ct), compaction.MaxSummaryTokens, compaction.MaxInputChars);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ThreadCompacted compacted;
        try
        {
            timeout.CancelAfter(settings.Timeout);

            var context = await reader.ReadContextAsync(ctx.Thread, ctx.Audience, circle, timeout.Token);
            var history = PromptHistory.Arrange(context.Messages, trigger, includeLater: (record.Mode ?? TurnMode.Required) == TurnMode.Optional);
            var woven = PromptHistory.Weave(history, [.. context.Steps.Where(s => s.Agent == agent.Id)]);

            if (CompactionPlan.Boundary(CompactionInput.Items(woven), trigger.Version, tailBudget) is not { } upTo)
            {
                logger.LogInformation("Turn {TurnId} has nothing old enough to summarize; going on as it is.", ctx.Turn);
                await HandOnAsync();
                return;
            }

            var input = CompactionInput.Lines(woven, upTo, context.Summary?.Text, Author, agent.DisplayName, budget.InputChars);
            var client = await providers.CreateAsync(summarizer, timeout.Token);
            var response = await client.GetResponseAsync(
                [new ChatMessage(ChatRole.System, SummaryPrompt.For(budget.SummaryTokens)), new ChatMessage(ChatRole.User, input)],
                new ChatOptions { MaxOutputTokens = budget.SummaryTokens }, timeout.Token);
            var text = response.Text.Trim();
            if (text.Length == 0) throw new InvalidOperationException("The model returned an empty summary.");

            compacted = new ThreadCompacted(summaryId, ctx.Thread.Value, ctx.Room.Value, ctx.Circle.Value, cmd.TurnId, agent.Id,
                [.. ctx.Audience.Select(p => p.Value).Order()],
                ctx.Audience.Any(p => !circle.People.TryGetValue(p, out var role) || role == CircleRole.Guest),
                upTo, text, CompactionInput.Tags(woven, upTo, context.Summary?.SourceTags),
                new TokenUsage(summarizer.Provider, summarizer.Model, response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount, response.Usage?.CachedInputTokenCount),
                clock.GetUtcNow());
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // As in DecideNext: a provider's error is already scrubbed of the key; anything else is named by type.
            var timedOut = timeout.IsCancellationRequested && !ct.IsCancellationRequested;
            var reason = Truncate("summary: " + (timedOut
                ? $"no summary within {settings.Timeout.TotalSeconds:0} seconds"
                : e is ProviderException ? e.Message : $"{e.GetType().Name}: {ProviderErrors.Describe(e)}"), 500);
            logger.LogWarning(e, "Turn {TurnId} failed: {Reason}", ctx.Turn, reason);
            await FailAsync(reason);
            return;
        }

        bool saved;
        try
        {
            saved = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, Live, async w =>
            {
                w.Stream.AppendOne(compacted);
                await w.Outbox.PublishAsync(next);
            }, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Turn {TurnId} was summarized but the summary could not be saved.", ctx.Turn);
            await FailAsync("could not save the summary");
            return;
        }
        if (!saved) logger.LogWarning("Turn {TurnId} was closed before its summary could be saved; dropping it.", ctx.Turn);
        else logger.LogInformation("Turn {TurnId} summarized its thread up to version {UpTo}.", ctx.Turn, compacted.UpToVersion);

        string Author(MessageRecord m) => m.AuthorKind == AuthorKind.Person
            ? Guid.TryParse(m.AuthorId, out var id) && names.TryGetValue(new PersonId(id), out var person) ? person : "Someone"
            : agentNames.TryGetValue(m.AuthorId, out var other) ? other : m.AuthorId;

        async Task FailAsync(string reason)
        {
            bool failed;
            try
            {
                failed = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, Live, w =>
                {
                    w.Stream.AppendOne(new TurnFailed(cmd.TurnId, reason));
                    return ValueTask.CompletedTask;
                }, CancellationToken.None);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Turn {TurnId} failed, and its failure could not be recorded.", ctx.Turn);
                return;
            }
            if (!failed) return;
            var optional = record.Mode == TurnMode.Optional;
            await TurnNotices.NotifyAsync(logger, () => notifier.TurnFailed(ctx, TurnNotices.FailureMessage(agent.DisplayName), reason, everyone: !optional));
        }

        async Task HandOnAsync()
        {
            var handed = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, Live, async w => await w.Outbox.PublishAsync(next), CancellationToken.None);
            if (!handed) logger.LogInformation("Turn {TurnId} was closed before step {Step}; nothing to hand on.", cmd.TurnId, cmd.Step);
        }
    }

    /// <summary>
    /// The id of the summary made before a turn's step: one per step, so a repeated <see cref="CompactThread"/> finds the
    /// summary it already wrote instead of writing (and paying for) another.
    /// </summary>
    public static Guid SummaryIdFor(Guid turnId, int step)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"meshstead:summary:{turnId:N}:{step}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80); // version 8 (custom), RFC 9562
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // variant
        return new Guid(bytes);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
