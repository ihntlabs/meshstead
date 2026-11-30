using System.Text.Json;
using Marten;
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

    /// <summary>The boolean argument <paramref name="name"/>; false when the arguments hold no <c>true</c>.</summary>
    public static bool Flag(ToolCall call, string name)
    {
        try
        {
            using var args = JsonDocument.Parse(call.ArgumentsJson);
            return args.RootElement.ValueKind == JsonValueKind.Object && args.RootElement.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>A change to memory after the turn read something from outside is the speaker's to allow: a page must not write it.</summary>
    public static ApprovalNeed? AfterOutside(TurnContext ctx, IServiceProvider services, string reason) =>
        services.GetRequiredService<ToolCallScope>().ReadOutside ? new ApprovalNeed(reason, Scope.Person(ctx.Speaker)) : null;

    /// <summary>A scheduled job reads memory and never changes it.</summary>
    public static bool ByJob(TurnContext ctx) => Initiators.ByJob(ctx.InitiatedBy);

    public const string NotInAJob = "A scheduled job can't change what is remembered.";
}

public sealed class MemorySaveTool(TimeProvider clock) : ITool
{

    public ToolDefinition Definition { get; } = new(MemoryTools.Save,
        "Remember one lasting fact or preference for later conversations, in one short sentence that names who it is about. In a private chat it is "
        + "kept for that person and this agent; in a shared room, for the room. Not for passwords or keys, and not for what only matters now.",
        """{"type":"object","properties":{"text":{"type":"string","maxLength":500,"description":"The fact, as one sentence."},"basic":{"type":"boolean","description":"""
        + JsonSerializer.Serialize(MemoryStore.BasicRule) + """}},"required":["text"],"additionalProperties":false}""",
        ToolEffect.Write, MemoryToolset.Timeout, Group: ToolGroups.Memory);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult(Refusal(call, ctx) is { } refusal ? ApprovalNeed.Fails(refusal)
            : MemoryToolset.AfterOutside(ctx, services, $"Remember this? “{MemoryStore.Line(MemoryToolset.Text(call, "text")!)}”"));

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var home = MemoryToolset.Home(ctx);
        var scope = services.GetRequiredService<ToolCallScope>();
        var saved = await MemoryToolset.Store(services).SaveAsync(ctx, MemoryToolset.Text(call, "text")!, MemoryToolset.Flag(call, "basic"), scope.SourceTags, scope.ReadPrivate, clock.GetUtcNow(), ct);
        // The chat's line for it: after the save has committed, so a page that re-reads finds it.
        if (saved == MemorySave.Saved)
            await services.GetRequiredService<IMessageBus>().PublishAsync(new MemoryAdded(ctx.Room.Value, ctx.Thread.Value));
        return saved switch
        {
            MemorySave.Saved => ToolResult.Ok("Remembered.", home),
            MemorySave.Same => ToolResult.Ok("Already remembered.", home),
            // The limit counts what the person's other agents keep too, which this one can't forget.
            MemorySave.Full => ToolResult.Fail(home.Scope.Kind == ScopeKind.Person
                ? "There are too many memories here. Forget some in Settings, Memory." : "There are too many memories here. Forget some first.", home),
            MemorySave.NotHere => ToolResult.Fail("This can't be remembered here any more.", home),
            MemorySave.OffRecord => ToolResult.Fail(MemoryStore.OffRecordRefusal, home),
            _ => ToolResult.Fail("This reply read something private, so it can't be remembered for the whole room.", home),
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
        "Search what was remembered for this conversation's person or room (notes saved explicitly and facts learned from chats). Leave query empty for the newest.",
        """{"type":"object","properties":{"query":{"type":"string","maxLength":200,"description":"Words to look for."}},"additionalProperties":false}""",
        ToolEffect.Read, MemoryToolset.Timeout, Group: ToolGroups.Memory);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var query = MemoryToolset.Text(call, "query") ?? "";

        float[]? qVector = null;
        string? qKey = null;
        if (!string.IsNullOrWhiteSpace(query))
        {
            await using var q = services.GetRequiredService<IDocumentStore>().QuerySession();
            var thread = await q.LoadAsync<ConversationThread>(ctx.Thread.Value, ct);
            var offRecord = thread?.OffRecord == true
                || (await q.LoadAsync<TurnRecord>(ctx.Turn.Value, ct) is { } turn
                    && await q.LoadAsync<MessageRecord>(turn.TriggerMessageId, ct) is { OffRecord: true });
            if (!offRecord)
            {
                var embedder = services.GetRequiredService<IEmbedder>();
                var secrets = services.GetServices<IKnownSecrets>();
                (qVector, qKey) = await MemoryQueryScrubber.EmbedQueryAsync(query, embedder, secrets, ct);
            }
        }
        // Read org membership after awaiting the embedder so room changes during the wait take effect immediately.
        var snapshots = services.GetRequiredService<IOrgSnapshotSource>();
        var org = await snapshots.GetAsync(ctx.Org, ct);
        var learned = await services.GetRequiredService<LearnedStore>().RecallAsync(ctx, org, query, qVector, qKey, ct, includeCards: false);
        // Notes after the wait too, as recall reads them, so both follow the same membership.
        var notes = await MemoryToolset.Store(services).SearchAsync(ctx, query, org, ct);

        // A result holding a person's own memory, found in a shared room, is that person's alone: kept in the room's history,
        // a later member would read it.
        // A basic memory of a person present does not narrow it: theirs to have said anywhere they are.
        var home = notes.Any(m => !MemoryStore.IsBasicFor(m, ctx, org) && LearnedStore.Narrows(m.Scope, ctx, org.MemoryReachEveryone))
            || learned.Memories.Any(m => LearnedStore.Narrows(m, ctx, org))
            ? Visibility.Of(Scope.Person(ctx.Speaker))
            : MemoryToolset.Home(ctx);
        if (notes.Count == 0 && learned.Memories.Count == 0) return ToolResult.Ok("Nothing remembered about that.", home);

        var lines = notes.Select(m => $"{m.Id}  {m.At:yyyy-MM-dd}  {m.Text}")
            .Concat(learned.Memories.Select(m => $"{m.Id}  {m.At:yyyy-MM-dd}  {m.Text}"));
        return ToolResult.Ok(string.Join("\n", lines),
            home with { Tags = notes.SelectMany(m => m.Tags).ToHashSet(StringComparer.Ordinal) });
    }
}

