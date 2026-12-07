using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meshstead.Artifacts;
using Meshstead.ImageGen;
using Meshstead.Knowledge;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Skills;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools;

/// <summary>
/// What a tool result's <see cref="ToolResult.Outputs"/> become on the way back to the agent module. A tool only proposes
/// an output: what a file is, how big it is, its hash and where it came from are worked out here from the stored bytes and
/// the tool's name, never taken from the tool. An output that does not pass is not shown, its bytes are deleted, and the
/// model is told in a line of the result. The parts carry no visibility: each takes its result's final one.
/// </summary>
public static class ToolOutputChecks
{
    /// <summary>The tool that shares a file from the agent's workspace: the one tool whose files are stamped as the workspace's.</summary>
    public const string ShareFileTool = "share_file";

    /// <summary>What the model is told for an output this server has no kind for.</summary>
    public const string UnknownKind = "An output of a kind this server doesn't know was not shown.";

    /// <summary>What the model is told when the checks themselves were stopped: nothing it made is shown.</summary>
    public const string Unchecked = "The files it made could not be checked and were not shown.";

    /// <summary>Why a file whose id already names another file is not shown.</summary>
    public const string AlreadyUsed = "its id already names another file";

    private const int HeadBytes = 512;

    /// <summary>
    /// Checks <paramref name="outputs"/> of a result that succeeded. Each <see cref="FileOutput"/> needs a valid id with bytes
    /// stored for <see cref="ExecuteTool.ThreadId"/>, at most <see cref="ArtifactSettings.MaxFileBytes"/> of them, and a
    /// place among the first <see cref="ArtifactSettings.MaxFilesPerTurn"/> shown on this result. One that passes becomes a
    /// file part, in order. One that fails has its bytes deleted and adds a line to the notes. An id named again on the same
    /// result is the same file: it is skipped, neither counted nor deleted. An id that already names a file (a part shown
    /// earlier, in any thread) is not shown and not deleted, and the model is told. A <see cref="SkillChangeOutput"/> becomes a
    /// skill-change part (<see cref="SkillChangePartAsync"/>) only on <c>skill_manage</c>'s result; from any other tool it is an output of
    /// a kind this server doesn't know (Ruling 20: only skill_manage puts a skill change in a turn). Never throws, except when
    /// cancelled.
    /// </summary>
    public static async Task<(List<PartOutput> Parts, string Notes)> CheckAsync(IReadOnlyList<ToolOutput> outputs, ExecuteTool cmd,
        ToolDefinition tool, IServiceProvider services, CancellationToken ct)
    {
        var parts = new List<PartOutput>();
        var notes = new List<string>();
        if (outputs is not { Count: > 0 })
        {
            return (parts, "");
        }

        var files = services.GetRequiredService<IArtifactFileStore>();
        var settings = services.GetRequiredService<ArtifactSettings>();
        var logger = services.GetRequiredService<ILogger<ExecuteTool>>();
        var provenance = tool.Name == ShareFileTool ? FileProvenance.Workspace()
            : tool.Name == ImageGenSetting.ToolName ? FileProvenance.GeneratedBy(tool.Name)
            : FileProvenance.FromTool(tool.Name);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var seenCitations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var citationCount = 0;
        // Ids that already name a file: never shown again, and never deleted (they are another part's bytes).
        var claimed = await ClaimedAsync(outputs, services, logger, ct);

        foreach (var output in outputs)
        {
            if (output is SkillChangeOutput change && tool.Name == SkillTools.Manage)
            {
                if (await SkillChangePartAsync(change, services, ct) is { } notice) parts.Add(notice);
                continue;
            }
            if (output is PreviewOutput preview && tool.Name is WorkspacePreviewTool.Name or BrowserTool.Name)
            {
                if (PreviewPart(preview) is { } pv) parts.Add(pv);
                continue;
            }
            if (output is KnowledgeCitationOutput citation && tool.Name is KnowledgeTools.Search or KnowledgeTools.Read)
            {
                if (citationCount < 5 && KnowledgeCitationPart(citation, seenCitations) is { } kc)
                {
                    parts.Add(kc);
                    citationCount++;
                }
                continue;
            }
            if (output is not FileOutput file)
            {
                notes.Add(UnknownKind);
                continue;
            }

            var valid = ArtifactIds.IsValid(file.ArtifactId);
            var title = ArtifactTitles.Clean(file.Title, valid ? file.ArtifactId : "");
            if (valid && !seen.Add(file.ArtifactId))
            {
                continue;
            }

            string? reason;
            FilePartData? data = null;
            if (!valid)
            {
                reason = "its bytes were not found";
            }
            else if (claimed is null)
            {
                // Whether the id is taken could not be told: not shown and not deleted, and the model is not told it is taken.
                if (!notes.Contains(Unchecked)) notes.Add(Unchecked);
                continue;
            }
            else if (claimed.Contains(file.ArtifactId))
            {
                notes.Add($"The file '{title}' was not shown: {AlreadyUsed}.");
                continue;
            }
            else if (parts.Count >= settings.MaxFilesPerTurn)
            {
                reason = $"this result already shows {settings.MaxFilesPerTurn} files, the most one result may show";
            }
            else
            {
                (data, reason) = await ReadAsync(files, cmd.ThreadId, file.ArtifactId, title, provenance, settings.MaxFileBytes, logger, ct);
                // The tool only says what the file's extension is; the server keeps it only when it is plain.
                data = data is null ? null : data with { FileExtension = ArtifactFileNames.Normalize(file.FileExtension) };
            }

            if (data is not null)
            {
                parts.Add(new PartOutput(data.ArtifactId, TurnPartKinds.File, TurnPartKinds.FileVersion, data.Summary(), data.ToJson()));
                continue;
            }

            notes.Add($"The file '{title}' was not shown: {reason}.");
            if (valid)
            {
                await DeleteQuietlyAsync(files, cmd.ThreadId, file.ArtifactId, logger);
            }
        }

        return (parts, string.Join("\n", notes));
    }

