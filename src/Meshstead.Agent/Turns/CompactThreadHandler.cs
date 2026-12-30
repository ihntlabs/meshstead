using System.Security.Cryptography;
using System.Text;
using Marten;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Meshstead.Agents;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Wolverine;

namespace Meshstead.Turns;

/// <summary>
/// Summarises a thread's older history for the audience of the turn that needs it, then hands the step back to
/// <see cref="DecideNext"/> with <c>Compacted</c> set, whether or not anything was summarised. It runs only while the
/// step is still due, under the same guard as <see cref="DecideNext"/>.
/// <para>
/// The input is the same context the turn reads (<see cref="IConversationReader.ReadContextAsync"/> for its audience),
/// so a summary only ever holds what the whole audience may see. The newest part of the thread stays word for word
/// (<see cref="CompactionPlan.Boundary"/>, within <see cref="CompactionSettings.TailShare"/> of the window); the
/// trigger and the turn's own steps are always in it. So is the trigger of every other turn of the thread that has
/// not finished (<see cref="OldestOpenTriggerAsync"/>): a turn parked on an approval, waiting in line, or queued reads
/// the thread after this summary, and the reader drops everything the summary covers, its trigger and steps included.
/// That limit is checked again under the thread lock before the summary is stored. Tool results are cleared before
/// anything is sent. The summary is stored for that audience (<see cref="ThreadCompacted"/>), with every tag its
/// sources carried, so the reader can tell who else may use it.
/// </para>
/// <para>
/// A transient summarizer error is retried as a step's call is (<see cref="TurnStepRetried"/>, then this message again
/// after <see cref="TurnSettings.RetryDelays"/>), from the same retry budget. Any other failure, or an empty summary,
/// depends on the path that asked: after an overflow (<see cref="CompactThread.Overflowed"/>) the call cannot succeed
/// without a summary, so the turn fails; after the size check, the step goes on unsummarised and its own call decides.
/// The summary runs on the turn's entry of the agent's chain (<see cref="TurnRecord.ProviderEntry"/>) when the summarizer defaults to the
/// agent's own model: a failure that moves a chain passes that model over for a while, and with a later entry moves the turn there
/// (<see cref="ProviderMoves"/>), which sizes its prompt and summarizes again if it must. A summarizer the settings name never moves it.
/// A transient database fault (<see cref="DatabaseFaults"/>) is neither: before the summary call it is let go, and Wolverine
/// runs this message again; after it, only the write can meet one, and <see cref="TurnWriter"/> retries the write alone.
/// </para>
/// </summary>
public static class CompactThreadHandler
{
    public static async Task<OutgoingMessages> Handle(
        CompactThread cmd,
        IDocumentStore store,
        IOrgSnapshotSource snapshots,
        IConversationReader reader,
        IAgentChatClientFactory providers,
        ITurnNotifier notifier,
        TurnWriter writer,
        TurnSettings settings,
        CompactionSettings compaction,
        ContextWindows windows,
        IEnumerable<IKnownSecrets> secrets,
        TimeProvider clock,
        ILogger<CompactThread> logger,
        CancellationToken ct,
        ProviderSkips? skips = null,
        IToolOutputArchiver? artifacts = null,
        TurnDrainCoordinator? drain = null,
        ISpendCapEnforcer? spendCaps = null)
    {
        IDisposable? drainLease = null;
        if (drain is not null && !drain.TryEnterStep(out drainLease))
        {
            logger.LogInformation("Deferring compaction before step {Step} of turn {TurnId} because shutdown drain is active.", cmd.Step, cmd.TurnId);
            return [cmd.DelayedFor(TurnDrainCoordinator.DeferDelay)];
        }

        using (drainLease)
        {
            await ExecuteAsync(cmd, store, snapshots, reader, providers, notifier, writer, settings, compaction, windows, secrets, clock, logger, ct, skips, artifacts, spendCaps);
            return [];
        }
    }

