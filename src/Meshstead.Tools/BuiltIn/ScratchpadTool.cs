using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// <c>scratchpad</c>: lightweight per-turn working notes (read, set, append, clear) that stay pinned in context
/// across tool-output pruning without writing to long-term memory.
/// </summary>
public sealed class ScratchpadTool : ITool
{
    public const string Name = TurnScratchpad.ToolName;

    private static readonly string Schema = $$"""
        {
          "type": "object",
          "properties": {
            "action": {
              "type": "string",
              "enum": ["read", "set", "append", "clear"],
              "description": "Operation: 'set' replaces notes, 'append' adds to existing notes, 'read' returns current notes, 'clear' empties them. Defaults to 'set' when notes is given, else 'read'."
            },
            "notes": {
              "type": "string",
              "maxLength": {{TurnScratchpad.MaxChars}},
              "description": "Working notes or checklist text for 'set' or 'append'."
            }
          },
          "additionalProperties": false
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Keep temporary working notes or a step-by-step checklist for this turn (read, set, append, clear). Stays visible even if older tool outputs are pruned; does not save to long-term memory.",
        Schema,
        ToolEffect.Read,
        TimeSpan.FromSeconds(10),
        Group: ToolGroups.Basics);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = Visibility.Of(Scope.Room(ctx.Room));
        if (!TurnScratchpad.TryParseCall(call.ArgumentsJson, out var action, out var notes))
            return ToolResult.Fail("Scratchpad arguments were not a valid JSON object.", vis);

        string? current = null;
        if (action is "read" or "append"
            && services.GetService<IConversationReader>() is { } reader
            && services.GetService<IOrgSnapshotSource>() is { } snapshots)
        {
            var org = await snapshots.GetAsync(ctx.Org, ct);
            var context = await reader.ReadContextAsync(ctx.Thread, ctx.Audience, org, ct, liveTurn: ctx.Turn);
            current = TurnScratchpad.FromSteps(context.Steps.Where(s => s.TurnId == ctx.Turn.Value));
        }

        var (updated, error) = TurnScratchpad.Apply(current, action, notes);
        if (error is not null)
            return ToolResult.Fail(error, vis);

        return action switch
        {
            "read" => ToolResult.Ok(updated ?? "(scratchpad is empty)", vis),
            "clear" => ToolResult.Ok("Scratchpad cleared.", vis),
            _ => ToolResult.Ok($"Scratchpad saved ({updated!.Length} chars):\n{updated}", vis),
        };
    }
}
