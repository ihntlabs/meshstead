using System.Text.Json;
using Meshstead.Memories;
using Microsoft.Extensions.DependencyInjection;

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
        """{"type":"object","properties":{"text":{"type":"string","maxLength":500,"description":"The fact, as one sentence."}},"required":["text"],"additionalProperties":false}""",
        ToolEffect.Write, MemoryToolset.Timeout, Group: ToolGroups.Memory);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult(Refusal(call, ctx) is { } refusal ? ApprovalNeed.Fails(refusal)
            : MemoryToolset.AfterOutside(ctx, services, $"Remember this? “{MemoryStore.Line(MemoryToolset.Text(call, "text")!)}”"));

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var home = MemoryToolset.Home(ctx);
        var scope = services.GetRequiredService<ToolCallScope>();
        var saved = await MemoryToolset.Store(services).SaveAsync(ctx, MemoryToolset.Text(call, "text")!, scope.SourceTags, scope.ReadPrivate, clock.GetUtcNow(), ct);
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
        "Search what was remembered for this conversation's person or room. Finds memories that hold every word given; leave query empty for the newest.",
        """{"type":"object","properties":{"query":{"type":"string","maxLength":200,"description":"Words to look for."}},"additionalProperties":false}""",
        ToolEffect.Read, MemoryToolset.Timeout, Group: ToolGroups.Memory);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var found = await MemoryToolset.Store(services).SearchAsync(ctx, MemoryToolset.Text(call, "query") ?? "", ct);
        var home = MemoryToolset.Home(ctx);
        if (found.Count == 0) return ToolResult.Ok("Nothing remembered about that.", home);
        return ToolResult.Ok(string.Join("\n", found.Select(m => $"{m.Id}  {m.At:yyyy-MM-dd}  {m.Text}")),
            home with { Tags = found.SelectMany(m => m.Tags).ToHashSet(StringComparer.Ordinal) });
    }
}

public sealed class MemoryForgetTool : ITool
{
    public ToolDefinition Definition { get; } = new(MemoryTools.Forget,
        "Forget one memory, by the id memory_search shows.",
        """{"type":"object","properties":{"id":{"type":"string","description":"The memory's id."}},"required":["id"],"additionalProperties":false}""",
        ToolEffect.Write, MemoryToolset.Timeout, Group: ToolGroups.Memory);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult(MemoryToolset.ByJob(ctx) ? ApprovalNeed.Fails(MemoryToolset.NotInAJob)
            : !Guid.TryParse(MemoryToolset.Text(call, "id"), out _) ? ApprovalNeed.Fails("Give the memory's id in \"id\".")
            : MemoryToolset.AfterOutside(ctx, services, "Forget one thing that was remembered?"));

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Guid.TryParse(MemoryToolset.Text(call, "id"), out var id) && await MemoryToolset.Store(services).ForgetAsync(ctx, id, ct)
            ? ToolResult.Ok("Forgotten.", MemoryToolset.Home(ctx))
            : ToolResult.Fail("There is no memory with that id here.", MemoryToolset.Home(ctx));
}