    private static async Task ExecuteAsync(
        CompactThread cmd,
        IDocumentStore store,
        IOrgSnapshotSource snapshots,
        IConversationReader reader,
        IAgentChatClientFactory providers,
        ITurnNotifier notifier,
        TurnWriter writer,
        TurnSettings settings,
        CompactionSettings compaction,
        ContextWindows windows,
        IEnumerable<IKnownSecrets> secrets,
        TimeProvider clock,
        ILogger<CompactThread> logger,
        CancellationToken ct,
        ProviderSkips? skips = null,
        IToolOutputArchiver? artifacts = null,
        ISpendCapEnforcer? spendCaps = null)
    {
        skips ??= new ProviderSkips(clock);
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

        var (record, ctx, trigger, primary, org, names, agentNames, _) = loaded;
        // The entry of the agent's chain the turn runs on, clamped to the chain as ProviderChain.Pick does: the step that asked for this summary
        // sized its prompt for it, so the window, the summarizer that defaults to the agent's own model, and the usage are all that entry's.
        var effectiveBase = record.Escalated ? primary.AsEscalated() : primary;
        var entry = record.ProviderEntry < effectiveBase.Chain.Count ? record.ProviderEntry : 0;
        var agent = effectiveBase.On(entry);
        var hasNext = entry + 1 < effectiveBase.Chain.Count;
        var summaryId = SummaryIdFor(cmd.TurnId, cmd.Step);
        await using (var q = store.QuerySession())
        {
            // A repeat of this message: the summary is already written, and the step was already handed on with it.
            if (await q.LoadAsync<ThreadSummaryRecord>(summaryId, ct) is not null) return;
        }

        var window = await windows.WindowAsync(agent, providers, compaction.AssumedWindow, ct);
        var effectiveWindow = CompactionPolicy.EffectiveWindow(window, compaction);
        var tailBudget = (int)(effectiveWindow * compaction.TailShare);

        // The summary call is sized to the model that makes it: the configured summarizer, else the agent's own model.
        // An agent's own window setting applies only to its own model; any other is looked up as the provider reports it.
        // Only the agent's own model is passed over, or moves the turn when it fails; one the settings name is left as it always was.
        var viaAgent = compaction.Provider is null && compaction.Model is null;
        var provider = compaction.Provider ?? agent.Provider;
        var model = compaction.Model ?? agent.Model;
        var ownModel = string.Equals(provider, agent.Provider, StringComparison.OrdinalIgnoreCase) && model == agent.Model;
        var summarizer = new AgentDefinition
        {
            Id = agent.Id,
            OrgId = agent.OrgId,
            DisplayName = agent.DisplayName,
            Provider = provider,
            Model = model,
            ContextWindow = ownModel ? agent.ContextWindow : null,
        };
        var speakerPersonId = ctx.Speaker.Value != Guid.Empty ? ctx.Speaker.Value : (Guid?)null;
        if (spendCaps is not null)
        {
            var capVerdict = await spendCaps.CheckAsync(ctx.Org.Value, speakerPersonId, summarizer.Provider, summarizer.Model, ct);
            if (capVerdict.Blocked)
            {
                if (viaAgent)
                {
                    var chain = effectiveBase.Chain.Select(c => (c.Provider, c.Model)).ToList();
                    var (allowedEntry, _) = await spendCaps.FindFirstAllowedChainEntryAsync(
                        ctx.Org.Value, speakerPersonId, chain, startIndex: entry, isSkipped: (p, m) => skips.Skipped(p, m) is not null, ct: ct);
                    if (allowedEntry is { } freeIdx)
                    {
                        var freeChoice = effectiveBase.Chain[freeIdx];
                        summarizer = new AgentDefinition
                        {
                            Id = agent.Id,
                            OrgId = agent.OrgId,
                            DisplayName = agent.DisplayName,
                            Provider = freeChoice.Provider,
                            Model = freeChoice.Model,
                            ContextWindow = freeIdx == entry ? agent.ContextWindow : null,
                        };
                        capVerdict = SpendCapVerdict.Permit;
                    }
                }
                if (capVerdict.Blocked)
                {
                    if (!cmd.Overflowed)
                    {
                        logger.LogInformation("Turn {TurnId} skipped pre-call compaction due to spend cap ({Scope}); proceeding unsummarized.",
                            ctx.Turn, capVerdict.Scope);
                        await HandOnAsync();
                        return;
                    }
                    logger.LogInformation("Turn {TurnId} failed overflow compaction due to spend cap ({Scope}).", ctx.Turn, capVerdict.Scope);
                    await FailAsync(capVerdict.FailureReason!, capVerdict.UserMessage);
                    return;
                }
            }
        }
        var budget = CompactionPolicy.SummarizerBudget(
            await windows.WindowAsync(summarizer, providers, compaction.AssumedWindow, ct), compaction.MaxSummaryTokens, compaction.MaxInputChars);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ThreadCompacted compacted;
        // Set just before the summary is asked for: until then nothing has been bought, and a database blip is Wolverine's to retry.
        var called = false;
        // Why the agent's own model can't be used, when the provider lookup failed.
        FallbackReason? unusable = null;
        try
        {
            timeout.CancelAfter(settings.Timeout);

            var context = await reader.ReadContextAsync(ctx.Thread, ctx.Audience, org, timeout.Token);
            var history = PromptHistory.Arrange(context.Messages, trigger, includeLater: (record.Mode ?? TurnMode.Required) == TurnMode.Optional);
            var woven = PromptHistory.Weave(history, [.. context.Steps.Where(s => s.Agent == agent.Id)]);

            // The tail keeps this turn's trigger, and every other unfinished turn's, with everything after them.
            long keepFrom = trigger.Version;
            ConversationThread? thread;
            await using (var q = store.QuerySession())
            {
                thread = await q.LoadAsync<ConversationThread>(cmd.ThreadId, timeout.Token);
                if (await OldestOpenTriggerAsync(q, thread, cmd.ThreadId, cmd.TurnId, timeout.Token) is { } open && open < keepFrom)
                    keepFrom = open;
            }

            if (CompactionPlan.Boundary(CompactionInput.Items(woven), keepFrom, tailBudget) is not { } upTo)
            {
                logger.LogInformation("Turn {TurnId} has nothing old enough to summarize; going on as it is.", ctx.Turn);
                await HandOnAsync();
                return;
            }

            HashSet<string>? archivedIds = null;
            List<ArchivedToolOutputRef>? archivedRefs = null;
            if (thread?.OffRecord != true && artifacts is not null)
            {
                var version = CompactionInput.Versions(woven);
                var stepsInWoven = woven.Select(e => e.Step).OfType<TurnStepRecord>().ToList();
                var shown = new Dictionary<TurnStepRecord, TurnStepRecord>(ReferenceEqualityComparer.Instance);
                foreach (var (stored, cut) in stepsInWoven.Zip(StepWithholding.Apply(stepsInWoven)))
                    shown[stored] = cut;

                var toArchive = new List<ArchivedToolOutput>();
                var pendingRefs = new List<(string Tool, string Id, int Length, bool Offloaded)>();
                foreach (var wovenEntry in woven.Where(e => version(e) <= upTo && e.Step is not null))
                {
                    var step = shown[wovenEntry.Step!];
                    foreach (var call in step.Calls)
                    {
                        if (call.Withheld || string.IsNullOrEmpty(call.Content)) continue;
                        if (string.Equals(call.Content, ToolOutputPruner.ClearedOutput, StringComparison.Ordinal)
                            || call.Content.StartsWith(ToolOutputPruner.ArchivedOutputPrefix, StringComparison.Ordinal))
                            continue;
                        if (!Scope.TryParse(call.Scope, out var parsedScope)
                            || !VisibilityPolicy.UsableFor(ctx.Audience, Visibility.Of(parsedScope), org))
                            continue;

                        if (!string.IsNullOrEmpty(call.ContentId))
                        {
                            // Already offloaded to Artifact on tool completion: never re-archive its preview!
                            pendingRefs.Add((call.Tool, call.ContentId, call.ContentLength ?? call.Content.Length, Offloaded: true));
                            continue;
                        }

                        var id = ArchivedToolOutput.IdFor(step.TurnId, call.CallId);
                        toArchive.Add(new ArchivedToolOutput(
                            id,
                            ctx.Org.Value,
                            call.Tool,
                            call.Scope,
                            call.Content,
                            step.TurnId,
                            clock.GetUtcNow(),
                            ctx.Thread.Value));
                        pendingRefs.Add((call.Tool, id, call.Content.Length, Offloaded: false));
                    }
                }

                var liveIds = new HashSet<string>(StringComparer.Ordinal);
                var priorRefs = context.Summary?.ArchivedOutputs;
                var checkIds = pendingRefs
                    .Where(r => r.Offloaded)
                    .Select(r => r.Id)
                    .Concat(priorRefs?.Select(r => r.ArtifactId) ?? [])
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();

                if (checkIds.Length > 0)
                {
                    var existing = await artifacts.ReadBatchForAsync(checkIds, ctx, timeout.Token);
                    foreach (var id in existing.Keys)
                        liveIds.Add(id);
                }

                if (toArchive.Count > 0)
                {
                    try
                    {
                        await artifacts.EnsureArchivedBatchAsync(toArchive, timeout.Token);
                        foreach (var a in toArchive)
                            liveIds.Add(a.Id);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        // Log artifact IDs and exception type only — never tool output text.
                        logger.LogWarning(
                            "Could not archive compacted tool outputs ({ArtifactIds}); proceeding with cleared placeholders ({Error})",
                            string.Join(", ", toArchive.Select(a => a.Id)),
                            e.GetType().Name);
                    }
                }

                if (liveIds.Count > 0)
                {
                    archivedIds = liveIds;
                    var liveCurrentRefs = pendingRefs
                        .Where(r => liveIds.Contains(r.Id))
                        .Select(r => new ArchivedToolOutputRef(r.Tool, r.Id, r.Length))
                        .ToList();
                    var livePriorRefs = priorRefs?.Where(r => liveIds.Contains(r.ArtifactId)).ToList();
                    archivedRefs = MergeArchivedRefs(livePriorRefs, liveCurrentRefs);
                }
            }

            List<ChecklistItem>? activeChecklist = null;
            if (record.ChecklistTouched)
            {
                if (record.Checklist.Count > 0) activeChecklist = [.. record.Checklist];
            }
            else if (thread is not null
                && thread.ActiveChecklists.TryGetValue(agent.Id, out var threadChecklist)
                && threadChecklist.Tasks.Count > 0
                && threadChecklist.UsableFor(ctx.Audience))
            {
                activeChecklist = [.. threadChecklist.Tasks];
            }
            else
            {
                var priorSeed = context.Summary?.ActiveChecklist is { Count: > 0 } priorTasks
                    ? new TurnScratchpadState(null, priorTasks)
                    : null;
                var reconstructed = TurnScratchpad.StateFromSteps(context.Steps.Where(s => s.Agent == agent.Id), priorSeed);
                if (reconstructed.Tasks.Count > 0) activeChecklist = [.. reconstructed.Tasks];
            }

            var input = CompactionInput.Lines(woven, upTo, context.Summary?.Text, Author, agent.DisplayName, budget.InputChars, ctx.Speaker, archivedIds, activeChecklist);
            IChatClient client;
            try
            {
                // The summarizer's input is checked for held secrets as every prompt is (SecretScrubbingChatClient).
                client = SecretScrubbingChatClient.Wrap(await providers.CreateAsync(summarizer, timeout.Token), secrets, logger);
            }
            catch (ProviderException) when (viaAgent)
            {
                unusable = FallbackReason.Unusable;
                throw;
            }
            called = true;
            var summaryOptions = new ChatOptions
            {
                MaxOutputTokens = budget.SummaryTokens,
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [PromptCacheHints.TtlProperty] = PromptCacheHints.ShortTtlWire,
                    [PromptCacheHints.SystemTtlProperty] = PromptCacheHints.ShortTtlWire,
                },
            };
            var response = await client.GetResponseAsync(
                [new ChatMessage(ChatRole.System, SummaryPrompt.For(budget.SummaryTokens)), new ChatMessage(ChatRole.User, input)],
                summaryOptions, timeout.Token);
            var text = response.Text.Trim();
            if (text.Length == 0) throw new InvalidOperationException("The model returned an empty summary.");

            long? cacheCreated = null;
            if (response.Usage?.AdditionalCounts is { } counts && counts.TryGetValue("cache_creation_input_tokens", out var created))
                cacheCreated = created;
            var hasCacheActivity = (response.Usage?.CachedInputTokenCount ?? 0) > 0 || (cacheCreated ?? 0) > 0;

            compacted = new ThreadCompacted(summaryId, ctx.Thread.Value, ctx.Room.Value, ctx.Org.Value, cmd.TurnId, agent.Id,
                [.. ctx.Audience.Select(p => p.Value).Order()],
                upTo, text,
                new TokenUsage(summarizer.Provider, summarizer.Model, response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount, response.Usage?.CachedInputTokenCount,
                    CacheCreationInputTokens: cacheCreated,
                    CacheTtlSeconds: hasCacheActivity ? PromptCacheHints.ShortTtlSeconds : null,
                    CacheTier: hasCacheActivity ? PromptCacheTier.Background : null),
                clock.GetUtcNow(),
                archivedRefs,
                activeChecklist,
                PersonId: ctx.Speaker.Value != Guid.Empty ? ctx.Speaker.Value : null);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && (called || !DatabaseFaults.IsTransient(e)))
        {
            // As in DecideNext, the handler's own cancellation goes on to Wolverine, whatever it surfaced as, and so does a
            // database blip before the summary call.
            // As in DecideNext: a provider's error is already scrubbed of the key; anything else is named by type.
            var timedOut = timeout.IsCancellationRequested && !ct.IsCancellationRequested;
            var reason = Truncate("summary: " + (timedOut
                ? $"no summary within {settings.Timeout.TotalSeconds:0} seconds"
                : e is ProviderException ? e.Message : $"{e.GetType().Name}: {ProviderErrors.Describe(e)}"), 500);

            var decision = timedOut ? ErrorDecision.Fail : ErrorDecisions.Decide(e);
            // The agent's own model moves the chain when it can't be used, or was called and failed the way that moves a chain (a failure
            // while the input was read, or a summary never sent, is not the provider's).
            var why = viaAgent ? unusable ?? (called ? ProviderFallback.ReasonFor(e, timedOut) : null) : null;
            // With a later entry to move to, a transient error that would move is tried again once, as a step's call is (see DecideNextHandler).
            var retries = hasNext && why is not null ? Math.Min(1, settings.RetryDelays.Count) : settings.RetryDelays.Count;
            if (unusable is null && decision == ErrorDecision.Retry && cmd.Attempt < retries)
            {
                logger.LogWarning(e, "Summary before step {Step} of turn {TurnId} failed; trying again: {Reason}", cmd.Step, ctx.Turn, reason);
                await RetryAsync(reason, settings.RetryDelays[cmd.Attempt]);
                return;
            }
            // Passed over for a while; with a later entry the step moves there and summarizes again if it must. Any other failure goes on as
            // it always has.
            if (why is { } moveFor)
            {
                skips.Fail(agent.Provider, agent.Model, moveFor);
                if (hasNext)
                {
                    int? moveTarget = null;
                    if (spendCaps is not null)
                    {
                        var chain = effectiveBase.Chain.Select(c => (c.Provider, c.Model)).ToList();
                        var (allowedNext, capNextVerdict) = await spendCaps.FindFirstAllowedChainEntryAsync(
                            ctx.Org.Value, speakerPersonId, chain, startIndex: entry + 1, isSkipped: (p, m) => skips.Skipped(p, m) is not null, ct: ct);
                        if (allowedNext is null && capNextVerdict.Blocked)
                        {
                            if (!cmd.Overflowed)
                            {
                                logger.LogInformation("Turn {TurnId} skipped compaction failover due to spend cap ({Scope}); proceeding unsummarized.",
                                    ctx.Turn, capNextVerdict.Scope);
                                await HandOnAsync();
                                return;
                            }
                            logger.LogInformation("Turn {TurnId} failed overflow compaction failover due to spend cap ({Scope}).",
                                ctx.Turn, capNextVerdict.Scope);
                            await FailAsync(capNextVerdict.FailureReason!, capNextVerdict.UserMessage);
                            return;
                        }
                        moveTarget = allowedNext;
                    }
                    logger.LogWarning(e, "Summary before step {Step} of turn {TurnId} moves on from {Provider} {Model}: {Reason}", cmd.Step, ctx.Turn,
                        agent.Provider, agent.Model, reason);
                    await MoveAsync(moveFor, moveTarget);
                    return;
                }
            }
            if (!cmd.Overflowed)
            {
                // Asked by the size check: the call may still fit, so it goes on without a summary and decides for itself.
                logger.LogWarning(e, "Turn {TurnId} could not summarize its thread; going on without it: {Reason}", ctx.Turn, reason);
                await HandOnAsync();
                return;
            }
            logger.LogWarning(e, "Turn {TurnId} failed: {Reason}", ctx.Turn, reason);
            await FailAsync(reason);
            return;
        }

