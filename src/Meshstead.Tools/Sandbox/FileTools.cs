using System.Globalization;
using System.Text.Json;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// What <c>read_file</c>, <c>write_file</c> and <c>list_files</c> share: the path argument, and its checks. A path is
/// only ever a file name inside the turn's workspace: <see cref="SandboxPath.TryNormalize"/> refuses anything else before
/// the sandbox is asked, and no argument can name another workspace. Nothing here logs; a path, a file's text and a
/// listing are never written anywhere but the result.
/// </summary>
internal static class FileRun
{
    /// <summary>Ordinary tools (<see cref="ToolLimits.Ordinary"/>): the sandbox's own file operations end in 20 s.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// <c>write_file</c>'s: above the client's wait for a write (<see cref="SandboxClient.FileWrite"/>, 58 s) plus the
    /// before-manifest a turn's first changing call asks for first (the client gives it 15 s), so the tool never gives up
    /// and calls a write failed that may still land. 75 s, the most an ordinary tool may have.
    /// </summary>
    public static readonly TimeSpan WriteTimeout = ToolLimits.Ordinary;

    /// <summary>What <see cref="SandboxPath.TryNormalize"/> makes of no path at all: the workspace's top folder.</summary>
    public const string Root = ".";

    public const string PathProperty = "path";
    public const string NoPath = "Give the path of the file in \"path\".";

    /// <summary>
    /// <c>path</c> as the sandbox is given it. A <paramref name="required"/> path is a file's: it must be there, and not
    /// the workspace itself. Otherwise it may be left out, and then means the workspace's top folder.
    /// </summary>
    public static bool TryPath(JsonElement root, bool required, out string path, out string error)
    {
        path = FileRun.Root;
        error = "";
        if (required)
        {
            if (CommandRun.Text(root, PathProperty) is not { } text)
            {
                error = NoPath;
                return false;
            }
            if (!SandboxPath.TryNormalize(text, out var file, out error)) return false;
            if (file == FileRun.Root)
            {
                error = NoPath;
                return false;
            }
            path = file;
            return true;
        }

        if (!root.TryGetProperty(PathProperty, out var given) || given.ValueKind is JsonValueKind.Null) return true;
        if (given.ValueKind != JsonValueKind.String)
        {
            error = $"\"{PathProperty}\" must be text.";
            return false;
        }
        if (!SandboxPath.TryNormalize(given.GetString(), out var folder, out error)) return false;
        path = folder;
        return true;
    }

    /// <summary>A whole number argument from <paramref name="min"/> to <paramref name="max"/>, <paramref name="fallback"/> when left out.</summary>
    public static bool TryWholeNumber(JsonElement root, string name, int min, int max, int fallback, out int value)
    {
        value = fallback;
        if (!root.TryGetProperty(name, out var given) || given.ValueKind == JsonValueKind.Null) return true;
        if (given.ValueKind != JsonValueKind.Number || !given.TryGetInt32(out var asked) || asked < min || asked > max) return false;
        value = asked;
        return true;
    }

    public static string Number(long n) => n.ToString(CultureInfo.InvariantCulture);

