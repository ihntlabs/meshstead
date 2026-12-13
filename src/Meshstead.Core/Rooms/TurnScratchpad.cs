using System.Globalization;
using System.Text;
using System.Text.Json;
using Meshstead.Tools;

namespace Meshstead.Rooms;

/// <summary>Allowed statuses for structured checklist items in <see cref="TurnScratchpad"/>.</summary>
public static class ChecklistStatus
{
    public const string Pending = "pending";
    public const string InProgress = "in_progress";
    public const string Done = "done";

    public static bool IsValid(string? value) =>
        value is Pending or InProgress or Done;

    /// <summary>Normalizes common status spellings to <see cref="Pending"/>, <see cref="InProgress"/>, or <see cref="Done"/>; null when unrecognized.</summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = value.Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        return normalized switch
        {
            "pending" or "todo" => Pending,
            "in_progress" or "inprogress" or "active" or "working" => InProgress,
            "done" or "completed" or "complete" => Done,
            _ => null,
        };
    }
}

/// <summary>One structured task item tracked inside a turn's live checklist.</summary>
public sealed record ChecklistItem(string Id, string Title, string Status = ChecklistStatus.Pending);

/// <summary>
/// Audience-bound active checklist persisted on a <see cref="ConversationThread"/>.
/// Readable only by an audience that is a non-empty subset of <see cref="Audience"/> (fail-closed on empty/null),
/// matching <see cref="MartenConversationReader"/>'s summary visibility rule.
/// </summary>
public sealed record ActiveChecklist(List<Guid> Audience, List<ChecklistItem> Tasks)
{
    public bool UsableFor(IReadOnlySet<PersonId> audience) =>
        audience.Count > 0 && Audience.Count > 0 && audience.All(p => Audience.Contains(p.Value));

    public bool UsableFor(IReadOnlyCollection<Guid>? turnAudience) =>
        turnAudience is { Count: > 0 } && Audience.Count > 0 && turnAudience.All(Audience.Contains);
}

/// <summary>Unvalidated task input parsed from a <c>scratchpad</c> tool call.</summary>
public sealed record ChecklistItemInput(string? Id, string? Title, string? Status);

/// <summary>Parsed arguments of a <c>scratchpad</c> tool call, covering both free-form notes and structured tasks.</summary>
public sealed record ScratchpadCall(
    string Action,
    string? Notes = null,
    IReadOnlyList<ChecklistItemInput>? Tasks = null,
    string? TaskId = null,
    string? Title = null,
    string? Status = null);

/// <summary>Combined working-notes and structured-checklist state for a turn.</summary>
public sealed record TurnScratchpadState(string? Notes, IReadOnlyList<ChecklistItem> Tasks)
{
    public static readonly TurnScratchpadState Empty = new(null, []);

    public bool IsEmpty => string.IsNullOrWhiteSpace(Notes) && Tasks.Count == 0;
}

/// <summary>
/// Lightweight per-turn working-notes scratchpad and structured task checklist reconstructed from a turn's completed
/// <c>scratchpad</c> tool calls (and seeded with any checklist persisted across thread compaction).
/// Keeps intermediate plans, checklists, and working state out of long-term memory and intact across tool-output pruning.
/// </summary>
public static class TurnScratchpad
{
    public const string ToolName = "scratchpad";
    public const int MaxChars = 4_000;
    public const int MaxTasks = 50;
    public const int MaxTaskIdChars = 64;
    public const int MaxTaskTitleChars = 240;

    /// <summary>
    /// Reconstructs the active scratchpad text (structured checklist and/or free-form notes) for a turn from its completed
    /// steps in chronological order, or null when empty / cleared.
    /// </summary>
    public static string? FromSteps(IEnumerable<TurnStepRecord> turnSteps) =>
        FormatForPrompt(StateFromSteps(turnSteps));

    /// <summary>
    /// Reconstructs the structured scratchpad state for a turn from its completed steps in chronological order,
    /// optionally seeded with state persisted across an earlier turn or compaction.
    /// </summary>
    public static TurnScratchpadState StateFromSteps(IEnumerable<TurnStepRecord> turnSteps, TurnScratchpadState? seed = null)
    {
        var current = seed ?? TurnScratchpadState.Empty;
        foreach (var step in turnSteps.OrderBy(s => s.Step))
        {
            foreach (var call in step.Calls)
            {
                if (!string.Equals(call.Tool, ToolName, StringComparison.Ordinal)
                    || call.State != StepCallState.Done
                    || call.Outcome != ToolOutcome.Succeeded
                    || call.Withheld)
                    continue;

                if (!TryParseStructuredCall(call.ArgumentsJson, out var parsed))
                    continue;

                var (next, error) = Apply(current, parsed);
                if (error is null)
                    current = next;
            }
        }
        return new TurnScratchpadState(
            string.IsNullOrWhiteSpace(current.Notes) ? null : current.Notes,
            current.Tasks);
    }

