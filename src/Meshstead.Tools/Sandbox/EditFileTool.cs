using System.Globalization;
using System.Text.Json;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// <c>edit_file</c>: targeted exact-match search/replace patch in the turn's workspace, with the turn's undo point.
/// Refuses ambiguous or missing matches with clear diagnostics without modifying the file.
/// </summary>
public sealed class EditFileTool : ITool
{
    public const string Name = "edit_file";
    private const string OldTextProperty = "old_text";
    private const string NewTextProperty = "new_text";
    private const string ReplaceAllProperty = "replace_all";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Edits part of a text file in this conversation's workspace using exact search and replace. "
        + "Provide \"old_text\" matching a unique section of the file (or set \"replace_all\": true) and \"new_text\" to replace it with. "
        + "Fails with clear diagnostics without changing the file if \"old_text\" is not found or matches multiple locations.",
        """{"type":"object","properties":{"path":{"type":"string","description":"The file's path, such as src/app.ts."},"old_text":{"type":"string","description":"Exact text to find in the file."},"new_text":{"type":"string","description":"Replacement text (may be empty to delete old_text)."},"replace_all":{"type":"boolean","description":"Replace all occurrences instead of requiring a unique match. Defaults to false."}},"required":["path","old_text","new_text"]}""",
        ToolEffect.Write,
        FileRun.WriteTimeout,
        Group: ToolGroups.Workspace);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (await Workspaces.GuardAsync(ctx, services, ct) is { } refused) return refused;
        if (!TryRead(call, out var edit, out var error)) return ApprovalNeed.Fails(error);
        if (DangerousCommands.CheckPath(edit.Path) is not { } finding) return null;

        var preview = $"{edit.Path}\n\n--- old_text\n{edit.OldText}\n+++ new_text\n{edit.NewText}";
        if (CommandRun.OverBytes(preview, SandboxLimits.MaxCommandBytes))
            return ApprovalNeed.Fails(
                $"This edit needs approval and is too long to be shown in full: keep it under {CommandRun.Bytes(SandboxLimits.MaxCommandBytes)} bytes.");
        return CommandRun.Need(ctx, [finding], preview, what: "any file it writes");
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!TryRead(call, out var edit, out var error))
            return await CommandRun.FailAsync(ctx, services, error, ct);

        var workspace = Workspaces.For(ctx);
        var sandbox = services.GetRequiredService<ISandboxClient>();
        var visibility = Visibility.Of(workspace.Scope);

        var firstChange = await Workspaces.NoteChangeAsync(ctx, workspace, services, ct);
        EditFileResult? result = null;
        try
        {
            result = await sandbox.EditFileAsync(
                workspace.Key,
                Workspaces.ResolvePath(ctx, edit.Path),
                new EditFileRequest(edit.OldText, edit.NewText, edit.ReplaceAll, CheckpointId.ForTurn(ctx.Turn.Value)),
                ct);
        }
        catch (SandboxUnavailableException e)
        {
            return ToolResult.Fail(e.Message, visibility);
        }
        finally
        {
            var checkpoint = result?.Outcome == EditFileOutcome.Applied ? result.Checkpoint : (CheckpointState?)null;
            await Workspaces.NoteCallEndedAsync(ctx, workspace, checkpoint, firstChange, services);
        }

        if (result.Outcome != EditFileOutcome.Applied)
            return ToolResult.Fail(result.Error ?? $"Could not edit {edit.Path}.", visibility);

        var count = result.Replacements;
        var summary = count == 1
            ? $"Edited {edit.Path} (1 replacement{(result.FirstLine is { } line ? $" at line {line.ToString(CultureInfo.InvariantCulture)}" : "")})."
            : $"Edited {edit.Path} ({count.ToString(CultureInfo.InvariantCulture)} replacements{(result.FirstLine is { } first ? $" starting at line {first.ToString(CultureInfo.InvariantCulture)}" : "")}).";
        var text = CommandRun.UndoNote(result.Checkpoint) is { } note ? $"{summary}\n{note}" : summary;
        return ToolResult.Ok(text, visibility);
    }

    private sealed record EditAsk(string Path, string OldText, string NewText, bool ReplaceAll);

    private static bool TryRead(ToolCall call, out EditAsk edit, out string error)
    {
        edit = null!;
        error = "";
        if (!CommandRun.TryParse(call.ArgumentsJson, out var root))
        {
            error = "The arguments were not a JSON object.";
            return false;
        }
        if (!FileRun.TryPath(root, required: true, out var path, out error)) return false;

        if (!root.TryGetProperty(OldTextProperty, out var oldEl) || oldEl.ValueKind != JsonValueKind.String)
        {
            error = $"Give the text to replace in \"{OldTextProperty}\".";
            return false;
        }
        var oldText = oldEl.GetString()!;
        if (oldText.Length == 0)
        {
            error = $"\"{OldTextProperty}\" cannot be empty.";
            return false;
        }

        if (!root.TryGetProperty(NewTextProperty, out var newEl) || newEl.ValueKind != JsonValueKind.String)
        {
            error = $"Give the replacement text in \"{NewTextProperty}\".";
            return false;
        }
        var newText = newEl.GetString()!;

        if (string.Equals(oldText, newText, StringComparison.Ordinal))
        {
            error = $"\"{NewTextProperty}\" is identical to \"{OldTextProperty}\"; nothing to change.";
            return false;
        }

        if (WriteFileTool.HoldsHidden(oldText) || WriteFileTool.HoldsHidden(newText))
        {
            error = WriteFileTool.MaskedContent;
            return false;
        }

        if (CommandRun.OverBytes(oldText, SandboxLimits.MaxFileBytes) || CommandRun.OverBytes(newText, SandboxLimits.MaxFileBytes))
        {
            error = $"The edit text is over {CommandRun.Bytes(SandboxLimits.MaxFileBytes)} bytes.";
            return false;
        }

        var replaceAll = false;
        if (root.TryGetProperty(ReplaceAllProperty, out var replaceAllEl) && replaceAllEl.ValueKind != JsonValueKind.Null)
        {
            if (replaceAllEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = $"\"{ReplaceAllProperty}\" must be true or false.";
                return false;
            }
            replaceAll = replaceAllEl.GetBoolean();
        }

        edit = new EditAsk(path, oldText, newText, replaceAll);
        return true;
    }
}
