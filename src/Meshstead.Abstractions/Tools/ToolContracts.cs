namespace Meshstead.Tools;

/// <summary>What a tool does to the world. Destructive tools always ask first.</summary>
public enum ToolEffect { Read, Write, Destructive }

public enum ToolOutcome { Succeeded, Failed, Refused, Denied }

/// <summary>A tool as the model sees it. <see cref="ParametersSchema"/> is a JSON Schema object, as text.</summary>
public sealed record ToolDefinition(string Name, string Description, string ParametersSchema, ToolEffect Effect, TimeSpan Timeout);

/// <summary>One call the model asked for. <see cref="CallId"/> is the provider's id for it, unique within a turn.</summary>
public sealed record ToolCall(string CallId, string Tool, string ArgumentsJson);

/// <summary>What a tool returned, and who may see it.</summary>
public sealed record ToolResult(ToolOutcome Outcome, string Content, Visibility Visibility)
{
    public static ToolResult Ok(string content, Visibility visibility) => new(ToolOutcome.Succeeded, content, visibility);
    public static ToolResult Fail(string message, Visibility visibility) => new(ToolOutcome.Failed, message, visibility);
}

/// <summary>
/// Why a call must be approved before it runs, and what it acts on. <see cref="Target"/> is the scope of
/// the stored resource the call changes, resolved by the tool itself; who may approve follows from it.
/// </summary>
public sealed record ApprovalNeed(string Reason, Scope Target);

public interface ITool
{
    ToolDefinition Definition { get; }

    /// <summary>
    /// Null when this call needs no approval. Asked before the call runs, with the same arguments.
    /// <paramref name="services"/> is the scope of the message being handled; a tool keeps no scoped service itself.
    /// </summary>
    Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct);

    Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct);
}

public interface IToolCatalog
{
    /// <summary>Every registered tool, ordered by name (ordinal).</summary>
    IReadOnlyList<ToolDefinition> All { get; }

    /// <summary>The registered tools among <paramref name="names"/>, ordered by name (ordinal). Unknown names are skipped.</summary>
    IReadOnlyList<ToolDefinition> For(IEnumerable<string> names);
}
