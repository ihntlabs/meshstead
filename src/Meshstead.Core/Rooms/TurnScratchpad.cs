using System.Text.Json;
using Meshstead.Tools;

namespace Meshstead.Rooms;

/// <summary>
/// Lightweight per-turn working-notes scratchpad reconstructed from a turn's completed <c>scratchpad</c> tool calls.
/// Keeps intermediate plans, checklists, and working state out of long-term memory and intact across tool-output pruning.
/// </summary>
public static class TurnScratchpad
{
    public const string ToolName = "scratchpad";
    public const int MaxChars = 4_000;

    /// <summary>
    /// Reconstructs the active scratchpad text for a turn from its completed steps in chronological order,
    /// or null when empty / cleared.
    /// </summary>
    public static string? FromSteps(IEnumerable<TurnStepRecord> turnSteps)
    {
        string? current = null;
        foreach (var step in turnSteps.OrderBy(s => s.Step))
        {
            foreach (var call in step.Calls)
            {
                if (!string.Equals(call.Tool, ToolName, StringComparison.Ordinal)
                    || call.State != StepCallState.Done
                    || call.Outcome != ToolOutcome.Succeeded
                    || call.Withheld)
                    continue;

                if (!TryParseCall(call.ArgumentsJson, out var action, out var notes))
                    continue;

                current = Apply(current, action, notes).Notes;
            }
        }
        return string.IsNullOrWhiteSpace(current) ? null : current;
    }

    public static (string? Notes, string? Error) Apply(string? current, string action, string? notes)
    {
        switch (action)
        {
            case "read":
                return (string.IsNullOrWhiteSpace(current) ? null : current, null);
            case "clear":
                return (null, null);
            case "set" or "write":
                var next = notes?.Trim() ?? "";
                if (next.Length == 0)
                    return (current, "Provide non-empty \"notes\" for \"set\" (or use action \"clear\").");
                if (next.Length > MaxChars)
                    return (current, $"Scratchpad notes must be at most {MaxChars} characters (got {next.Length}).");
                return (next, null);
            case "append":
                var addition = notes?.Trim() ?? "";
                if (addition.Length == 0)
                    return (current, "Provide non-empty \"notes\" for \"append\".");
                var combined = string.IsNullOrWhiteSpace(current) ? addition : current + "\n" + addition;
                if (combined.Length > MaxChars)
                    return (current, $"Combined scratchpad notes would exceed {MaxChars} characters ({combined.Length}). Use \"set\" to condense them.");
                return (combined, null);
            default:
                return (current, $"Unknown scratchpad action \"{action}\". Use read, set, append, or clear.");
        }
    }

    public static bool TryParseCall(string? json, out string action, out string? notes)
    {
        action = "read";
        notes = null;
        if (string.IsNullOrWhiteSpace(json)) return true;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;

            if (doc.RootElement.TryGetProperty("notes", out var nEl) && nEl.ValueKind == JsonValueKind.String)
                notes = nEl.GetString();

            if (doc.RootElement.TryGetProperty("action", out var aEl) && aEl.ValueKind == JsonValueKind.String)
                action = aEl.GetString()!.Trim().ToLowerInvariant();
            else if (notes is not null)
                action = "set";

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
