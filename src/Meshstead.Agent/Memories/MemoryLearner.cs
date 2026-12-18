using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Decisions;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Turns;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshstead.Memories;

/// <summary>
/// Extracts lasting facts from one quiet batch of a chat and commits them under the thread stream lock so concurrent
/// deletes or forgets cannot race with what was learned.
/// </summary>
public sealed class MemoryLearner(
    IDocumentStore store,
    IServiceScopeFactory scopes,
    IAgentChatClientFactory providers,
    ContextWindows windows,
    CompactionSettings compaction,
    IEmbedder embedder,
    TurnSettings settings,
    IEnumerable<IKnownSecrets> secrets,
    TimeProvider clock,
    ProviderSkips skips,
    ILogger<MemoryLearner> logger,
    IDecisionClassifier? decisionClassifier = null)
{
    public const int MaxBatch = 200;
    public const int MaxShownMemories = 60;
    public const int MaxFactChars = 300;

    private sealed record CandidateFact(string Text, string RawText, List<Guid> Sources, Guid? About, Guid? Replaces, DateTimeOffset MaxSourceAt);

    public async Task<bool> RunAsync(MemoryLearning claim, MemoryLearnCase found, long snapshotVersion, CancellationToken ct)
    {
        // The first entry of the agent's chain not being passed over: its model sizes the prompt, makes the call and is the one the usage names.
        // A failed run keeps its cursor and runs again later, so it never moves inside its run; the next run picks the backup.
        var agent = found.Agent.On(ProviderChain.Pick(found.Agent, 0, skips).Entry);
        var hasMore = false;
        IReadOnlyList<MessageRecord> batch;
        IReadOnlyList<string> heldBefore;
        Dictionary<Guid, string> peopleNames;
        IReadOnlyList<LearnedMemory> shown;
        int modelWindow;
        try
        {
            heldBefore = await HeldAsync(ct);

            await using var scope = scopes.CreateAsyncScope();
            var reader = scope.ServiceProvider.GetRequiredService<IConversationReader>();
            var learned = scope.ServiceProvider.GetRequiredService<LearnedStore>();
            batch = await reader.ReadSinceAsync(new ThreadId(claim.ThreadId), found.RoomPeopleNow, found.Org, claim.UpToVersion, MaxBatch + 1, ct,
                upToVersion: snapshotVersion);
            await using var q = store.QuerySession();
            peopleNames = (await q.Query<Person>().Where(p => p.OrgId == found.Room.OrgId).ToListAsync(ct))
                .ToDictionary(p => p.Id, p => p.DisplayName);
            shown = await learned.ForThreadAsync(q, claim.ThreadId, found.Agent.Id, MaxShownMemories, ct);
            modelWindow = await windows.WindowAsync(agent, providers, compaction.AssumedWindow, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning("Memory learning read failed for thread {ThreadId} by {Agent}: {Error}", claim.ThreadId, claim.Agent, e.GetType().Name);
            await FinishFailedAsync(claim.Id, claim.Attempt, MemoryLearning.Failed);
            return false;
        }

        if (batch.Count == 0)
            return await AdvanceEmptyBatchAsync(claim, found, claim.UpToVersion, hasMore: false, ct);

        var fixedChars = LearningPrompt.Build(found.Agent.DisplayName, [], "").Sum(m => m.Text.Length)
            + LearningPrompt.ToolSchema.Length + LearningPrompt.ToolDescription.Length;
        var totalAvailable = Math.Max(0L, modelWindow * 3L - fixedChars);
        var memoryBudget = Math.Min(totalAvailable / 3, 12_000L);
        var fittedShown = new List<LearnedMemory>(shown.Count);
        long shownChars = 0;
        foreach (var m in shown.Take(MaxShownMemories))
        {
            var entry = PromptBuilder.Neutralised($"{m.Id}  {PromptBuilder.OneLine(m.Text)}");
            var delta = (fittedShown.Count > 0 ? 1L : 0L) + entry.Length;
            if (shownChars + delta > memoryBudget) break;
            shownChars += delta;
            fittedShown.Add(m);
        }

        var promptWithoutTranscript = LearningPrompt.Build(found.Agent.DisplayName, fittedShown, "").Sum(m => m.Text.Length)
            + LearningPrompt.ToolSchema.Length + LearningPrompt.ToolDescription.Length;
        var transcriptMaxChars = (int)Math.Clamp(modelWindow * 3L - promptWithoutTranscript, 200L, LearningTranscript.MaxChars);
        if (claim.MaxBatchChars is { } capped && capped < transcriptMaxChars)
            transcriptMaxChars = Math.Max(200, capped);

        var truncatedBatch = batch.Count > MaxBatch;
        var window = truncatedBatch ? batch.Take(MaxBatch).ToList() : batch;
        var transcript = LearningTranscript.Build(window, AuthorName, heldBefore, found.Room.Id, transcriptMaxChars);
        hasMore = truncatedBatch || (window.Count > 0 && transcript.UpToVersion < window[^1].Version);

        if (transcript.Numbered.Count == 0)
        {
            return await AdvanceEmptyBatchAsync(claim, found, transcript.UpToVersion, hasMore, ct);
        }

        if (decisionClassifier is not null && !found.Thread.OffRecord && DecisionEvaluators.CanGateTranscript(transcript.Text))
        {
            var policy = await decisionClassifier.GetPolicyAsync(found.Room.OrgId, ct);
            if (policy is { GateBackgroundLearners: true })
            {
                var gate = await decisionClassifier.ClassifyAsync(
                    found.Room.OrgId,
                    DecisionEvaluators.BuildMemoryGateRequest(transcript.Text),
                    ct);
                if (DecisionEvaluators.ShouldSkipMemoryLearning(gate, policy.ConfidenceThreshold))
                {
                    logger.LogInformation("Memory learning skipped for thread {ThreadId} by {Agent} via decision classifier.", claim.ThreadId, claim.Agent);
                    return await AdvanceEmptyBatchAsync(claim, found, transcript.UpToVersion, hasMore, ct);
                }
            }
        }

        List<CandidateFact>? parsed;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Set just before the model is asked: a failure before that is not the provider's.
        var called = false;
        try
        {
            IChatClient client;
            try
            {
                client = SecretScrubbingChatClient.Wrap(await providers.CreateAsync(agent, ct), secrets, logger);
            }
            catch (ProviderException)
            {
                skips.Fail(agent.Provider, agent.Model, FallbackReason.Unusable);
                throw;
            }
            var prompt = LearningPrompt.Build(found.Agent.DisplayName, fittedShown, transcript.Text);
            var options = new ChatOptions
            {
                Tools = [DecideNextHandler.Declaration(new ToolDefinition(LearningPrompt.ToolName, LearningPrompt.ToolDescription, LearningPrompt.ToolSchema, ToolEffect.Read, TimeSpan.FromSeconds(10)))],
                // Not RequireSpecific: thinking modes (DeepSeek) refuse a forced tool choice; the prompt says to always call it.
                ToolMode = ChatToolMode.Auto,
            };
            timeout.CancelAfter(settings.Timeout);
            called = true;
            var response = await client.GetResponseAsync(prompt, options, timeout.Token);
            called = false;
            await RecordCallAsync(claim, agent, response.Usage, ct);
            parsed = ParseAndValidate(response, transcript.Numbered, fittedShown);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (called && ProviderFallback.ReasonFor(e, timeout.IsCancellationRequested && !ct.IsCancellationRequested) is { } why)
                skips.Fail(agent.Provider, agent.Model, why);
            int? nextMaxBatchChars = null;
            if (ErrorDecisions.Decide(e) == ErrorDecision.Compress)
            {
                if (e is ProviderException)
                    windows.Learn(agent.Provider, agent.Model, e.Message, modelWindow);
                if (transcriptMaxChars > 200)
                    nextMaxBatchChars = Math.Max(200, transcriptMaxChars / 2);
            }
            // Status and decision only: a provider's message can echo prompt text.
            logger.LogWarning("Memory learning model call failed for thread {ThreadId} by {Agent}: {Error} (status {Status}, {Decision})",
                claim.ThreadId, claim.Agent, e.GetType().Name, (e as ProviderException)?.Status, ErrorDecisions.Decide(e));
            await FinishFailedAsync(claim.Id, claim.Attempt, MemoryLearning.Failed, nextMaxBatchChars);
            return false;
        }

        if (parsed is null)
        {
            logger.LogWarning("Memory learning model returned an invalid payload for thread {ThreadId} by {Agent}; preserving cursor",
                claim.ThreadId, found.Agent);
            await FinishFailedAsync(claim.Id, claim.Attempt, MemoryLearning.Failed);
            return false;
        }

        // Re-list held secrets right before committing; fail closed if secrets cannot be listed.
        HeldSecrets heldNow;
        try
        {
            heldNow = HeldSecrets.Of(await HeldAsync(ct));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning("Secret check failed before committing learned memories for thread {ThreadId}: {Error}", claim.ThreadId, e.GetType().Name);
            await FinishFailedAsync(claim.Id, claim.Attempt, MemoryLearning.Stopped);
            return false;
        }

        // Check raw text before MemoryStore.Line strips line breaks so multi-line key formats (such as PuTTY) are caught.
        var cleanFacts = parsed.Where(f => IsCleanFact(f.RawText, heldNow) && IsCleanFact(f.Text, heldNow)).ToList();

        var eligibleFacts = cleanFacts;
        if (cleanFacts.Count > 0)
        {
            bool claimValid;
            bool threadOpen;
            MemoryLearnCase? freshCase = null;
            bool shownIntact = false;
            HashSet<Guid> forgotten = [];
            HashSet<Guid> visibleSources = [];
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var snapshots = scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>();
                var learned = scope.ServiceProvider.GetRequiredService<LearnedStore>();
                var reader = scope.ServiceProvider.GetRequiredService<IConversationReader>();
                await using var q = store.QuerySession();

                var thread = await q.LoadAsync<ConversationThread>(claim.ThreadId, ct);
                threadOpen = thread is { Closed: false };
                var held = await q.LoadAsync<MemoryLearning>(claim.Id, ct);
                claimValid = held is not null && held.Attempt == claim.Attempt;
                if (claimValid && threadOpen)
                {
                    freshCase = await MemoryLearnCase.LoadAsync(q, snapshots, claim.ThreadId, found.Agent.Id, ct);
                    if (freshCase is not null)
                    {
                        var shownIds = fittedShown.Select(m => m.Id).Distinct().ToList();
                        var reloadedShown = await learned.LoadByIdsAsync(q, shownIds, ct);
                        shownIntact = reloadedShown.Count == shownIds.Count;
                        if (shownIntact)
                        {
                            var citedIds = cleanFacts.SelectMany(f => f.Sources).Distinct().ToArray();
                            var forgottenKeys = citedIds.Select(id => ForgottenSource.IdFor(freshCase.Agent.Id, id)).ToArray();
                            forgotten = forgottenKeys.Length == 0
                                ? []
                                : (await q.LoadManyAsync<ForgottenSource>(ct, forgottenKeys)).Select(f => f.MessageId).ToHashSet();
                            visibleSources = citedIds.Length == 0
                                ? []
                                : (await reader.ReadByIdsAsync(citedIds, freshCase.RoomPeopleNow, freshCase.Org, ct))
                                    .Select(m => m.Id).ToHashSet();
                        }
                    }
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning("Memory learning pre-embed check failed for thread {ThreadId} by {Agent}: {Error}", claim.ThreadId, claim.Agent, e.GetType().Name);
                await FinishFailedAsync(claim.Id, claim.Attempt, MemoryLearning.Failed);
                return false;
            }

            if (!claimValid) return false;
            if (!threadOpen || freshCase is null || !shownIntact)
                return await CommitUnderLockAsync(claim, found, transcript.UpToVersion, fittedShown, [], null, hasMore, ct);

            eligibleFacts = cleanFacts
                .Where(f => !f.Sources.Any(forgotten.Contains)
                    && f.Sources.All(visibleSources.Contains))
                .ToList();
        }

        // Compute embeddings before acquiring the exclusive stream lock so network latency never holds a DB lock.
        EmbeddingBatch? embeddings = null;
        if (eligibleFacts.Count > 0)
            embeddings = await embedder.EmbedAsync(agent.OrgId, [.. eligibleFacts.Select(f => f.Text)], ct);

        return await CommitUnderLockAsync(claim, found, transcript.UpToVersion, fittedShown, eligibleFacts, embeddings, hasMore, ct);

        string AuthorName(MessageRecord m) => m.AuthorKind switch
        {
            AuthorKind.Person => Guid.TryParse(m.AuthorId, out var pid) && peopleNames.TryGetValue(pid, out var name) ? name : "Someone",
            AuthorKind.Process => ProcessPosts.Label(m.Process),
            AuthorKind.Subagent => SubagentPosts.Label(m.Subagent),
            _ => found.Agent.DisplayName,
        };
    }

    private async Task<bool> AdvanceEmptyBatchAsync(MemoryLearning claim, MemoryLearnCase found, long upToVersion, bool hasMore, CancellationToken ct)
    {
        try
        {
            await CommitRetry.RunAsync(async () =>
            {
                await using var scope = scopes.CreateAsyncScope();
                var snapshots = scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>();
                await using var session = store.LightweightSession();
                var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(claim.ThreadId, ct);
                if (stream.Aggregate is not { Closed: false })
                {
                    session.Delete<MemoryLearning>(claim.Id);
                    await session.SaveChangesAsync(ct);
                    hasMore = false;
                    return;
                }
                var held = await session.LoadAsync<MemoryLearning>(claim.Id, ct);
                if (held is null || held.Attempt != claim.Attempt)
                {
                    hasMore = false;
                    return;
                }
                // A retry after a dropped commit ack sees this attempt already finished and writes nothing twice.
                if (held.Outcome != MemoryLearning.Running)
                {
                    if (held.Outcome != MemoryLearning.Done) hasMore = false;
                    return;
                }
                if (await MemoryLearnCase.LoadAsync(session, snapshots, claim.ThreadId, found.Agent.Id, ct) is null)
                {
                    held.Outcome = MemoryLearning.Stopped;
                    session.Update(held);
                    await session.SaveChangesAsync(ct);
                    hasMore = false;
                    return;
                }
                if (upToVersion > held.UpToVersion) held.UpToVersion = upToVersion;
                held.Outcome = MemoryLearning.Done;
                held.Learned = 0;
                held.MaxBatchChars = null;
                session.Update(held);
                await session.SaveChangesAsync(ct);
            }, settings.CommitDelays, clock, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning("Advancing empty memory batch failed for thread {ThreadId}: {Error}", claim.ThreadId, e.GetType().Name);
            await FinishFailedAsync(claim.Id, claim.Attempt, MemoryLearning.Failed);
            return false;
        }
        return hasMore;
    }

    private async Task<bool> CommitUnderLockAsync(MemoryLearning claim, MemoryLearnCase found, long upToVersion,
        IReadOnlyList<LearnedMemory> shown, List<CandidateFact> facts, EmbeddingBatch? embeddings, bool hasMore, CancellationToken ct)
    {
        var committed = false;
        var syncedRows = new List<LearnedMemory>();
        var syncedIsPrivate = found.Room.Kind == RoomKind.Private;
        Guid? syncedPersonId = syncedIsPrivate ? found.Room.People[0] : null;
        Guid? syncedRoomId = found.Room.Id;
        var syncedSharedAgent = found.Agent.MemoryScope == AgentMemoryScope.Shared;
        var syncedExcludePrivate = found.Agent.ExcludePrivateChatsFromSharedMemory;
        IReadOnlyCollection<Guid> syncedAudienceGroups = [.. ExternalMemoryBankResolver.CommonGroupIds(found.RoomPeopleNow, found.Org)];
        try
        {
            await CommitRetry.RunAsync(async () =>
            {
                await using var scope = scopes.CreateAsyncScope();
                var snapshots = scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>();
                var learned = scope.ServiceProvider.GetRequiredService<LearnedStore>();
                await using var session = store.LightweightSession();

                var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(claim.ThreadId, ct);
                if (stream.Aggregate is not { Closed: false })
                {
                    session.Delete<MemoryLearning>(claim.Id);
                    await session.SaveChangesAsync(ct);
                    hasMore = false;
                    return;
                }

                var held = await session.LoadAsync<MemoryLearning>(claim.Id, ct);
                if (held is null || held.Attempt != claim.Attempt)
                {
                    hasMore = false;
                    return;
                }
                // A retry after a dropped commit ack sees this attempt already finished and avoids duplicating facts.
                if (held.Outcome != MemoryLearning.Running)
                {
                    committed = held.Outcome == MemoryLearning.Done;
                    if (!committed) hasMore = false;
                    return;
                }

                if (await MemoryLearnCase.LoadAsync(session, snapshots, claim.ThreadId, found.Agent.Id, ct) is not { } fresh)
                {
                    held.Outcome = MemoryLearning.Stopped;
                    session.Update(held);
                    await session.SaveChangesAsync(ct);
                    hasMore = false;
                    return;
                }

                // Reload shown memories under lock: if any was forgotten or erased while the model ran, keep nothing from this run.
                var shownIds = shown.Select(m => m.Id).Distinct().ToList();
                var reloadedShown = await learned.LoadByIdsAsync(session, shownIds, ct);
                if (reloadedShown.Count != shownIds.Count)
                {
                    held.Outcome = MemoryLearning.Stopped;
                    session.Update(held);
                    await session.SaveChangesAsync(ct);
                    hasMore = false;
                    return;
                }

                var forgottenKeys = facts.SelectMany(f => f.Sources)
                    .Distinct()
                    .Select(id => ForgottenSource.IdFor(fresh.Agent.Id, id))
                    .ToArray();
                var forgotten = forgottenKeys.Length == 0
                    ? new HashSet<Guid>()
                    : (await session.LoadManyAsync<ForgottenSource>(ct, forgottenKeys)).Select(f => f.MessageId).ToHashSet();

                var now = clock.GetUtcNow();
                var candidates = new List<(LearnedMemory Row, Guid? Replaces)>();
                for (var i = 0; i < facts.Count; i++)
                {
                    var fact = facts[i];
                    if (fact.Sources.Any(forgotten.Contains)) continue;
                    var vector = embeddings is { Vectors.Length: > 0 } && i < embeddings.Vectors.Length ? embeddings.Vectors[i] : null;
                    candidates.Add((new LearnedMemory
                    {
                        Id = Guid.NewGuid(),
                        OrgId = fresh.Org.Id.Value,
                        Agent = fresh.Agent.Id,
                        Home = fresh.Home,
                        ThreadId = claim.ThreadId,
                        Text = fact.Text,
                        Sources = fact.Sources,
                        About = fact.About,
                        Embedding = vector,
                        EmbeddingKey = vector is not null ? embeddings!.Key : null,
                        // To the microsecond, as Postgres keeps it: Settings pages by this time.
                        At = KnownQuery.Micro(now),
                    }, fact.Replaces));
                }

                var usable = await learned.UsableAsync(fresh.RoomPeopleNow, fresh.Org, [.. candidates.Select(c => c.Row)], ct, fresh.Agent);
                var usableIds = usable.Select(m => m.Id).ToHashSet();
                var shownMap = reloadedShown.ToDictionary(m => m.Id);

                var keptRows = new List<LearnedMemory>();
                foreach (var (row, replaces) in candidates)
                {
                    if (!usableIds.Contains(row.Id)) continue;
                    session.Insert(row);
                    if (replaces is { } repId && shownMap.TryGetValue(repId, out var oldRow))
                    {
                        oldRow.ReplacedBy = row.Id;
                        session.Update(oldRow);
                    }
                    keptRows.Add(row);
                }

                if (upToVersion > held.UpToVersion) held.UpToVersion = upToVersion;
                held.Outcome = MemoryLearning.Done;
                held.Learned = keptRows.Count;
                held.MaxBatchChars = null;
                session.Update(held);

                syncedRows = keptRows;
                syncedIsPrivate = fresh.Room.Kind == RoomKind.Private;
                syncedPersonId = syncedIsPrivate ? fresh.Room.People[0] : null;
                syncedRoomId = fresh.Room.Id;
                syncedSharedAgent = fresh.Agent.MemoryScope == AgentMemoryScope.Shared;
                syncedExcludePrivate = fresh.Agent.ExcludePrivateChatsFromSharedMemory;
                syncedAudienceGroups = [.. ExternalMemoryBankResolver.CommonGroupIds(fresh.RoomPeopleNow, fresh.Org)];

                var outboxEnrolled = false;
                if (syncedRows.Count > 0)
                {
                    await using var outboxScope = scopes.CreateAsyncScope();
                    if (outboxScope.ServiceProvider.GetService<Wolverine.Marten.IMartenOutbox>() is { } outbox)
                    {
                        outbox.Enroll(session);
                        outboxEnrolled = true;
                        foreach (var row in syncedRows)
                        {
                            if (!Scope.TryParse(row.Home, out var memScope)) continue;
                            var scopeKey = memScope.Kind switch
                            {
                                ScopeKind.Person => ExternalMemoryScopeKey.ForPrivate(row.OrgId, memScope.Id),
                                ScopeKind.Room => ExternalMemoryScopeKey.ForRoom(row.OrgId, memScope.Id),
                                ScopeKind.Agent => ExternalMemoryScopeKey.ForAgent(row.OrgId, memScope.Id),
                                _ => null
                            };
                            if (scopeKey is null) continue;
                            await outbox.PublishAsync(new SyncExternalMemory(
                                row.OrgId,
                                scopeKey,
                                row.Text,
                                found.Agent.Id,
                                row.ThreadId,
                                row.At,
                                PersonId: syncedPersonId,
                                RoomId: syncedRoomId,
                                IsPrivateChat: syncedIsPrivate,
                                SharedAgentMemory: syncedSharedAgent,
                                ExcludePrivateWritesFromShared: syncedExcludePrivate,
                                AudienceGroupIds: syncedAudienceGroups));
                        }
                    }
                }

                await session.SaveChangesAsync(ct);
                committed = true;
                if (outboxEnrolled)
                    syncedRows = [];
            }, settings.CommitDelays, clock, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning("Memory learning commit failed for thread {ThreadId}: {Error}", claim.ThreadId, e.GetType().Name);
            if (!committed) await FinishFailedAsync(claim.Id, claim.Attempt, MemoryLearning.Failed);
            return false;
        }

        if (syncedRows.Count > 0)
        {
            try
            {
                await using var busScope = scopes.CreateAsyncScope();
                if (busScope.ServiceProvider.GetService<Wolverine.IMessageBus>() is { } bus)
                {
                    foreach (var row in syncedRows)
                    {
                        if (!Scope.TryParse(row.Home, out var memScope)) continue;
                        var scopeKey = memScope.Kind switch
                        {
                            ScopeKind.Person => ExternalMemoryScopeKey.ForPrivate(row.OrgId, memScope.Id),
                            ScopeKind.Room => ExternalMemoryScopeKey.ForRoom(row.OrgId, memScope.Id),
                            ScopeKind.Agent => ExternalMemoryScopeKey.ForAgent(row.OrgId, memScope.Id),
                            _ => null
                        };
                        if (scopeKey is null) continue;
                        await bus.PublishAsync(new SyncExternalMemory(
                            row.OrgId,
                            scopeKey,
                            row.Text,
                            found.Agent.Id,
                            row.ThreadId,
                            row.At,
                            PersonId: syncedPersonId,
                            RoomId: syncedRoomId,
                            IsPrivateChat: syncedIsPrivate,
                            SharedAgentMemory: syncedSharedAgent,
                            ExcludePrivateWritesFromShared: syncedExcludePrivate,
                            AudienceGroupIds: syncedAudienceGroups));
                    }
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning("External memory sync dispatch failed for thread {ThreadId}: {Error}", claim.ThreadId, e.GetType().Name);
            }
        }
        return hasMore;
    }

    private async Task FinishFailedAsync(string claimId, Guid? attempt, string outcome, int? maxBatchChars = null)
    {
        try
        {
            await using var session = store.LightweightSession();
            if (await session.LoadAsync<MemoryLearning>(claimId) is not { Outcome: MemoryLearning.Running } held || held.Attempt != attempt) return;
            held.Outcome = outcome;
            if (maxBatchChars is not null) held.MaxBatchChars = maxBatchChars;
            session.Update(held);
            await session.SaveChangesAsync();
        }
        catch (Exception e)
        {
            logger.LogWarning("Could not save memory learning outcome {Outcome} for claim {ClaimId}: {Error}", outcome, claimId, e.GetType().Name);
        }
    }

    private async Task<IReadOnlyList<string>> HeldAsync(CancellationToken ct)
    {
        var list = new List<string>();
        foreach (var source in secrets) list.AddRange(source.ForContent(await source.ListAsync(ct)));
        return list;
    }

    private async Task RecordCallAsync(MemoryLearning claim, AgentDefinition agent, UsageDetails? usage, CancellationToken ct) =>
        await CommitRetry.RunAsync(async () =>
        {
            await using var session = store.LightweightSession();
            session.Store(new BackgroundProviderCallRecord
            {
                Id = CallId(claim),
                OrgId = agent.OrgId,
                ThreadId = claim.ThreadId,
                Agent = claim.Agent,
                Purpose = "memory learning",
                Provider = agent.Provider,
                Model = agent.Model,
                InputTokens = usage?.InputTokenCount,
                OutputTokens = usage?.OutputTokenCount,
                CachedInputTokens = usage?.CachedInputTokenCount,
                At = clock.GetUtcNow(),
            });
            await session.SaveChangesAsync(ct);
        }, settings.CommitDelays, clock, ct);

    private static List<CandidateFact>? ParseAndValidate(ChatResponse response, IReadOnlyDictionary<int, MessageRecord> numbered,
        IReadOnlyList<LearnedMemory> shown)
    {
        var call = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()
            .FirstOrDefault(c => c.Name == LearningPrompt.ToolName);
        if (call is null) return null;

        var json = DecideNextHandler.ArgumentsJson(call);
        if (string.IsNullOrWhiteSpace(json)) return null;

        var shownMap = shown.ToDictionary(m => m.Id);
        var shownFolded = shown.Select(m => (Id: m.Id, Folded: Fold(m.Text))).ToList();
        var seenFolded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedReplaces = new HashSet<Guid>();
        var results = new List<CandidateFact>();

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("facts", out var factsEl)
                || factsEl.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var item in factsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var rawText = item.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(rawText)) continue;
                var text = MemoryStore.Line(rawText);
                if (text.Length == 0 || text.Length > MaxFactChars) continue;

                if (!item.TryGetProperty("cites", out var citesEl) || citesEl.ValueKind != JsonValueKind.Array) continue;
                var citedMessages = new List<MessageRecord>();
                var invalidCite = false;
                foreach (var cEl in citesEl.EnumerateArray())
                {
                    if (cEl.ValueKind != JsonValueKind.Number || !cEl.TryGetInt32(out var num) || !numbered.TryGetValue(num, out var msg))
                    {
                        invalidCite = true;
                        break;
                    }
                    citedMessages.Add(msg);
                }
                if (invalidCite || citedMessages.Count == 0) continue;

                Guid? replaces = null;
                if (item.TryGetProperty("replaces", out var repEl) && repEl.ValueKind == JsonValueKind.String
                    && Guid.TryParse(repEl.GetString(), out var parsedRep) && shownMap.ContainsKey(parsedRep)
                    && usedReplaces.Add(parsedRep))
                {
                    replaces = parsedRep;
                }

                var folded = Fold(text);
                // Drop exact repeats of already-learned chat memories unless explicitly replacing that memory.
                if (shownFolded.Any(s => string.Equals(s.Folded, folded, StringComparison.OrdinalIgnoreCase) && replaces != s.Id))
                    continue;
                if (!seenFolded.Add(folded)) continue;

                var aboutSpeaker = item.TryGetProperty("about_speaker", out var aboutEl) && aboutEl.ValueKind == JsonValueKind.True;
                Guid? about = null;
                if (aboutSpeaker)
                {
                    var authors = citedMessages
                        .Where(m => m.AuthorKind == AuthorKind.Person && Guid.TryParse(m.AuthorId, out _))
                        .Select(m => Guid.Parse(m.AuthorId))
                        .Distinct()
                        .ToList();
                    if (authors.Count == 1 && citedMessages.All(m => m.AuthorKind == AuthorKind.Person))
                        about = authors[0];
                }

                results.Add(new CandidateFact(text, rawText, [.. citedMessages.Select(m => m.Id).Distinct()], about, replaces,
                    citedMessages.Max(m => m.At)));
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return results;
    }

    private static string Fold(string text) => MemoryStore.Line(text);

    private static bool IsCleanFact(string text, HeldSecrets held)
    {
        if (text.Contains(SecretForms.Removed, StringComparison.Ordinal) || text.Contains(SecretForms.Unchecked, StringComparison.Ordinal))
            return false;
        var cleaned = AnswerText.Clean(text, held, out var removed, out var masked);
        return removed == 0 && masked == 0
            && !cleaned.Contains(SecretForms.Removed, StringComparison.Ordinal)
            && !cleaned.Contains(SecretForms.Unchecked, StringComparison.Ordinal);
    }

    private static Guid CallId(MemoryLearning claim)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"meshstead:memory-learn:{claim.Id}:{(claim.Attempt ?? Guid.Empty):N}"))[..16];
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }
}
