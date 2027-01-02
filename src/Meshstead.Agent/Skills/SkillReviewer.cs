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

namespace Meshstead.Skills;

/// <summary>
/// Runs one claimed review: a short model loop that is not a turn. It reads the conversation as everyone in its room now may, without
/// what tools returned; it has the two skill tools and nothing else; and every change goes through the same store and rules as a turn's,
/// into that room only. It posts nothing, asks no one and starts no turn. Before each model call and each write the conversation is read
/// again, and a change in who is there, or in the agent's settings, ends it. Nothing is thrown.
/// </summary>
public sealed class SkillReviewer(IDocumentStore store, IServiceScopeFactory scopes, IAgentChatClientFactory providers, ContextWindows windows,
    CompactionSettings compaction, TurnSettings settings, IEnumerable<IKnownSecrets> secrets, IToolCatalog catalog, TimeProvider clock,
    ProviderSkips skips, ILogger<SkillReviewer> logger, IDecisionClassifier? decisionClassifier = null, ISpendCapEnforcer? spendCaps = null)
{
    public const int MaxTranscriptChars = 80_000;
    public const int MaxPromptChars = 160_000;
    public const int MinTranscriptChars = 20_000;

    public Task RunAsync(SkillReview claim, SkillReviewCase found, ConversationContext context, CancellationToken ct) =>
        RunAsync(claim, found, context, turns: null, ct);

    public async Task RunAsync(SkillReview claim, SkillReviewCase found, ConversationContext context, IReadOnlyList<TurnRecord>? turns,
        CancellationToken ct)
    {
        var run = new Run(claim, found, context, turns ?? []);
        var outcome = SkillReview.Failed;
        try
        {
            outcome = await LoopAsync(run, ct);
        }
        catch (Exception e)
        {
            // Ids and a type: what a provider or the store said can hold the conversation's words.
            logger.LogWarning("The skills review of thread {ThreadId} by {Agent} failed: {Error}", claim.ThreadId, claim.Agent, e.GetType().Name);
        }
        try
        {
            await FinishAsync(run, outcome);
        }
        catch (Exception e)
        {
            logger.LogWarning("The end of the skills review of thread {ThreadId} by {Agent} could not be saved: {Error}", claim.ThreadId, claim.Agent, e.GetType().Name);
        }
        logger.LogInformation("The skills review of thread {ThreadId} by {Agent} ended {Outcome} with {Changes} changes", claim.ThreadId, claim.Agent, outcome, run.Changes);
    }

    private async Task<string> LoopAsync(Run run, CancellationToken ct)
    {
        var (found, context) = (run.Found, run.Context);
        var use = found.Use;
        // Use the org-wide reviewer model override when configured and available; otherwise use the agent's primary chain.
        AgentDefinition agent;
        if (found.ReviewerModelOverride is { } reviewOverride
            && skips.Skipped(reviewOverride.Provider, reviewOverride.Model) is null
            && await providers.HasProviderAsync(reviewOverride.Provider, ct))
        {
            agent = found.Agent.WithProviderChoice(reviewOverride);
        }
        else
        {
            agent = found.Agent.On(ProviderChain.Pick(found.Agent, 0, skips).Entry);
        }
        if (spendCaps is not null)
        {
            var initialVerdict = await spendCaps.CheckAsync(use.Org.Value, null, agent.Provider, agent.Model, ct);
            if (initialVerdict.Blocked)
            {
                var chain = found.Agent.Chain.Select(c => (c.Provider, c.Model)).ToList();
                var (allowedEntry, _) = await spendCaps.FindFirstAllowedChainEntryAsync(
                    use.Org.Value, null, chain, startIndex: 0, isSkipped: (p, m) => skips.Skipped(p, m) is not null, ct: ct);
                if (allowedEntry is not { } freeIdx)
                {
                    logger.LogInformation("Skills review paused for thread {ThreadId} by {Agent}: org spend cap active ({Scope}).",
                        run.Claim.ThreadId, run.Claim.Agent, initialVerdict.Scope);
                    return SkillReview.Stopped;
                }
                agent = found.Agent.On(freeIdx);
            }
        }
        run.Entry = agent;

        var held = await HeldAsync(ct);

        SkillReviewIndex index;
        Dictionary<Guid, string> people;
        Dictionary<string, string> agents;
        await using (var q = store.QuerySession())
        {
            index = await SkillStore.ReviewIndexAsync(q, use, found.Org, ct);
            people = (await q.Query<Person>().Where(p => p.OrgId == use.Org.Value).ToListAsync(ct)).ToDictionary(p => p.Id, p => p.DisplayName);
            agents = (await q.Query<AgentDefinition>().Where(a => a.OrgId == use.Org.Value).ToListAsync(ct)).ToDictionary(a => a.Id, a => a.DisplayName);
        }
        var knownTools = catalog.All.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var friction = SkillReviewFriction.Extract(run.Turns, context.Messages, context.Steps, found.Agent.Id, knownTools,
            run.Claim.UpToVersion, found.OffRecordFrom);
        run.SkillUsage = friction.SkillUsage;

        var now = clock.GetUtcNow();
        var effectiveLines = index.Lines.Select(line =>
        {
            if (!friction.SkillUsage.TryGetValue(line.Name, out var delta)) return line;
            var lastUsed = line.LastUsedAt is { } prev && prev > delta.LastUsedAt ? prev : delta.LastUsedAt;
            return line with
            {
                UseCount = line.UseCount + delta.Uses,
                FrictionUseCount = line.FrictionUseCount + delta.FrictionUses,
                LastUsedAt = lastUsed,
            };
        }).ToList();

        // What the fixed text and the list of skills take: the conversation has what is left of half the prompt, and the rest is for the calls.
        var empty = SkillReviewPrompt.Build(agent.DisplayName, effectiveLines, "", now).Sum(m => m.Text.Length);
        // Four characters to a token, as CompactionInput counts.
        var window = await windows.WindowAsync(agent, providers, compaction.AssumedWindow, ct);
        var transcript = SkillReviewTranscript.Build(context.Messages, context.Steps, agent.Id, found.Room.People.ToHashSet(), Author,
            knownTools, held, run.Claim.UpToVersion,
            (int)Math.Min(Math.Min(MaxTranscriptChars, window / 2L * 4), Math.Max(MinTranscriptChars, MaxPromptChars / 2 - empty)),
            found.OffRecordFrom, friction.Notes);
        run.Citable = transcript.Citable;

        if (decisionClassifier is not null && !friction.HasNewFriction && found.OffRecordFrom is null && !found.Thread.OffRecord && DecisionEvaluators.CanGateTranscript(transcript.Text))
        {
            var policy = await decisionClassifier.GetPolicyAsync(use.Org.Value, ct);
            if (policy is { GateBackgroundLearners: true })
            {
                var gate = await decisionClassifier.ClassifyAsync(
                    use.Org.Value,
                    DecisionEvaluators.BuildSkillReviewGateRequest(transcript.Text),
                    ct);
                if (DecisionEvaluators.ShouldSkipSkillReview(gate, policy.ConfidenceThreshold))
                {
                    logger.LogInformation("Skills review skipped for thread {ThreadId} by {Agent} via decision classifier.", run.Claim.ThreadId, run.Claim.Agent);
                    run.UpToVersion = transcript.UpToVersion;
                    return SkillReview.Done;
                }
            }
        }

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
        var options = new ChatOptions
        {
            Tools =
            [
                Declaration(SkillTools.View, SkillTools.ViewDescription, SkillTools.ViewSchema),
                Declaration(SkillTools.Manage, SkillTools.ManageDescription, SkillTools.ReviewManageSchema),
            ],
            ToolMode = ChatToolMode.Auto,
        };
        var prompt = SkillReviewPrompt.Build(agent.DisplayName, effectiveLines, transcript.Text, now);
        var size = prompt.Sum(m => m.Text.Length) + SkillTools.ViewSchema.Length + SkillTools.ReviewManageSchema.Length
            + SkillTools.ViewDescription.Length + SkillTools.ManageDescription.Length;
        // Three quarters of the model's window at most, so there is room for its answer.
        var most = Math.Min(MaxPromptChars, window * 3L);

        // The first call is always made: an agent's list of skills alone never keeps its conversations from being reviewed.
        for (var call = 1; call <= SkillLimits.ReviewModelCalls && (call == 1 || size <= most); call++)
        {
            if (!await StillAsync(run, ct)) return SkillReview.Stopped;
            if (call > 1 && spendCaps is not null)
            {
                var loopVerdict = await spendCaps.CheckAsync(use.Org.Value, null, agent.Provider, agent.Model, ct);
                if (loopVerdict.Blocked)
                {
                    var chain = found.Agent.Chain.Select(c => (c.Provider, c.Model)).ToList();
                    var (allowedEntry, _) = await spendCaps.FindFirstAllowedChainEntryAsync(
                        use.Org.Value, null, chain, startIndex: 0, isSkipped: (p, m) => skips.Skipped(p, m) is not null, ct: ct);
                    if (allowedEntry is not { } freeIdx)
                    {
                        logger.LogInformation("Skills review paused mid-loop for thread {ThreadId} by {Agent}: org spend cap active ({Scope}).",
                            run.Claim.ThreadId, run.Claim.Agent, loopVerdict.Scope);
                        return SkillReview.Stopped;
                    }
                    agent = found.Agent.On(freeIdx);
                    run.Entry = agent;
                    window = await windows.WindowAsync(agent, providers, compaction.AssumedWindow, ct);
                    most = Math.Min(MaxPromptChars, window * 3L);
                    if (size > most) break;
                    try
                    {
                        client = SecretScrubbingChatClient.Wrap(await providers.CreateAsync(agent, ct), secrets, logger);
                    }
                    catch (ProviderException)
                    {
                        skips.Fail(agent.Provider, agent.Model, FallbackReason.Unusable);
                        throw;
                    }
                }
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(settings.Timeout);
            ChatResponse response;
            try
            {
                response = await client.GetResponseAsync(prompt, options, timeout.Token);
            }
            catch (Exception e) when (ProviderFallback.ReasonFor(e, timeout.IsCancellationRequested && !ct.IsCancellationRequested) is { } why)
            {
                skips.Fail(agent.Provider, agent.Model, why);
                throw;
            }
            run.UpToVersion = transcript.UpToVersion;
            await RecordAsync(run, call, response.Usage, ct);

            var asked = DecideNextHandler.Calls(response);
            if (asked.Count == 0 || response.FinishReason == ChatFinishReason.Length) break;
            prompt.AddRange(response.Messages);
            // Read again: a key saved while the model was working is held back too. One that can't be read ends the review.
            held = await HeldAsync(ct);
            size += asked.Sum(c => DecideNextHandler.ArgumentsJson(c).Length) + response.Text.Length;
            foreach (var c in asked)
            {
                if (await AnswerAsync(run, c, held, ct) is not { } answer) return SkillReview.Stopped;
                prompt.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(c.CallId, answer)]));
                size += answer.Length;
            }
        }
        return SkillReview.Done;

        string Author(MessageRecord m) => m.AuthorKind switch
        {
            AuthorKind.Person => Guid.TryParse(m.AuthorId, out var id) && people.TryGetValue(id, out var name) ? name : "Someone",
            AuthorKind.Job => JobPosts.Label(m.Job),
            AuthorKind.Process => ProcessPosts.Label(m.Process),
            AuthorKind.Subagent => SubagentPosts.Label(m.Subagent),
            _ => agents.TryGetValue(m.AuthorId, out var name) ? name : m.AuthorId,
        };
    }

    /// <summary>One call's answer, or null when the conversation is no longer the one being reviewed.</summary>
    private async Task<string?> AnswerAsync(Run run, FunctionCallContent call, IReadOnlyList<string> held, CancellationToken ct)
    {
        if (call.Name is not (SkillTools.View or SkillTools.Manage)) return SkillCopy.NoSuchTool(PromptBuilder.OneLine(call.Name));
        var arguments = DecideNextHandler.ArgumentsJson(call);
        if (SecretForms.Scrub(arguments, held) != arguments) return SkillCopy.HoldsSecret;
        var (name, evidence) = Read(arguments);
        if (!await StillAsync(run, ct)) return null;

        await using var scope = scopes.CreateAsyncScope();
        var skills = scope.ServiceProvider.GetRequiredService<SkillStore>();
        if (call.Name == SkillTools.View)
        {
            var read = await SkillCommands.ViewAsync(skills, run.Found.Use, arguments, ct);
            if (read.Ok) run.Viewed[name] = read.Version;
            return read.Text;
        }

        if (run.Changes >= SkillLimits.ReviewWrites) return SkillCopy.EnoughChanges;
        Guid? expected = null;
        if (!SkillCommands.IsCreate(arguments))
        {
            // A bundled skill has no version, and is not changed from here: a stored one that takes its name meanwhile was not read.
            if (!run.Viewed.TryGetValue(name, out expected) || expected is null) return SkillCopy.ReadFirst(PromptBuilder.OneLine(name));
        }
        var cited = evidence.Where(run.Citable.ContainsKey).Distinct().ToList();
        var write = new SkillWrite(run.Found.Use, SkillAuthor.Reviewer, Person: null, new ThreadId(run.Found.Thread.Id), Turn: null, SecretForms.ScrubText(call.CallId, held),
            cited.Count > 0 ? SkillEvidence.PersonCorrection : SkillEvidence.AgentConclusion, [.. cited.Select(n => run.Citable[n].Id)],
            expected);
        var answer = await SkillCommands.ManageAsync(skills, write, arguments, ct);
        if (!answer.Ok) return answer.Text;
        run.Changes++;
        run.Viewed[name] = answer.ChangeId;
        return string.Join(" ", new[] { answer.Text + "." }.Concat(evidence.Where(n => !run.Citable.ContainsKey(n)).Distinct().Select(SkillCopy.NotAPersonsMessage)));
    }

    private async Task<IReadOnlyList<string>> HeldAsync(CancellationToken ct)
    {
        var held = new List<string>();
        foreach (var source in secrets) held.AddRange(await source.ListAsync(ct));
        return held;
    }

    /// <summary>The call's skill name and the whole numbers in its <c>evidence</c>; whatever else is there is ignored.</summary>
    private static (string Name, IReadOnlyList<int> Evidence) Read(string arguments)
    {
        try
        {
            using var doc = JsonDocument.Parse(arguments);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return ("", []);
            var name = doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "";
            List<int> evidence = [];
            if (doc.RootElement.TryGetProperty("evidence", out var e) && e.ValueKind == JsonValueKind.Array)
                foreach (var item in e.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var number)) evidence.Add(number);
            return (name, evidence);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return ("", []);
        }
    }

    private async Task<bool> StillAsync(Run run, CancellationToken ct)
    {
        var found = run.Found;
        await using var scope = scopes.CreateAsyncScope();
        await using var q = store.QuerySession();
        return found.SameAs(await SkillReviewCase.LoadAsync(q, scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>(), found.Thread.Id, found.Agent.Id, ct));
    }

    // The call was bought whatever the database does: its record has an id of its own, so a repeat stores it once.
    private async Task RecordAsync(Run run, int call, UsageDetails? usage, CancellationToken ct) =>
        await CommitRetry.RunAsync(async () =>
        {
            await using var session = store.LightweightSession();
            session.Store(new BackgroundProviderCallRecord
            {
                Id = CallId(run.Claim, call), OrgId = run.Found.Agent.OrgId, ThreadId = run.Claim.ThreadId, Agent = run.Claim.Agent, Purpose = "skill review",
                Provider = run.Entry!.Provider, Model = run.Entry.Model, InputTokens = usage?.InputTokenCount,
                OutputTokens = usage?.OutputTokenCount, CachedInputTokens = usage?.CachedInputTokenCount, At = clock.GetUtcNow(),
            });
            await session.SaveChangesAsync(ct);
        }, settings.CommitDelays, clock, ct);

    private async Task FinishAsync(Run run, string outcome)
    {
        var now = clock.GetUtcNow();
        var reach = SkillReach.InRoom(run.Found.Use.Room!.Value);
        // What was read or written is marked as reviewed; a skill someone changes meanwhile loses the race and waits for the next review.
        if (outcome == SkillReview.Done)
            try
            {
                await using var marks = store.LightweightSession();
                await SkillStore.MarkReviewedAsync(marks, reach, [.. run.Viewed.Values.OfType<Guid>()], now, CancellationToken.None);
                await SkillStore.RecordTelemetryAsync(marks, run.Found.Use, run.Found.Org, run.SkillUsage, CancellationToken.None);
                await SkillStore.PurgeRemovedAsync(marks, run.Found.Use.Agent, reach, now, CancellationToken.None);
                await marks.SaveChangesAsync();
            }
            catch (Exception e) when (StoreRaces.IsLostRace(e))
            {
                logger.LogInformation("Some skills of thread {ThreadId}'s room changed as its review ended", run.Claim.ThreadId);
            }

        await using var session = store.LightweightSession();
        // Read again: an erase since the claim leaves nothing to update, and it must not come back.
        if (await session.LoadAsync<SkillReview>(run.Claim.Id) is not { } claim || claim.ReviewedTurn != run.Claim.ReviewedTurn) return;
        claim.Outcome = outcome;
        claim.Changes = run.Changes;
        if (outcome == SkillReview.Done) claim.UpToVersion = run.UpToVersion;
        session.Update(claim);
        await session.SaveChangesAsync();
    }

    private static AIFunctionDeclaration Declaration(string name, string description, string schema) =>
        DecideNextHandler.Declaration(new ToolDefinition(name, description, schema, ToolEffect.Read, TimeSpan.FromSeconds(10)));

    private static Guid CallId(SkillReview claim, int call)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"meshstead:skill-review:{claim.Id}:{claim.ReviewedTurn:N}:{call}"))[..16];
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80); // version 8 (custom), RFC 9562
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // variant
        return new Guid(bytes);
    }

    private sealed class Run(SkillReview claim, SkillReviewCase found, ConversationContext context, IReadOnlyList<TurnRecord> turns)
    {
        public SkillReview Claim { get; } = claim;
        public SkillReviewCase Found { get; } = found;
        public ConversationContext Context { get; } = context;
        public IReadOnlyList<TurnRecord> Turns { get; } = turns;
        public IReadOnlyDictionary<string, SkillUsageDelta> SkillUsage { get; set; } = new Dictionary<string, SkillUsageDelta>(StringComparer.Ordinal);
        public IReadOnlyDictionary<int, MessageRecord> Citable { get; set; } = new Dictionary<int, MessageRecord>();
        public long UpToVersion { get; set; } = claim.UpToVersion;
        /// <summary>The version of each skill as this review last read or wrote it, by name.</summary>
        public Dictionary<string, Guid?> Viewed { get; } = new(StringComparer.Ordinal);
        /// <summary>The agent as its chain's entry this review runs on: the provider and model its calls are recorded with.</summary>
        public AgentDefinition? Entry { get; set; }
        public int Changes { get; set; }
    }
}