    /// <summary>
    /// The notice for a change <c>skill_manage</c> made: its version, read through <see cref="SkillStore.ChangeAsync"/>, as a part of kind
    /// <see cref="TurnPartKinds.SkillChange"/> whose summary is the notice sentence. Null when the change is not stored.
    /// </summary>
    private static async Task<PartOutput?> SkillChangePartAsync(SkillChangeOutput change, IServiceProvider services, CancellationToken ct)
    {
        if (await services.GetRequiredService<SkillStore>().ChangeAsync(change.ChangeId, ct) is not { } version) return null;
        return new PartOutput("sc-" + version.Id.ToString("N"), TurnPartKinds.SkillChange, TurnPartKinds.SkillChangeVersion,
            SkillChangePartData.Summary(version.Kind, version.Name), SkillChangePartData.Of(version).ToJson());
    }

    private static PartOutput? PreviewPart(PreviewOutput preview)
    {
        if (string.IsNullOrWhiteSpace(preview.Agent)
            || !PreviewPartData.IsAllowedPort(preview.Port)
            || !PreviewPartData.TryNormalizePath(preview.Path, out var path))
            return null;
        var title = PreviewPartData.CleanTitle(preview.Title, preview.Port);
        var data = new PreviewPartData(preview.Agent.Trim(), preview.Port, path, title);
        return new PartOutput("pv-" + Guid.NewGuid().ToString("N")[..12], TurnPartKinds.Preview, TurnPartKinds.PreviewVersion,
            data.Summary(), data.ToJson());
    }

    private static PartOutput? KnowledgeCitationPart(KnowledgeCitationOutput citation, HashSet<string> seen)
    {
        var data = KnowledgeCitationPartData.Create(
            citation.CollectionId,
            citation.CollectionSlug,
            citation.CollectionName,
            citation.Path,
            citation.Title,
            citation.HeadingPath);
        if (data is null) return null;
        var key = $"{data.CollectionId:N}|{data.Path}|{data.HeadingPath}";
        if (!seen.Add(key)) return null;
        return new PartOutput("kc-" + Guid.NewGuid().ToString("N")[..12], TurnPartKinds.KnowledgeCitation, TurnPartKinds.KnowledgeCitationVersion,
            data.Summary(), data.ToJson());
    }

