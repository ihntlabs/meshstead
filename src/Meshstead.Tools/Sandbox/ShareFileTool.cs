using System.Text.Json;
using Meshstead.Artifacts;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools;

/// <summary>
/// <c>share_file</c>: puts a file from the turn's workspace into the chat. Only a file under <c>outputs/</c> can be shared,
/// and it is copied: the chat keeps its own bytes (<see cref="IArtifactFileStore"/>), so the shared file outlives any reset
/// or undo of the workspace. The tool reads the workspace and changes nothing in it, so it takes no taint and no undo
/// point; it is a <see cref="ToolEffect.Write"/> because each call makes a file, so a call is claimed once and never run
/// again when its message is delivered twice. It needs no approval.
/// <para>
/// The steps are in this order: the path (<c>outputs/</c> is this tool's rule, not the sandbox's: the sandbox's export route
/// prefixes <c>outputs/</c> itself, so only the check here refuses <c>notes.txt</c>), the guest rule, the limits, the export,
/// the copy, then the workspace's visibility and the guest rule again. The visibility is always read after the sandbox call
/// and is exactly who may see the file's part; so is whether the workspace was written without a guest, which the part
/// carries (<see cref="FileOutput.WrittenWithoutGuest"/>) so that a guest who joins the room later is not shown it. Anything that goes wrong after the bytes are kept deletes them.
/// </para>
/// <para>
/// The copy is bounded by the call's own token, which the host cancels at <see cref="ToolLimits.Ordinary"/> (60 s): the
/// export's body is read here, and the client does not bound it. It must also be exactly the size the sandbox said and
/// within the limit; a body that is shorter, longer or breaks off is a failed share with nothing kept. Nothing here logs a
/// path, a title or any of a file: only the workspace's key, the thread, the artifact id and what kind of error it was.
/// </para>
/// </summary>
public sealed class ShareFileTool : ITool
{
    public const string Name = ToolOutputChecks.ShareFileTool;

    /// <summary>The folder a file must be in.</summary>
    public const string OutputsFolder = "outputs/";

    public const string OnlyOutputsText = "Only files in outputs/ can be shared. Save the file there first, then share outputs/<name>.";

    /// <summary>What the model is told when the file's bytes could not be copied out (a broken, short, long or stalled body): nothing is kept.</summary>
    public const string CopyFailedText = "The file couldn't be copied out of the workspace, so nothing was shared.";