    /// <summary>A count in the words of a limit: thousands grouped.</summary>
    public static string Grouped(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
}

/// <summary>
/// <c>read_file</c>: the lines of a text file in the turn's workspace, a page at a time. A read, so its call is never claimed
/// against redelivery.
/// </summary>
public sealed class ReadFileTool : ITool
{
    public const string Name = "read_file";
    private const string StartProperty = "start_line";
    private const string MaxProperty = "max_lines";
    private const int DefaultLines = 400;
    private const int MostLines = 2_000;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Reads a text file in this conversation's workspace (the same files as the terminal's). Give its path from the "
        + "workspace's top folder. The answer is the file's lines, and when that is not the whole file, a last line says which "
        + "lines these are and how many there are. Read the next page with start_line.",
        """{"type":"object","properties":{"path":{"type":"string","description":"The file's path, such as notes/todo.txt."},"start_line":{"type":"integer","minimum":1,"description":"The first line to read. Leave it out to start at the top."},"max_lines":{"type":"integer","minimum":1,"maximum":2000,"description":"How many lines to read. 400 when left out."}},"required":["path"]}""",
        ToolEffect.Read,
        FileRun.Timeout, Group: ToolGroups.Workspace);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!TryRead(call, out var ask, out var error))
            return await CommandRun.FailAsync(ctx, services, error, ct);

        var workspace = Workspaces.For(ctx);
        FileContent? file;
        try
        {
            file = await services.GetRequiredService<ISandboxClient>().ReadFileAsync(workspace.Key, ask.Path, ct);
        }
        catch (SandboxUnavailableException e)
        {
            return ToolResult.Fail(e.Message, await Workspaces.VisibilityAsync(workspace, services, ct));
        }
        var visibility = await Workspaces.VisibilityAsync(workspace, services, ct);

        if (file is null) return ToolResult.Fail($"There is no file at {ask.Path}.", visibility);
        if (file.Binary) return ToolResult.Ok($"{ask.Path} is not text ({FileRun.Number(file.Size)} bytes).", visibility);
        return Page(file, ask) is { } page ? ToolResult.Ok(page, visibility) : ToolResult.Fail(PastTheEnd(file, ask), visibility);
    }

    private sealed record Asked(string Path, int Start, int Max);

    /// <summary><c>path</c>, <c>start_line</c> and <c>max_lines</c>. Every other property is ignored: none can name a workspace.</summary>
    private static bool TryRead(ToolCall call, out Asked ask, out string error)
    {
        ask = null!;
        error = "";
        if (!CommandRun.TryParse(call.ArgumentsJson, out var root))
        {
            error = "The arguments were not a JSON object.";
            return false;
        }
        if (!FileRun.TryPath(root, required: true, out var path, out error)) return false;
        if (!FileRun.TryWholeNumber(root, StartProperty, 1, int.MaxValue, 1, out var start))
        {
            error = $"\"{StartProperty}\" must be a whole number from 1.";
            return false;
        }
        if (!FileRun.TryWholeNumber(root, MaxProperty, 1, MostLines, DefaultLines, out var max))
        {
            error = $"\"{MaxProperty}\" must be from 1 to {CommandRun.Bytes(MostLines)}.";
            return false;
        }
        ask = new Asked(path, start, max);
        return true;
    }

    /// <summary>
    /// The lines asked for, and a last line saying which they are when that is not the whole file. A file the sandbox cut
    /// is read as far as it goes, less the line it was cut in the middle of (but a cut with no newline in it has only that
    /// one line, which is kept); how long it really is, is not known. Lines end at "\n", and a "\r" before it is not part
    /// of the line. Null when there is no such line.
    /// </summary>
    private static string? Page(FileContent file, Asked ask)
    {
        var lines = LinesOf(file);
        if (lines.Count == 0 && ask.Start == 1) return "(empty file)";
        if (ask.Start > lines.Count) return null;

        var last = (int)Math.Min((long)ask.Start + ask.Max - 1, lines.Count);
        var shown = string.Join("\n", lines.Skip(ask.Start - 1).Take(last - ask.Start + 1));
        var range = $"{ask.Start.ToString(CultureInfo.InvariantCulture)}–{last.ToString(CultureInfo.InvariantCulture)}";
        if (file.Cut)
            return $"{shown}\n[lines {range}; only the first {CommandRun.Bytes(SandboxLimits.MaxFileBytes)} of its {FileRun.Grouped(file.Size)} bytes can be read]";
        return ask.Start == 1 && last == lines.Count ? shown : $"{shown}\n[lines {range} of {lines.Count.ToString(CultureInfo.InvariantCulture)}]";
    }

    private static string PastTheEnd(FileContent file, Asked ask) => file.Cut
        ? $"There is no line {ask.Start.ToString(CultureInfo.InvariantCulture)} in the first {CommandRun.Bytes(SandboxLimits.MaxFileBytes)} bytes of the file."
        : $"There is no line {ask.Start.ToString(CultureInfo.InvariantCulture)}: the file has {LinesOf(file).Count.ToString(CultureInfo.InvariantCulture)} "
          + (LinesOf(file).Count == 1 ? "line." : "lines.");

    /// <summary>The file's lines, without their line endings. A final newline ends the last line rather than starting another.</summary>
    private static List<string> LinesOf(FileContent file)
    {
        var text = file.Text;
        if (file.Cut && text.LastIndexOf('\n') is >= 0 and var end) text = text[..(end + 1)];
        var lines = text.Split('\n').ToList();
        if (lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        // As WithoutFinalNewline does for output: "\r\n" ends a line like "\n" does.
        return lines.ConvertAll(line => line.EndsWith('\r') ? line[..^1] : line);
    }
}

