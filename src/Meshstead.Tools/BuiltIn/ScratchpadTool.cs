using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// <c>scratchpad</c>: lightweight per-turn working notes and structured live checklist
/// (<c>read</c>, <c>set</c>, <c>append</c>, <c>clear</c>, <c>set_tasks</c>, <c>add_task</c>,
/// <c>update_task</c>, <c>remove_task</c>, <c>clear_tasks</c>) that stay pinned in context
/// across tool-output pruning and persist active checklist items across thread compaction.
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
              "enum": ["read", "set", "append", "clear", "set_tasks", "add_task", "update_task", "remove_task", "clear_tasks"],
              "description": "Operation: 'set' replaces notes and/or tasks, 'append' adds to notes, 'read' returns current notes and checklist, 'clear' empties both; 'set_tasks' replaces the structured checklist, 'add_task' appends task(s), 'update_task' updates a task's status or title by id, 'remove_task' removes a task by id, 'clear_tasks' clears only checklist tasks. Defaults to 'set' when notes or tasks is given, 'update_task' when id + status/title is given, 'add_task' when title is given, else 'read'."
            },
            "notes": {
              "type": "string",
              "maxLength": {{TurnScratchpad.MaxChars}},
              "description": "Free-form working notes for 'set' or 'append'."
            },
            "tasks": {
              "type": "array",
              "maxItems": {{TurnScratchpad.MaxTasks}},
              "description": "Structured checklist items for 'set', 'set_tasks', or 'add_task'.",
              "items": {
                "type": "object",
                "properties": {
                  "id": {
                    "type": "string",
                    "maxLength": {{TurnScratchpad.MaxTaskIdChars}},
                    "description": "Optional short unique task id (auto-assigned if omitted)."
                  },
                  "title": {
                    "type": "string",
                    "maxLength": {{TurnScratchpad.MaxTaskTitleChars}},
                    "description": "Short task description shown live to the user."
                  },
                  "status": {
                    "type": "string",
                    "enum": ["pending", "in_progress", "done"],
                    "description": "Task progress state (defaults to 'pending')."
                  }
                },
                "required": ["title"],
                "additionalProperties": false
              }
            },
            "id": {
              "type": "string",
              "maxLength": {{TurnScratchpad.MaxTaskIdChars}},
              "description": "Task id for 'update_task', 'remove_task', or optional explicit id for 'add_task'."
            },
            "title": {
              "type": "string",
              "maxLength": {{TurnScratchpad.MaxTaskTitleChars}},
              "description": "Task title for 'add_task' or 'update_task'."
            },
            "status": {
              "type": "string",
              "enum": ["pending", "in_progress", "done"],
              "description": "Task status for 'add_task' or 'update_task'."
            }
          },
          "additionalProperties": false
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Keep temporary working notes and a live structured task checklist for this turn (read, set, append, clear, set_tasks, add_task, update_task, remove_task, clear_tasks). Structured tasks render as a live progress card for the user and survive thread compaction; notes stay pinned across tool-output pruning without saving to long-term memory.",
        Schema,
        ToolEffect.Read,
        TimeSpan.FromSeconds(10),
        Group: ToolGroups.Basics);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = Visibility.Of(Scope.Room(ctx.Room));
        if (!TurnScratchpad.TryParseStructuredCall(call.ArgumentsJson, out var parsed))
            return ToolResult.Fail("Scratchpad arguments were not a valid JSON object.", vis);

        var current = await LoadCurrentStateAsync(parsed.Action, ctx, services, ct);
        var (updated, error) = TurnScratchpad.Apply(current, parsed);
        if (error is not null)
            return ToolResult.Fail(error, vis);

        var formatted = TurnScratchpad.FormatForPrompt(updated);
        return parsed.Action switch
        {
            "read" => ToolResult.Ok(formatted ?? "(scratchpad is empty)", vis),
            "clear" => ToolResult.Ok("Scratchpad cleared.", vis),
            "clear_tasks" => ToolResult.Ok("Checklist cleared.", vis),
            _ when formatted is null => ToolResult.Ok("Scratchpad updated (empty).", vis),
            _ => ToolResult.Ok($"Scratchpad saved ({formatted.Length} chars):\n{formatted}", vis),
        };
    }

    private static async Task<TurnScratchpadState> LoadCurrentStateAsync(string action, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        // Pure full-clear needs no prior state.
        if (action == "clear")
            return TurnScratchpadState.Empty;

        string? currentNotes = null;
        IReadOnlyList<ChecklistItem>? authoritativeTasks = null;
        IReadOnlyList<ChecklistItem>? summaryTasks = null;
        IReadOnlyList<ChecklistItem>? stepTasks = null;

        async Task ReadAuthoritativeAsync(IQuerySession q)
        {
            var turn = await q.LoadAsync<TurnRecord>(ctx.Turn.Value, ct);
            if (turn is { ChecklistTouched: true })
            {
                authoritativeTasks = turn.Checklist;
                return;
            }
            var thread = await q.LoadAsync<ConversationThread>(ctx.Thread.Value, ct);
            if (thread is not null
                && thread.ActiveChecklists.TryGetValue(ctx.Agent.Value, out var existing)
                && existing.UsableFor(ctx.Audience))
                authoritativeTasks = existing.Tasks;
        }

        if (services.GetService<IQuerySession>() is { } querySession)
        {
            await ReadAuthoritativeAsync(querySession);
        }
        else if (services.GetService<IDocumentStore>() is { } store)
        {
            await using var q = store.QuerySession();
            await ReadAuthoritativeAsync(q);
        }

        if (services.GetService<IConversationReader>() is { } reader
            && services.GetService<IOrgSnapshotSource>() is { } snapshots)
        {
            var org = await snapshots.GetAsync(ctx.Org, ct);
            var context = await reader.ReadContextAsync(ctx.Thread, ctx.Audience, org, ct, liveTurn: ctx.Turn);
            summaryTasks = context.Summary?.ActiveChecklist;
            var seed = summaryTasks is { Count: > 0 } ? new TurnScratchpadState(null, summaryTasks) : null;
            var replayed = TurnScratchpad.StateFromSteps(context.Steps.Where(s => s.TurnId == ctx.Turn.Value), seed);
            currentNotes = replayed.Notes;
            stepTasks = replayed.Tasks;
        }

        var tasks = authoritativeTasks ?? stepTasks ?? summaryTasks ?? [];
        return new TurnScratchpadState(currentNotes, tasks);
    }
}