    /// <summary>
    /// For a result that did not succeed: every <see cref="FileOutput"/>'s bytes are deleted, and nothing is shown, except
    /// for an id that already names a file, whose bytes are another part's. When that can't be told, nothing is deleted.
    /// Never throws.
    /// </summary>
    public static async Task DiscardAsync(IReadOnlyList<ToolOutput>? outputs, ExecuteTool cmd, IServiceProvider services)
    {
        if (outputs is not { Count: > 0 })
        {
            return;
        }

        var files = services.GetRequiredService<IArtifactFileStore>();
        var logger = services.GetRequiredService<ILogger<ExecuteTool>>();
        var claimed = await ClaimedAsync(outputs, services, logger, CancellationToken.None);
        if (claimed is null)
        {
            return;
        }

        foreach (var file in outputs.OfType<FileOutput>().Where(o => ArtifactIds.IsValid(o.ArtifactId) && !claimed.Contains(o.ArtifactId))
                     .DistinctBy(o => o.ArtifactId))
        {
            await DeleteQuietlyAsync(files, cmd.ThreadId, file.ArtifactId, logger);
        }
    }

    /// <summary>
    /// Reads the stored file once: its size (stopping past <paramref name="maxBytes"/>), its SHA-256, its head, and the whole
    /// of it when it is small enough for the sniffer to ask whether it is text. Returns the part's data, or why it has none.
    /// </summary>
    private static async Task<(FilePartData? Data, string? Reason)> ReadAsync(IArtifactFileStore files, Guid threadId, string id, string title,
        FileProvenance provenance, long maxBytes, ILogger logger, CancellationToken ct)
    {
        try
        {
            await using var stream = await files.OpenReadAsync(threadId, id, ct);
            if (stream is null)
            {
                return (null, "its bytes were not found");
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var head = new byte[HeadBytes];
            var headLength = 0;
            // The whole file while it is small enough to be shown as text, which is the only time the sniffer reads it all.
            var whole = new MemoryStream();
            var buffer = new byte[81_920];
            long size = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                size += read;
                if (size > maxBytes)
                {
                    return (null, $"it is larger than {FileSizes.Text(maxBytes)}, the most one shared file may be");
                }

                hash.AppendData(buffer, 0, read);
                if (headLength < HeadBytes)
                {
                    var take = Math.Min(read, HeadBytes - headLength);
                    Array.Copy(buffer, 0, head, headLength, take);
                    headLength += take;
                }

                if (whole is not null && size <= MediaSniffer.TextPreviewBytes)
                {
                    whole.Write(buffer, 0, read);
                }
                else
                {
                    whole = null;
                }
            }

            var bytes = whole?.ToArray() ?? [];
            var sniffed = MediaSniffer.Sniff(head.AsSpan(0, headLength), size, () => IsUtf8Text(bytes), () => IsJson(bytes));
            var sha = Convert.ToHexStringLower(hash.GetHashAndReset());
            return (new FilePartData(id, title, sniffed.MediaType, size, sha, sniffed.Display, sniffed.Source, provenance), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            // The id and the error's type only: never the title, the path (an exception's message may hold it) or the bytes.
            logger.LogWarning("Shared file {ArtifactId} could not be read ({Error})", id, e.GetType().Name);
            return (null, "its bytes could not be read");
        }
    }

    private static bool IsUtf8Text(byte[] bytes)
    {
        try
        {
            var text = new UTF8Encoding(false, true).GetString(bytes);
            return !text.Contains('\0');
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool IsJson(byte[] bytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            return doc.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// The ids among <paramref name="outputs"/> that already name a file (<see cref="ChatArtifactStore.ClaimedAsync"/>). Null
    /// when that can't be told: then every file is treated as claimed, so nothing is shown and nothing is deleted.
    /// </summary>
    private static async Task<IReadOnlySet<string>?> ClaimedAsync(IReadOnlyList<ToolOutput> outputs, IServiceProvider services, ILogger logger,
        CancellationToken ct)
    {
        try
        {
            return await services.GetRequiredService<ChatArtifactStore>()
                .ClaimedAsync(outputs.OfType<FileOutput>().Select(o => o.ArtifactId), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogError("Whether a tool's files already exist could not be checked ({Error}); none is shown or deleted", e.GetType().Name);
            return null;
        }
    }

    private static async Task DeleteQuietlyAsync(IArtifactFileStore files, Guid threadId, string id, ILogger logger)
    {
        try
        {
            await files.DeleteAsync(threadId, id);
        }
        catch (Exception e)
        {
            logger.LogWarning("Shared file {ArtifactId} could not be deleted ({Error})", id, e.GetType().Name);
        }
    }
}