    /// <summary>Backward-compatible free-form notes transition helper.</summary>
    public static (string? Notes, string? Error) Apply(string? current, string action, string? notes)
    {
        var (state, error) = Apply(new TurnScratchpadState(current, []), new ScratchpadCall(action, Notes: notes));
        return (state.Notes, error);
    }

    /// <summary>Applies a parsed <c>scratchpad</c> call to the current notes + checklist state.</summary>
    public static (TurnScratchpadState State, string? Error) Apply(TurnScratchpadState? current, ScratchpadCall call)
    {
        var state = current ?? TurnScratchpadState.Empty;
        var currentNotes = string.IsNullOrWhiteSpace(state.Notes) ? null : state.Notes;
        var currentTasks = state.Tasks ?? [];
        var normalizedState = new TurnScratchpadState(currentNotes, currentTasks);

        switch (call.Action)
        {
            case "read":
                return (normalizedState, null);

            case "clear":
                return (TurnScratchpadState.Empty, null);

            case "clear_tasks":
                return (new TurnScratchpadState(currentNotes, []), null);

            case "set" or "write":
            {
                if (call.Notes is null && call.Tasks is null)
                    return (normalizedState, "Provide non-empty \"notes\" or \"tasks\" for \"set\" (or use action \"clear\").");

                var nextNotes = currentNotes;
                if (call.Notes is not null)
                {
                    var trimmed = call.Notes.Trim();
                    if (trimmed.Length == 0)
                    {
                        if (call.Tasks is null)
                            return (normalizedState, "Provide non-empty \"notes\" for \"set\" (or use action \"clear\").");
                        nextNotes = null;
                    }
                    else if (trimmed.Length > MaxChars)
                    {
                        return (normalizedState, $"Scratchpad notes must be at most {MaxChars} characters (got {trimmed.Length}).");
                    }
                    else
                    {
                        nextNotes = trimmed;
                    }
                }

                var nextTasks = currentTasks;
                if (call.Tasks is not null)
                {
                    var (built, tasksError) = BuildTaskList(call.Tasks);
                    if (tasksError is not null)
                        return (normalizedState, tasksError);
                    nextTasks = built;
                }

                return (new TurnScratchpadState(nextNotes, nextTasks), null);
            }

            case "append":
            {
                var addition = call.Notes?.Trim() ?? "";
                if (addition.Length == 0)
                    return (normalizedState, "Provide non-empty \"notes\" for \"append\".");
                var combined = currentNotes is null ? addition : currentNotes + "\n" + addition;
                if (combined.Length > MaxChars)
                    return (normalizedState, $"Combined scratchpad notes would exceed {MaxChars} characters ({combined.Length}). Use \"set\" to condense them.");
                return (new TurnScratchpadState(combined, currentTasks), null);
            }

            case "set_tasks":
            {
                if (call.Tasks is null)
                    return (normalizedState, "Provide a \"tasks\" array for \"set_tasks\" (use [] or \"clear_tasks\" to empty it).");
                var (built, tasksError) = BuildTaskList(call.Tasks);
                if (tasksError is not null)
                    return (normalizedState, tasksError);
                return (new TurnScratchpadState(currentNotes, built), null);
            }

            case "add_task":
            {
                IReadOnlyList<ChecklistItemInput> additions = call.Tasks is { Count: > 0 }
                    ? call.Tasks
                    : [new ChecklistItemInput(call.TaskId, call.Title, call.Status)];

                var list = currentTasks.ToList();
                var usedIds = new HashSet<string>(list.Select(t => t.Id), StringComparer.OrdinalIgnoreCase);

                foreach (var item in additions)
                {
                    if (list.Count >= MaxTasks)
                        return (normalizedState, $"Checklist can hold at most {MaxTasks} tasks.");

                    var (validated, err) = ValidateTaskInput(item, usedIds);
                    if (err is not null)
                        return (normalizedState, err);

                    usedIds.Add(validated!.Id);
                    list.Add(validated);
                }

                return (new TurnScratchpadState(currentNotes, list), null);
            }

            case "update_task":
            {
                var taskId = call.TaskId?.Trim();
                if (string.IsNullOrEmpty(taskId))
                    return (normalizedState, "Provide \"id\" for \"update_task\".");

                var index = FindTaskIndex(currentTasks, taskId);
                if (index < 0)
                    return (normalizedState, $"No checklist task with id \"{taskId}\".");

                if (call.Title is null && call.Status is null)
                    return (normalizedState, "Provide \"status\" and/or \"title\" for \"update_task\".");

                var existing = currentTasks[index];
                var nextTitle = existing.Title;
                if (call.Title is not null)
                {
                    var trimmedTitle = call.Title.Trim();
                    if (trimmedTitle.Length == 0)
                        return (normalizedState, "Task \"title\" must be non-empty.");
                    if (trimmedTitle.Length > MaxTaskTitleChars)
                        return (normalizedState, $"Task \"title\" must be at most {MaxTaskTitleChars} characters (got {trimmedTitle.Length}).");
                    nextTitle = trimmedTitle;
                }

                var nextStatus = existing.Status;
                if (call.Status is not null)
                {
                    var normalizedStatus = ChecklistStatus.Normalize(call.Status);
                    if (normalizedStatus is null)
                        return (normalizedState, $"Invalid task status \"{call.Status}\". Use pending, in_progress, or done.");
                    nextStatus = normalizedStatus;
                }

                var updated = currentTasks.ToList();
                updated[index] = existing with { Title = nextTitle, Status = nextStatus };
                return (new TurnScratchpadState(currentNotes, updated), null);
            }

            case "remove_task":
            {
                var taskId = call.TaskId?.Trim();
                if (string.IsNullOrEmpty(taskId))
                    return (normalizedState, "Provide \"id\" for \"remove_task\".");

                var index = FindTaskIndex(currentTasks, taskId);
                if (index < 0)
                    return (normalizedState, $"No checklist task with id \"{taskId}\".");

                var updated = currentTasks.ToList();
                updated.RemoveAt(index);
                return (new TurnScratchpadState(currentNotes, updated), null);
            }

            default:
                return (normalizedState, $"Unknown scratchpad action \"{call.Action}\". Use read, set, append, clear, set_tasks, add_task, update_task, remove_task, or clear_tasks.");
        }
    }