/// <summary>
/// <c>write_file</c>: replaces a file in the turn's workspace with the text given, with the turn's undo point. Guarded
/// like <see cref="TerminalTool"/> (<see cref="Workspaces.GuardAsync"/>). A path that
/// <see cref="DangerousCommands.CheckPath"/> flags (a shell's or a tool's settings) waits for a person, as the same
/// change made with a command would. Write, not Read: its call is claimed once and never started past its start deadline.
/// </summary>
public sealed class WriteFileTool : ITool
{
    public const string Name = "write_file";
    private const string ContentProperty = "content";

    /// <summary>
    /// Why text holding the marker of a hidden value (<see cref="SecretForms.Removed"/>) is not written, by <c>write_file</c>, nor run, by
    /// <c>terminal</c> or <c>execute_code</c>: the file would get the marker instead of the value. Its advice works on a hidden line:
    /// <c>sed</c> matched by the line's name, with <c>|</c> as the delimiter (the hidden line's marker is a regex character class, and a
    /// URL holds <c>/</c>).
    /// </summary>
    public const string MaskedContent =
        "This text holds [removed: a key] where a value was hidden when the file was read; writing it would put that marker in the file "
        + "instead of the value. Change only the lines you mean to, matching each by its name, not its value: "
        + "sed -i 's|^NAME=.*|NAME=new value|' FILE (a hidden value too), or add a line with echo 'NAME=value' >> FILE. "
        + "Write the whole file only with every hidden value given anew.";

    /// <summary>Whether <paramref name="text"/> holds the marker of a hidden value, or of one that could not be checked.</summary>
    internal static bool HoldsHidden(string text) =>
        text.Contains(SecretForms.Removed, StringComparison.Ordinal) || text.Contains(SecretForms.Unchecked, StringComparison.Ordinal);

    public ToolDefinition Definition { get; } = new(
        Name,
        "Writes a text file in this conversation's workspace (the same files as the terminal's), replacing the whole file "
        + "if it is there already. Give its path from the workspace's top folder; folders on the way are made. To change "
        + "part of a file, read it first and write all of it back.",
        """{"type":"object","properties":{"path":{"type":"string","description":"The file's path, such as notes/todo.txt."},"content":{"type":"string","description":"The whole text of the file, at most 1,000,000 bytes."}},"required":["path","content"]}""",
        ToolEffect.Write,
        FileRun.WriteTimeout, Group: ToolGroups.Workspace);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (await Workspaces.GuardAsync(ctx, services, ct) is { } refused) return refused;
        if (!TryRead(call, out var file, out var error)) return ApprovalNeed.Fails(error);
        if (DangerousCommands.CheckPath(file.Path) is not { } finding) return null;
        // A person must never approve a write they can't see all of: the card is the path and the whole text.
        if (CommandRun.OverBytes(file.Content, SandboxLimits.MaxCommandBytes))
            return ApprovalNeed.Fails(
                $"This file needs approval and is too long to be shown in full: keep it under {CommandRun.Bytes(SandboxLimits.MaxCommandBytes)} bytes.");
        return CommandRun.Need(ctx, [finding], $"{file.Path}\n\n{file.Content}", what: "any file it writes");
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!TryRead(call, out var file, out var error))
            return await CommandRun.FailAsync(ctx, services, error, ct);

        var workspace = Workspaces.For(ctx);
        var sandbox = services.GetRequiredService<ISandboxClient>();

        await Workspaces.TaintAsync(workspace, services, ct);
        var firstChange = await Workspaces.NoteChangeAsync(ctx, workspace, services, ct);
        WriteFileResult? answered = null;
        try
        {
            answered = await sandbox.WriteFileAsync(workspace.Key, file.Path,
                new WriteFileRequest(file.Content, CheckpointId.ForTurn(ctx.Turn.Value)), ct);
        }
        catch (SandboxUnavailableException e)
        {
            return ToolResult.Fail(e.Message, await Workspaces.VisibilityAsync(workspace, services, ct));
        }
        finally
        {
            // However it ended: a call still counted as under way keeps its turn's files from being measured.
            await Workspaces.NoteCallEndedAsync(ctx, workspace, answered?.Checkpoint, firstChange, services);
        }
        var result = answered;

        // Characters as a person counts them: one emoji is one, though UTF-16 holds it in two units.
        var characters = file.Content.EnumerateRunes().Count();
        var wrote = $"Wrote {file.Path} ({FileRun.Number(characters)} {(characters == 1 ? "character" : "characters")}).";
        var text = CommandRun.UndoNote(result.Checkpoint) is { } note ? $"{wrote}\n{note}" : wrote;
        var visibility = await Workspaces.VisibilityAsync(workspace, services, ct);
        return ToolResult.Ok(text, visibility);
    }

    private sealed record Written(string Path, string Content);

    /// <summary><c>path</c> and <c>content</c>. Every other property is ignored: none can name a workspace.</summary>
    private static bool TryRead(ToolCall call, out Written file, out string error)
    {
        file = null!;
        error = "";
        if (!CommandRun.TryParse(call.ArgumentsJson, out var root))
        {
            error = "The arguments were not a JSON object.";
            return false;
        }
        if (!FileRun.TryPath(root, required: true, out var path, out error)) return false;
        // Empty is a file with nothing in it; only text that is not there at all is refused.
        if (!root.TryGetProperty(ContentProperty, out var content) || content.ValueKind != JsonValueKind.String)
        {
            error = $"Give the text to write in \"{ContentProperty}\".";
            return false;
        }
        var text = content.GetString()!;
        // A value hidden as a key when it was read would be written back as the marker, and the real value lost.
        if (HoldsHidden(text))
        {
            error = MaskedContent;
            return false;
        }
        if (CommandRun.OverBytes(text, SandboxLimits.MaxFileBytes))
        {
            error = $"The content is over {CommandRun.Bytes(SandboxLimits.MaxFileBytes)} bytes.";
            return false;
        }
        file = new Written(path, text);
        return true;
    }
}