    private const string PathProperty = "path";
    private const string TitleProperty = "title";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Shares a file from this conversation's workspace into the chat, where people see it: an image is shown, a text file "
        + "gets a preview, and anything else can be downloaded. Only files under outputs/ can be shared, so save or move the "
        + "file there first. Don't link to it or describe where it is: it shows by itself.",
        """{"type":"object","properties":{"path":{"type":"string","description":"The file's path, starting outputs/, such as outputs/plot.png."},"title":{"type":"string","description":"What to call it in the chat. Leave it out to use the file's name."}},"required":["path"]}""",
        ToolEffect.Write,
        ToolLimits.Ordinary);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!CommandRun.TryParse(call.ArgumentsJson, out var root))
            return await CommandRun.FailAsync(ctx, services, "The arguments were not a JSON object.", ct);
        // Normalised first (a path that leaves the workspace is refused here), then the folder rule on what is left.
        if (!FileRun.TryPath(root, required: true, out var path, out var error))
            return await CommandRun.FailAsync(ctx, services, error, ct);
        if (!path.StartsWith(OutputsFolder, StringComparison.Ordinal))
            return await CommandRun.FailAsync(ctx, services, OnlyOutputsText, ct);
        var title = root.TryGetProperty(TitleProperty, out var given) && given.ValueKind == JsonValueKind.String ? given.GetString() : null;

        var workspace = Workspaces.For(ctx);
        async Task<ToolResult> FailAsync(string message) =>
            ToolResult.Fail(message, await Workspaces.VisibilityAsync(workspace, services, ct));

        if (await Workspaces.GuestBlockedAsync(workspace, services, ct)) return await FailAsync(Workspaces.GuestText);

        var settings = services.GetRequiredService<ArtifactSettings>();
        var (sharedThisTurn, used) = await services.GetRequiredService<ChatArtifactStore>().UsageAsync(ctx.Thread.Value, ctx.Turn.Value, ct);
        if (sharedThisTurn >= settings.MaxFilesPerTurn)
            return await FailAsync($"This reply has already shared {FileRun.Number(settings.MaxFilesPerTurn)} files, the most one reply may share.");
        var room = settings.MaxThreadBytes - used;
        if (room <= 0) return await FailAsync(ThreadFull(settings));
        // The one number the export and the copy are both held to; which limit it is says what a refusal tells the model.
        var max = Math.Min(settings.MaxFileBytes, room);
        string TooLarge() => room < settings.MaxFileBytes ? ThreadFull(settings) : FileTooLarge(settings);

        SandboxExport? export;
        try
        {
            export = await services.GetRequiredService<ISandboxClient>().ExportAsync(workspace.Key, path[OutputsFolder.Length..], max, ct);
        }
        catch (SandboxUnavailableException e) when (e.Message.EndsWith(ExportProblems.TooLarge, StringComparison.Ordinal))
        {
            return await FailAsync(TooLarge());
        }
        catch (SandboxUnavailableException e)
        {
            return await FailAsync(e.Message);
        }
        if (export is null) return await FailAsync($"There is no file at {path}.");

        await using (export)
        {
            var files = services.GetRequiredService<IArtifactFileStore>();
            var logger = services.GetRequiredService<ILogger<ShareFileTool>>();
            var id = ArtifactIds.New();
            StoredFile? stored;
            try
            {
                stored = await files.WriteAsync(ctx.Thread.Value, id, new ExactLengthStream(export.Content, export.Size), max, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The store has already removed what it had written. Not the exception's message: it may name a path or an address.
                logger.LogWarning("A file could not be copied out of workspace {Workspace} for thread {ThreadId}: {Error}",
                    workspace.Key, ctx.Thread.Value, e.GetType().Name);
                return await FailAsync(CopyFailedText);
            }
            if (stored is null) return await FailAsync(TooLarge());

            var kept = false;
            try
            {
                var visibility = await Workspaces.VisibilityAsync(workspace, services, ct);
                // Checked again: a write without a guest may have landed while the file was copied.
                if (await Workspaces.GuestBlockedAsync(workspace, services, ct)) return ToolResult.Fail(Workspaces.GuestText, visibility);
                // Read after the copy, like the visibility: a guest who joins later is not shown what the agent would not show them.
                var withoutGuest = await Workspaces.WrittenWithoutGuestAsync(workspace, services, ct);

                var shown = ArtifactTitles.Clean(title, path[(path.LastIndexOf('/') + 1)..]);
                var result = ToolResult.Ok($"Shared as '{shown}'. It shows in the chat; don't link it.", visibility)
                    with { Outputs = [new FileOutput(id, shown, withoutGuest, ArtifactFileNames.Extension(path))] };
                kept = true;
                return result;
            }
            finally
            {
                // Refused, cancelled or broken after the bytes were kept: they go, so nothing is left that no part names.
                if (!kept) await DeleteQuietlyAsync(files, ctx.Thread.Value, id, logger);
            }
        }
    }

    private static string FileTooLarge(ArtifactSettings settings) =>
        $"The file is larger than {FileSizes.Text(settings.MaxFileBytes)}, the most one shared file may be.";

    private static string ThreadFull(ArtifactSettings settings) =>
        $"This conversation already holds {FileSizes.Text(settings.MaxThreadBytes)} of shared files, the most it may hold.";

    private static async Task DeleteQuietlyAsync(IArtifactFileStore files, Guid thread, string id, ILogger logger)
    {
        try
        {
            await files.DeleteAsync(thread, id);
        }
        catch (Exception e)
        {
            logger.LogError("A shared file could not be deleted after it was refused (thread {ThreadId}, artifact {ArtifactId}): {Error}",
                thread, id, e.GetType().Name);
        }
    }

    /// <summary>
    /// The export's body, held to the size the sandbox said it has: more than that, or an end before it, is an
    /// <see cref="IOException"/>, so the copy fails and the store keeps nothing. The size is only what the sandbox said.
    /// </summary>
    private sealed class ExactLengthStream(Stream inner, long expected) : Stream
    {
        private long _read;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await inner.ReadAsync(buffer, cancellationToken);
            _read += n;
            if (_read > expected) throw new IOException("The file was longer than the sandbox said it was.");
            if (n == 0 && buffer.Length > 0 && _read < expected) throw new IOException("The file ended before the size the sandbox said it was.");
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
