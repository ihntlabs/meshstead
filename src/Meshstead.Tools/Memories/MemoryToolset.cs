using System.Globalization;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Jobs;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Messages;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;

namespace Meshstead.Tools;

/// <summary>What the memory tools share. None takes a person, a room or a scope: the turn decides whose memory it is.</summary>
internal static class MemoryToolset
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static MemoryStore Store(IServiceProvider services) => services.GetRequiredService<MemoryStore>();

    public static Visibility Home(TurnContext ctx) => Visibility.Of(MemoryStore.ScopeOf(ctx));

    /// <summary>The text argument <paramref name="name"/>, trimmed; null when the arguments hold none.</summary>
    public static string? Text(ToolCall call, string name)
    {
        try
        {
            using var args = JsonDocument.Parse(call.ArgumentsJson);
            return args.RootElement.ValueKind == JsonValueKind.Object && args.RootElement.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A scheduled job reads memory and never changes it.</summary>
    public static bool ByJob(TurnContext ctx) => Initiators.ByJob(ctx.InitiatedBy);

    public const string NotInAJob = "A scheduled job can't change what is remembered.";
}

public sealed class MemorySaveTool(TimeProvider clock) : ITool
{

    public ToolDefinition Definition { get; } = new(MemoryTools.Save,
        "Save one lasting fact/preference (no secrets or ephemeral notes).",
        """{"type":"object","properties":{"text":{"type":"string","maxLength":500}},"required":["text"],"additionalProperties":false}""",
        ToolEffect.Write, MemoryToolset.Timeout, Group: ToolGroups.Memory);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult(Refusal(call, ctx) is { } refusal ? ApprovalNeed.Fails(refusal) : null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        await using var q = services.GetRequiredService<IDocumentStore>().QuerySession();
        var agent = await q.LoadAsync<AgentDefinition>(ctx.Agent.Value, ct);
        var isPrivate = JobTools.InPrivateChat(ctx);
        var writeShared = AgentMemoryAccess.ShouldWriteShared(agent, isPrivate);
        var home = writeShared ? Visibility.Of(Scope.Agent(ctx.Agent)) : MemoryToolset.Home(ctx);
        var text = MemoryToolset.Text(call, "text")!;
        var now = clock.GetUtcNow();
        await using var writeSession = services.GetRequiredService<IDocumentStore>().LightweightSession();
        var snapshots = services.GetRequiredService<IOrgSnapshotSource>();
        var (saved, savedMemoryId) = await new MemoryStore(writeSession, snapshots).SaveWithIdAsync(ctx, text, now, ct, agent, saveChanges: false);
        // The chat's line for it: staged in the outbox with the insert so a page that re-reads finds it.
        if (saved == MemorySave.Saved)
        {
            var outgoing = new List<object> { new MemoryAdded(ctx.Room.Value, ctx.Thread.Value) };
            var line = MemoryStore.Line(text);
            var scrubbed = await MemoryQueryScrubber.ScrubAsync(line, services.GetServices<IKnownSecrets>(), ct);
            if (scrubbed is not null)
            {
                var org = await snapshots.GetAsync(ctx.Org, ct);
                var scopeKey = writeShared
                    ? ExternalMemoryScopeKey.ForAgent(ctx.Org.Value, ctx.Agent.Value)
                    : ExternalMemoryScopeKey.ForTurn(ctx);
                outgoing.Add(new SyncExternalMemory(
                    ctx.Org.Value,
                    scopeKey,
                    scrubbed,
                    ctx.Agent.Value,
                    ctx.Thread.Value,
                    now,
                    PersonId: ctx.Speaker.Value,
                    RoomId: ctx.Room.Value,
                    IsPrivateChat: isPrivate,
                    SharedAgentMemory: agent?.MemoryScope == AgentMemoryScope.Shared,
                    ExcludePrivateWritesFromShared: agent?.ExcludePrivateChatsFromSharedMemory == true,
                    AudienceGroupIds: [.. ExternalMemoryBankResolver.CommonGroupIds(ctx.Audience, org)],
                    DocumentId: savedMemoryId is { } mid ? ExternalMemoryDocumentId.ForNote(mid) : null));
            }

            await MartenOutboxCommit.CommitWithMessagesAsync(services, writeSession, outgoing, ct);
        }
        return saved switch
        {
            MemorySave.Saved => ToolResult.Ok("Remembered.", home),
            MemorySave.Same => ToolResult.Ok("Already remembered.", home),
            // The limit counts what the person's other agents keep too, which this one can't forget.
            MemorySave.Full => ToolResult.Fail(home.Scope.Kind == ScopeKind.Person
                ? "There are too many memories here. Forget some in Settings, Memory." : "There are too many memories here. Forget some first.", home),
            MemorySave.NotHere => ToolResult.Fail("This can't be remembered here any more.", home),
            _ => ToolResult.Fail(MemoryStore.OffRecordRefusal, home),
        };
    }

    private static string? Refusal(ToolCall call, TurnContext ctx) =>
        MemoryToolset.ByJob(ctx) ? MemoryToolset.NotInAJob
        : MemoryToolset.Text(call, "text") is not { Length: > 0 } text ? "Say what to remember in \"text\"."
        : MemoryStore.Line(text).Length > MemoryStore.MaxChars ? $"A memory can be at most {MemoryStore.MaxChars} characters."
        : null;
}

public sealed class MemorySearchTool : ITool
{
    public ToolDefinition Definition { get; } = new(MemoryTools.Search,
        "Search saved/learned memories for this chat (empty query = newest).",
        """{"type":"object","properties":{"query":{"type":"string","maxLength":200}},"additionalProperties":false}""",
        ToolEffect.Read, MemoryToolset.Timeout, Group: ToolGroups.Memory);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var query = MemoryToolset.Text(call, "query") ?? "";

        float[]? qVector = null;
        string? qKey = null;
        var offRecord = false;
        await using var q = services.GetRequiredService<IDocumentStore>().QuerySession();
        var agent = await q.LoadAsync<AgentDefinition>(ctx.Agent.Value, ct);
        if (!string.IsNullOrWhiteSpace(query))
        {
            var thread = await q.LoadAsync<ConversationThread>(ctx.Thread.Value, ct);
            offRecord = thread?.OffRecord == true
                || (await q.LoadAsync<TurnRecord>(ctx.Turn.Value, ct) is { } turn
                    && await q.LoadAsync<MessageRecord>(turn.TriggerMessageId, ct) is { OffRecord: true });
            if (!offRecord)
            {
                var embedder = services.GetRequiredService<IEmbedder>();
                var secrets = services.GetServices<IKnownSecrets>();
                (qVector, qKey) = await MemoryQueryScrubber.EmbedQueryAsync(ctx.Org.Value, query, embedder, secrets, ct);
            }
        }
        // Read org membership after awaiting the embedder so room changes during the wait take effect immediately.
        var snapshots = services.GetRequiredService<IOrgSnapshotSource>();
        var org = await snapshots.GetAsync(ctx.Org, ct);

        ExternalMemoryRecallResult? external = null;
        if (!offRecord
            && !string.IsNullOrWhiteSpace(query)
            && (VisibilityPolicy.UsableFor(ctx.Audience, Visibility.Of(MemoryStore.ScopeOf(ctx)), org)
                || AgentMemoryAccess.UsableForAudience(ctx.Audience, agent, org))
            && services.GetService<IExternalMemoryProvider>() is { } externalProvider)
        {
            var scrubbedQuery = await MemoryQueryScrubber.ScrubAsync(query, services.GetServices<IKnownSecrets>(), ct);
            if (scrubbedQuery is not null)
            {
                external = await externalProvider.RecallAsync(
                    new ExternalMemoryRecallRequest(
                        ctx.Org.Value,
                        ExternalMemoryScopeKey.ForTurn(ctx),
                        scrubbedQuery,
                        PersonId: ctx.Speaker.Value,
                        RoomId: ctx.Room.Value,
                        AgentId: ctx.Agent.Value,
                        IsPrivateChat: JobTools.InPrivateChat(ctx),
                        SharedAgentMemory: agent?.MemoryScope == AgentMemoryScope.Shared,
                        ExcludePrivateWritesFromShared: agent?.ExcludePrivateChatsFromSharedMemory == true,
                        AudienceGroupIds: ExternalMemoryBankResolver.CommonGroupIds(ctx.Audience, org)),
                    ct);
            }
        }

        var home = MemoryToolset.Home(ctx);
        if (external is { Configured: true, Succeeded: true, Mode: ExternalMemoryMode.ReplaceRecall })
        {
            if (external.Memories.Count == 0) return ToolResult.Ok("Nothing remembered about that.", home);
            var extLines = external.Memories.Select(m =>
                $"{m.ExternalId ?? "ext"}  {(m.At?.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "undated")}  {m.Text}");
            return ToolResult.Ok(string.Join("\n", extLines), home);
        }

        var learned = await services.GetRequiredService<LearnedStore>().RecallAsync(ctx, org, query, qVector, qKey, ct, includeCards: false, agent: agent);
        // Notes after the wait too, as recall reads them, so both follow the same membership.
        var notes = await MemoryToolset.Store(services).SearchAsync(ctx, query, org, ct, agent);

        var lines = notes.Select(m => $"{m.Id}  {m.At:yyyy-MM-dd}  {m.Text}")
            .Concat(learned.Memories.Select(m => $"{m.Id}  {m.At:yyyy-MM-dd}  {m.Text}"));
        if (external is { Configured: true, Succeeded: true, Memories.Count: > 0 })
        {
            lines = lines.Concat(external.Memories.Select(m =>
                $"{m.ExternalId ?? "ext"}  {(m.At?.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "undated")}  {m.Text}"));
        }

        var materialized = lines.ToList();
        if (materialized.Count == 0) return ToolResult.Ok("Nothing remembered about that.", home);
        return ToolResult.Ok(string.Join("\n", materialized), home);
    }
}