        bool saved;
        var kept = true;
        try
        {
            saved = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, Live, async w =>
            {
                // Checked again under the lock: a turn that parked or queued since must still find its trigger.
                kept = await OldestOpenTriggerAsync(w.Outbox.Session!, w.Stream.Aggregate, cmd.ThreadId, cmd.TurnId, ct) is not { } open
                    || compacted.UpToVersion < open;
                if (kept)
                {
                    var latestChecklist = w.Record is { ChecklistTouched: true }
                        ? (w.Record.Checklist.Count > 0 ? w.Record.Checklist.ToList() : null)
                        : (w.Stream.Aggregate?.ActiveChecklists.TryGetValue(agent.Id, out var lockedChecklist) == true
                            && lockedChecklist.Tasks.Count > 0
                            && lockedChecklist.UsableFor(ctx.Audience)
                            ? lockedChecklist.Tasks.ToList()
                            : compacted.ActiveChecklist);
                    w.Stream.AppendOne(compacted with { ActiveChecklist = latestChecklist });
                }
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
        else if (!kept) logger.LogWarning("Turn {TurnId}'s summary would hide another turn's trigger; going on without it.", ctx.Turn);
        else
        {
            logger.LogInformation("Turn {TurnId} summarized its thread up to version {UpTo}.", ctx.Turn, compacted.UpToVersion);
            await TurnNotices.NotifyAsync(logger, () => notifier.PromptCacheChanged(ctx, null));
        }

        // A job's message is named as the job's, from the name it was posted with, never by the job's id.
        string Author(MessageRecord m) => m.AuthorKind switch
        {
            AuthorKind.Person => Guid.TryParse(m.AuthorId, out var id) && names.TryGetValue(new PersonId(id), out var person) ? person : "Someone",
            AuthorKind.Job => PromptBuilder.OneLine(JobPosts.Label(m.Job)),
            AuthorKind.Process => PromptBuilder.OneLine(ProcessPosts.Label(m.Process)),
            AuthorKind.Subagent => PromptBuilder.OneLine(SubagentPosts.Label(m.Subagent)),
            _ => agentNames.TryGetValue(m.AuthorId, out var other) ? other : m.AuthorId,
        };

        async Task FailAsync(string reason, string? failureMessage = null)
        {
            bool failed;
            try
            {
                failed = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, Live, async w =>
                {
                    w.Stream.AppendOne(new TurnFailed(cmd.TurnId, reason));
                    if (SpendCapMessages.IsSpendCapReason(reason) && spendCaps is not null && spendCaps.ShouldPublishSpendAlert(ctx.Org.Value))
                        await w.Outbox.PublishAsync(new CheckOrgSpendAlert(ctx.Org.Value));
                }, CancellationToken.None);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Turn {TurnId} failed, and its failure could not be recorded.", ctx.Turn);
                return;
            }
            if (!failed) return;
            await TurnNotices.NotifyAsync(logger, () => notifier.TurnFailed(ctx, failureMessage ?? TurnNotices.FailureMessage(agent.DisplayName), reason));
        }

        async Task RetryAsync(string reason, TimeSpan delay)
        {
            // The retry event renews the lease, so the wait and the next attempt are inside it.
            bool retrying;
            try
            {
                retrying = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, Live, async w =>
                {
                    w.Stream.AppendOne(new TurnStepRetried(cmd.TurnId, cmd.Step, cmd.Attempt + 1, reason, clock.GetUtcNow()));
                    await w.Outbox.ScheduleAsync(cmd with { Attempt = cmd.Attempt + 1 }, delay);
                }, CancellationToken.None);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Turn {TurnId} could not record the retry of its summary.", ctx.Turn);
                await FailAsync("could not summarize the conversation");
                return;
            }
            if (retrying) await TurnNotices.NotifyAsync(logger, () => notifier.StepRetrying(ctx));
            else logger.LogWarning("Turn {TurnId} was closed before its retry could be recorded; leaving it closed.", ctx.Turn);
        }