public sealed class MemoryForgetTool(TimeProvider clock) : ITool
{
    public ToolDefinition Definition { get; } = new(MemoryTools.Forget,
        "Forget one memory, by the id memory_search shows.",
        """{"type":"object","properties":{"id":{"type":"string","description":"The memory's id."}},"required":["id"],"additionalProperties":false}""",
        ToolEffect.Write, MemoryToolset.Timeout, Group: ToolGroups.Memory);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult(MemoryToolset.ByJob(ctx) ? ApprovalNeed.Fails(MemoryToolset.NotInAJob)
            : !Guid.TryParse(MemoryToolset.Text(call, "id"), out _) ? ApprovalNeed.Fails("Give the memory's id in \"id\".")
            : MemoryToolset.AfterOutside(ctx, services, "Forget one thing that was remembered?"));

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var home = MemoryToolset.Home(ctx);
        if (!Guid.TryParse(MemoryToolset.Text(call, "id"), out var id))
            return ToolResult.Fail("There is no memory with that id here.", home);

        if (await MemoryToolset.Store(services).ForgetAsync(ctx, id, ct))
            return ToolResult.Ok("Forgotten.", home);

        var store = services.GetRequiredService<IDocumentStore>();
        var snapshots = services.GetRequiredService<IOrgSnapshotSource>();
        var reader = services.GetRequiredService<IConversationReader>();
        await using var session = store.LightweightSession();
        var learned = new LearnedStore(session, reader, snapshots, clock);
        var org = await snapshots.GetAsync(ctx.Org, ct);
        if (await learned.FindUsableForTurnAsync(session, ctx, org, id, ct) is not { } found)
            return ToolResult.Fail("There is no memory with that id here.", home);

        if (found.KnownTo is null)
        {
            var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(found.ThreadId, ct);
            if (stream.Aggregate is not { Closed: false })
                return ToolResult.Fail("There is no memory with that id here.", home);
        }

        var freshOrg = await snapshots.GetAsync(ctx.Org, ct);
        if (await learned.FindUsableForTurnAsync(session, ctx, freshOrg, id, ct) is not { } current)
            return ToolResult.Fail("There is no memory with that id here.", home);

        await LearnedStore.ForgetAsync(session, current, clock.GetUtcNow(), ct);
        await session.SaveChangesAsync(ct);
        return ToolResult.Ok("Forgotten.", home);
    }
}