/// <summary>
/// <c>list_files</c>: what a folder in the turn's workspace holds, folders first. A read, like <see cref="ReadFileTool"/>.
/// </summary>
public sealed class ListFilesTool : ITool
{
    public const string Name = "list_files";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Lists what a folder holds in this conversation's workspace (the same files as the terminal's), one line each: "
        + "folders first, ending in a slash, then files with their size in bytes. Leave out the path to list the top folder.",
        """{"type":"object","properties":{"path":{"type":"string","description":"The folder's path, such as notes. Leave it out for the top folder."}}}""",
        ToolEffect.Read,
        FileRun.Timeout, Group: ToolGroups.Workspace);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        string path;
        string error;
        if (!CommandRun.TryParse(call.ArgumentsJson, out var root))
            return await CommandRun.FailAsync(ctx, services, "The arguments were not a JSON object.", ct);
        if (!FileRun.TryPath(root, required: false, out path, out error))
            return await CommandRun.FailAsync(ctx, services, error, ct);

        var workspace = Workspaces.For(ctx);
        FileListing? listing;
        try
        {
            listing = await services.GetRequiredService<ISandboxClient>().ListAsync(workspace.Key, path, ct);
        }
        catch (SandboxUnavailableException e)
        {
            return ToolResult.Fail(e.Message, await Workspaces.VisibilityAsync(workspace, services, ct));
        }
        var visibility = await Workspaces.VisibilityAsync(workspace, services, ct);

        if (listing is null) return ToolResult.Fail($"There is no folder at {path}.", visibility);
        var lines = listing.Entries
            .OrderBy(e => e.Kind == "dir" ? 0 : 1)
            .ThenBy(e => e.Name, StringComparer.Ordinal)
            .Select(Line)
            .ToList();
        if (lines.Count == 0 && !listing.Cut) lines.Add("(empty)");
        // Cut by the entry cap or by the sandbox's output cap: either way, say how many are here.
        var count = listing.Entries.Count;
        if (listing.Cut) lines.Add($"[first {(count == 1 ? "1 entry" : $"{CommandRun.Bytes(count)} entries")}]");
        return ToolResult.Ok(string.Join("\n", lines), visibility);
    }

    private static string Line(FileEntry entry) => entry.Kind switch
    {
        "dir" => $"{entry.Name}/",
        "file" => $"{entry.Name}  {FileRun.Number(entry.Size)}",
        // A link or anything else is named for what it is: its size would say nothing a reader could use.
        _ => $"{entry.Name} ({entry.Kind})",
    };
}