        async Task MoveAsync(FallbackReason why, int? targetEntry = null)
        {
            // No summary was saved, so the step comes back uncompacted, sized for the entry it moves to.
            var moved = targetEntry is { } explicitEntry
                ? await ProviderMoves.MoveToAsync(writer, cmd.ThreadId, cmd.TurnId, cmd.Step, compacted: false, explicitEntry, record.ProviderEntry,
                    new ProviderChoice(agent.Provider, agent.Model), why, clock.GetUtcNow(), Live, CancellationToken.None, heldEscalated: record.Escalated)
                : await ProviderMoves.MoveAsync(writer, cmd.ThreadId, cmd.TurnId, cmd.Step, compacted: false, entry, record.ProviderEntry,
                    new ProviderChoice(agent.Provider, agent.Model), why, clock.GetUtcNow(), Live, CancellationToken.None, heldEscalated: record.Escalated);
            if (moved) await TurnNotices.NotifyAsync(logger, () => notifier.StepRetrying(ctx));
            else logger.LogWarning("Turn {TurnId} was closed, or its step had moved, before the move could be recorded; leaving it.", ctx.Turn);
        }

        async Task HandOnAsync()
        {
            var handed = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, Live, async w => await w.Outbox.PublishAsync(next), CancellationToken.None);
            if (!handed) logger.LogInformation("Turn {TurnId} was closed before step {Step}; nothing to hand on.", cmd.TurnId, cmd.Step);
        }
    }

    /// <summary>
    /// The oldest trigger version of any turn of the thread other than <paramref name="self"/> that has not finished:
    /// queued, running, parked on an approval, or waiting in the thread's line. Null when there is none. A summary
    /// must stop before it, or that turn would carry on without its trigger, its steps and its tools' results.
    /// Reads the turns' records and the thread's line, and loads triggers by id only.
    /// </summary>
    internal static async Task<long?> OldestOpenTriggerAsync(IQuerySession q, ConversationThread? thread, Guid threadId, Guid self, CancellationToken ct)
    {
        var open = await q.Query<TurnRecord>()
            .Where(r => r.ThreadId == threadId && r.Id != self
                && (r.Status == TurnStatus.Queued || r.Status == TurnStatus.Started || r.Status == TurnStatus.AwaitingApproval))
            .ToListAsync(ct);
        var triggers = open.Select(r => r.TriggerMessageId)
            .Concat(thread?.Waiting.Where(w => w.TurnId != self).Select(w => w.TriggerMessageId) ?? [])
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray();
        if (triggers.Length == 0) return null;
        var messages = await q.LoadManyAsync<MessageRecord>(ct, triggers);
        return messages.Where(m => m.ThreadId == threadId).Select(m => (long?)m.Version).Min();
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

    private static List<ArchivedToolOutputRef>? MergeArchivedRefs(
        IReadOnlyList<ArchivedToolOutputRef>? prior,
        IReadOnlyList<ArchivedToolOutputRef> current)
    {
        var merged = new List<ArchivedToolOutputRef>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // Walk newest-first so deduplication keeps the most recent occurrence, then reverse back to chronological order.
        for (var i = current.Count - 1; i >= 0; i--)
        {
            if (seen.Add(current[i].ArtifactId))
                merged.Add(current[i]);
        }
        if (prior is not null)
        {
            for (var i = prior.Count - 1; i >= 0 && merged.Count < 20; i--)
            {
                if (seen.Add(prior[i].ArtifactId))
                    merged.Add(prior[i]);
            }
        }
        if (merged.Count == 0) return null;
        merged.Reverse();
        return merged.Count > 20 ? merged[^20..] : merged;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