    /// <summary>Backward-compatible argument parser extracting action and free-form notes.</summary>
    public static bool TryParseCall(string? json, out string action, out string? notes)
    {
        if (!TryParseStructuredCall(json, out var parsed))
        {
            action = "read";
            notes = null;
            return false;
        }
        action = parsed.Action;
        notes = parsed.Notes;
        return true;
    }

    /// <summary>Parses a <c>scratchpad</c> tool call JSON object into a structured <see cref="ScratchpadCall"/>.</summary>
    public static bool TryParseStructuredCall(string? json, out ScratchpadCall call)
    {
        call = new ScratchpadCall("read");
        if (string.IsNullOrWhiteSpace(json)) return true;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;

            var root = doc.RootElement;
            string? notes = null;
            if (root.TryGetProperty("notes", out var nEl))
            {
                if (nEl.ValueKind == JsonValueKind.String)
                    notes = nEl.GetString();
                else if (nEl.ValueKind != JsonValueKind.Null)
                    return false;
            }

            List<ChecklistItemInput>? tasks = null;
            if (root.TryGetProperty("tasks", out var tEl))
            {
                if (tEl.ValueKind == JsonValueKind.Array)
                {
                    tasks = [];
                    foreach (var itemEl in tEl.EnumerateArray())
                    {
                        if (itemEl.ValueKind != JsonValueKind.Object)
                            return false;
                        var itemId = ReadOptionalId(itemEl, "id");
                        var itemTitle = itemEl.TryGetProperty("title", out var itEl) && itEl.ValueKind == JsonValueKind.String
                            ? itEl.GetString()
                            : null;
                        var itemStatus = itemEl.TryGetProperty("status", out var isEl) && isEl.ValueKind == JsonValueKind.String
                            ? isEl.GetString()
                            : null;
                        tasks.Add(new ChecklistItemInput(itemId, itemTitle, itemStatus));
                    }
                }
                else if (tEl.ValueKind != JsonValueKind.Null)
                {
                    return false;
                }
            }

            var taskId = ReadOptionalId(root, "id") ?? ReadOptionalId(root, "task_id") ?? ReadOptionalId(root, "taskId");
            var title = root.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String
                ? titleEl.GetString()
                : null;
            var status = root.TryGetProperty("status", out var statusEl) && statusEl.ValueKind == JsonValueKind.String
                ? statusEl.GetString()
                : null;

            string action;
            if (root.TryGetProperty("action", out var aEl) && aEl.ValueKind == JsonValueKind.String)
            {
                action = aEl.GetString()!.Trim().ToLowerInvariant().Replace('-', '_');
            }
            else if (notes is not null || tasks is not null)
            {
                action = "set";
            }
            else if (taskId is not null && (status is not null || title is not null))
            {
                action = "update_task";
            }
            else if (title is not null)
            {
                action = "add_task";
            }
            else
            {
                action = "read";
            }

            call = new ScratchpadCall(action, notes, tasks, taskId, title, status);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>True when two task lists have identical items (id, title, status) in the same order.</summary>
    public static bool TasksEqual(IReadOnlyList<ChecklistItem>? a, IReadOnlyList<ChecklistItem>? b)
    {
        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA != countB) return false;
        for (var i = 0; i < countA; i++)
        {
            var left = a![i];
            var right = b![i];
            if (!string.Equals(left.Id, right.Id, StringComparison.Ordinal)
                || !string.Equals(left.Title, right.Title, StringComparison.Ordinal)
                || !string.Equals(left.Status, right.Status, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <summary>Formats a checklist for prompt tail injection or compaction input; null when empty.</summary>
    public static string? FormatChecklist(IReadOnlyList<ChecklistItem>? tasks)
    {
        if (tasks is not { Count: > 0 }) return null;
        var doneCount = tasks.Count(t => t.Status == ChecklistStatus.Done);
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"Checklist ({doneCount}/{tasks.Count} done):");
        foreach (var task in tasks)
        {
            var mark = task.Status switch
            {
                ChecklistStatus.Done => "[x]",
                ChecklistStatus.InProgress => "[~]",
                _ => "[ ]",
            };
            sb.Append('\n').Append("- ").Append(mark).Append(" (").Append(task.Id).Append(") ").Append(task.Title);
        }
        return sb.ToString();
    }

    /// <summary>Formats combined scratchpad state for prompt injection. Returns raw notes unchanged when no structured tasks exist.</summary>
    public static string? FormatForPrompt(TurnScratchpadState state)
    {
        var notes = string.IsNullOrWhiteSpace(state.Notes) ? null : state.Notes;
        var checklist = FormatChecklist(state.Tasks);
        if (checklist is null) return notes;
        if (notes is null) return checklist;
        return checklist + "\n\n" + notes;
    }

    private static (List<ChecklistItem> Tasks, string? Error) BuildTaskList(IReadOnlyList<ChecklistItemInput> inputs)
    {
        if (inputs.Count > MaxTasks)
            return ([], $"Checklist can hold at most {MaxTasks} tasks (got {inputs.Count}).");

        var result = new List<ChecklistItem>(inputs.Count);
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var input in inputs)
        {
            var (validated, err) = ValidateTaskInput(input, usedIds);
            if (err is not null)
                return ([], err);
            usedIds.Add(validated!.Id);
            result.Add(validated);
        }
        return (result, null);
    }

    private static (ChecklistItem? Item, string? Error) ValidateTaskInput(ChecklistItemInput input, HashSet<string> usedIds)
    {
        var title = input.Title?.Trim() ?? "";
        if (title.Length == 0)
            return (null, "Each checklist task must have a non-empty \"title\".");
        if (title.Length > MaxTaskTitleChars)
            return (null, $"Task \"title\" must be at most {MaxTaskTitleChars} characters (got {title.Length}).");

        string status;
        if (string.IsNullOrWhiteSpace(input.Status))
        {
            status = ChecklistStatus.Pending;
        }
        else
        {
            var normalized = ChecklistStatus.Normalize(input.Status);
            if (normalized is null)
                return (null, $"Invalid task status \"{input.Status}\". Use pending, in_progress, or done.");
            status = normalized;
        }

        string id;
        if (string.IsNullOrWhiteSpace(input.Id))
        {
            id = NextAutoId(usedIds);
        }
        else
        {
            id = input.Id.Trim();
            if (id.Length > MaxTaskIdChars)
                return (null, $"Task \"id\" must be at most {MaxTaskIdChars} characters (got {id.Length}).");
            if (usedIds.Contains(id))
                return (null, $"Duplicate checklist task id \"{id}\".");
        }

        return (new ChecklistItem(id, title, status), null);
    }

    private static string NextAutoId(HashSet<string> usedIds)
    {
        var n = usedIds.Count + 1;
        while (usedIds.Contains(n.ToString(CultureInfo.InvariantCulture)))
            n++;
        return n.ToString(CultureInfo.InvariantCulture);
    }

    private static int FindTaskIndex(IReadOnlyList<ChecklistItem> tasks, string id)
    {
        for (var i = 0; i < tasks.Count; i++)
        {
            if (string.Equals(tasks[i].Id, id, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private static string? ReadOptionalId(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var el)) return null;
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetRawText(),
            _ => null,
        };
    }
}