public sealed class MemoryForgetTool(TimeProvider clock) : ITool
{
    public ToolDefinition Definition { get; } = new(MemoryTools.Forget,
        "Forget one memory by id.",
        """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"],"additionalProperties":false}""",
        ToolEffect.Write, MemoryToolset.Timeout, Group: ToolGroups.Memory);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult(MemoryToolset.ByJob(ctx) ? ApprovalNeed.Fails(MemoryToolset.NotInAJob)
            : !Guid.TryParse(MemoryToolset.Text(call, "id"), out _) ? ApprovalNeed.Fails("Give the memory's id in \"id\".")
            : null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var home = MemoryToolset.Home(ctx);
        if (!Guid.TryParse(MemoryToolset.Text(call, "id"), out var id))
            return ToolResult.Fail("There is no memory with that id here.", home);

        var store = services.GetRequiredService<IDocumentStore>();
        var snapshots = services.GetRequiredService<IOrgSnapshotSource>();
        await using var session = store.LightweightSession();
        var agent = await session.LoadAsync<AgentDefinition>(ctx.Agent.Value, ct);
        var memoryStore = new MemoryStore(session, snapshots);
        if (await memoryStore.StageForgetAsync(ctx, id, ct, agent) is { } forgottenNote)
        {
            var extConfig = await session.LoadAsync<ExternalMemoryConfig>(ctx.Org.Value, ct);
            if (extConfig is { ProviderKind: not ExternalMemoryProviderKind.None })
            {
                var orgSnap = await snapshots.GetAsync(ctx.Org, ct);
                var target = ExternalMemoryBankResolver.ResolveTarget(
                    forgottenNote.OrgId,
                    forgottenNote.Scope,
                    forgottenNote.Agent,
                    ExternalMemoryBankResolver.CommonGroupIds(ctx.Audience, orgSnap));
                if (target is not null)
                {
                    await MartenOutboxCommit.CommitWithMessageAsync(
                        services,
                        session,
                        new ForgetExternalMemory(
                            forgottenNote.OrgId,
                            target.ScopeKey,
                            [ExternalMemoryDocumentId.ForNote(forgottenNote.Id)],
                            AgentId: target.AgentId,
                            PersonId: target.PersonId,
                            RoomId: target.RoomId,
                            IsPrivateChat: target.IsPrivateChat,
                            SharedAgentMemory: target.SharedAgentMemory,
                            ExcludePrivateWritesFromShared: target.ExcludePrivateWritesFromShared,
                            AudienceGroupIds: target.AudienceGroupIds),
                        ct);
                    return ToolResult.Ok("Forgotten.", home);
                }
            }
            await session.SaveChangesAsync(ct);
            return ToolResult.Ok("Forgotten.", home);
        }

        var reader = services.GetRequiredService<IConversationReader>();
        var learned = new LearnedStore(session, reader, snapshots, clock);
        var org = await snapshots.GetAsync(ctx.Org, ct);
        if (await learned.FindUsableForTurnAsync(session, ctx, org, id, ct, agent) is not { } found)
            return ToolResult.Fail("There is no memory with that id here.", home);

        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(found.ThreadId, ct);
        if (stream.Aggregate is not { Closed: false })
            return ToolResult.Fail("There is no memory with that id here.", home);

        var freshOrg = await snapshots.GetAsync(ctx.Org, ct);
        if (await learned.FindUsableForTurnAsync(session, ctx, freshOrg, id, ct, agent) is not { } current)
            return ToolResult.Fail("There is no memory with that id here.", home);

        await LearnedStore.ForgetAsync(session, current, clock.GetUtcNow(), ct);
        var learnedExtConfig = await session.LoadAsync<ExternalMemoryConfig>(current.OrgId, ct);
        if (learnedExtConfig is { ProviderKind: not ExternalMemoryProviderKind.None })
        {
            var target = ExternalMemoryBankResolver.ResolveTarget(
                current.OrgId,
                current.Home,
                current.Agent,
                ExternalMemoryBankResolver.CommonGroupIds(ctx.Audience, freshOrg));
            if (target is not null)
            {
                await MartenOutboxCommit.CommitWithMessageAsync(
                    services,
                    session,
                    new ForgetExternalMemory(
                        current.OrgId,
                        target.ScopeKey,
                        [ExternalMemoryDocumentId.ForLearned(current.Id)],
                        AgentId: target.AgentId,
                        PersonId: target.PersonId,
                        RoomId: target.RoomId,
                        IsPrivateChat: target.IsPrivateChat,
                        SharedAgentMemory: target.SharedAgentMemory,
                        ExcludePrivateWritesFromShared: target.ExcludePrivateWritesFromShared,
                        AudienceGroupIds: target.AudienceGroupIds),
                    ct);
                return ToolResult.Ok("Forgotten.", home);
            }
        }
        await session.SaveChangesAsync(ct);
        return ToolResult.Ok("Forgotten.", home);
    }
}
