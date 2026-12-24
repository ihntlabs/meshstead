using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meshstead.Artifacts;
using Meshstead.ImageGen;
using Meshstead.Knowledge;
using Meshstead.Mcp;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Skills;
using Meshstead.UiCards;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools;

/// <summary>
/// Validated chat parts, model-visible notes, and prompt-visible image references produced by <see cref="ToolOutputChecks.CheckAsync"/>.
/// Supports both 2-tuple <c>(parts, notes)</c> and 3-tuple <c>(parts, notes, images)</c> deconstruction.
/// </summary>
public sealed record CheckedToolOutputs(List<PartOutput> Parts, string Notes, List<StepImageRef> Images)
{
    public void Deconstruct(out List<PartOutput> parts, out string notes)
    {
        parts = Parts;
        notes = Notes;
    }
}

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

    /// <summary>Hard upper bound for a single LLM-only prompt image (10 MiB).</summary>
    public const long MaxPromptImageBytes = 10_485_760;

    /// <summary>Maximum number of structured UI cards accepted from a single tool call.</summary>
    public const int MaxUiCardsPerCall = 4;

    /// <summary>Maximum number of MCP App parts accepted from a single tool call.</summary>
    public const int MaxMcpAppsPerCall = 4;

    private const int HeadBytes = 512;

    /// <summary>
    /// Checks <paramref name="outputs"/> of a result that succeeded. Each <see cref="FileOutput"/> needs a valid id with bytes
    /// stored for <see cref="ExecuteTool.ThreadId"/>, at most <see cref="ArtifactSettings.MaxFileBytes"/> of them, and a
    /// place among the first <see cref="ArtifactSettings.MaxFilesPerTurn"/> shown on this result. One that passes becomes a
    /// file part, in order (and if its verified media type is a vision image, also a <see cref="StepImageRef"/>).
    /// Each <see cref="PromptImageOutput"/> is validated via <see cref="ChatAttachmentPolicy.ValidateAsync"/> as an image
    /// within <see cref="ArtifactSettings.MaxPromptAttachmentBytes"/> (and <see cref="MaxPromptImageBytes"/>) and becomes a
    /// <see cref="StepImageRef"/> without emitting a chat part or counting against <see cref="ArtifactSettings.MaxFilesPerTurn"/>.
    /// One that fails has its bytes deleted and adds a line to the notes. An id named again on the same
    /// result is the same file: it is skipped, neither counted nor deleted. An id that already names a file (a part shown
    /// earlier, in any thread) is not shown and not deleted, and the model is told. A <see cref="SkillChangeOutput"/> becomes a
    /// skill-change part (<see cref="SkillChangePartAsync"/>) only on <c>skill_manage</c>'s result; from any other tool it is an output of
    /// a kind this server doesn't know (Ruling 20: only skill_manage puts a skill change in a turn). Never throws, except when
    /// cancelled.
    /// </summary>
    public static Task<CheckedToolOutputs> CheckAsync(IReadOnlyList<ToolOutput> outputs, ExecuteTool cmd,
        ToolDefinition tool, IServiceProvider services, CancellationToken ct) =>
        CheckAsync(outputs, cmd, tool, services, claimedLookup: null, ct);

    internal static async Task<CheckedToolOutputs> CheckAsync(IReadOnlyList<ToolOutput> outputs, ExecuteTool cmd,
        ToolDefinition tool, IServiceProvider services,
        Func<IEnumerable<string?>, CancellationToken, Task<IReadOnlySet<string>>>? claimedLookup, CancellationToken ct)
    {
        var parts = new List<PartOutput>();
        var notes = new List<string>();
        var images = new List<StepImageRef>();
        if (outputs is not { Count: > 0 })
        {
            return new CheckedToolOutputs(parts, "", images);
        }

        var files = services.GetRequiredService<IArtifactFileStore>();
        var settings = services.GetRequiredService<ArtifactSettings>();
        var logger = services.GetRequiredService<ILogger<ExecuteTool>>();
        var provenance = tool.Name == ShareFileTool ? FileProvenance.Workspace()
            : tool.Name == ImageGenSetting.ToolName ? FileProvenance.GeneratedBy(tool.Name)
            : FileProvenance.FromTool(tool.Name);
        var maxPromptImageBytes = Math.Min(settings.MaxPromptAttachmentBytes, MaxPromptImageBytes);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var seenPromptImages = new HashSet<string>(StringComparer.Ordinal);
        var seenStepImages = new HashSet<string>(StringComparer.Ordinal);
        var seenMcpAppArtifacts = new HashSet<string>(StringComparer.Ordinal);
        var seenCitations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var citationCount = 0;
        var uiCardCount = 0;
        var mcpAppCount = 0;
        var fileCount = 0;
        HeldSecrets? heldSecrets = null;
        var secretsLoaded = false;
        var secretsFailed = false;

        async Task<(Func<string, string>? Scrubber, bool Failed)> GetScrubberAsync()
        {
            if (!secretsLoaded)
            {
                secretsLoaded = true;
                (heldSecrets, secretsFailed) = await LoadHeldSecretsAsync(services, logger);
            }
            if (secretsFailed) return (null, true);
            var held = heldSecrets;
            return (text => AnswerText.Clean(text, held, out _, out _), false);
        }

        // Ids that already name a file: never shown again, and never deleted (they are another part's bytes).
        var claimed = await ClaimedAsync(outputs, services, logger, claimedLookup, ct);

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
            if (output is UiCardOutput uiCard
                && (tool.Name == RenderCardTool.Name
                    || tool.Name == Apps.AppPublishTool.Name
                    || tool.Name.StartsWith("mcp_", StringComparison.Ordinal)))
            {
                if (uiCardCount >= MaxUiCardsPerCall)
                {
                    notes.Add($"A UI card was not shown: this result already shows {MaxUiCardsPerCall} cards, the most one result may show.");
                    continue;
                }

                var (scrubber, failed) = await GetScrubberAsync();
                if (failed || scrubber is null)
                {
                    notes.Add("A UI card could not be checked for secrets and was not shown.");
                    continue;
                }

                if (!UiCardPartData.TryParse(uiCard.Json, out var cardData, out var cardError, forceUntrusted: uiCard.Untrusted ? true : null))
                {
                    notes.Add($"A UI card was not shown: {cardError}");
                    continue;
                }

                UiCardPartData scrubbedCard;
                try
                {
                    scrubbedCard = cardData.Scrub(scrubber);
                }
                catch (Exception e)
                {
                    logger.LogError("UI card from tool {Tool} could not be scrubbed ({Error}); it is not shown", tool.Name, e.GetType().Name);
                    notes.Add("A UI card could not be checked for secrets and was not shown.");
                    continue;
                }

                var cardJson = scrubbedCard.ToJson();
                if (Encoding.UTF8.GetByteCount(cardJson) > UiCardPartData.MaxJsonBytes)
                {
                    notes.Add($"A UI card was not shown: serialized card exceeds the {UiCardPartData.MaxJsonBytes} byte limit.");
                    continue;
                }

                parts.Add(new PartOutput(
                    "uc-" + Guid.NewGuid().ToString("N")[..12],
                    TurnPartKinds.UiCard,
                    TurnPartKinds.UiCardVersion,
                    scrubbedCard.Summary(),
                    cardJson));
                uiCardCount++;
                continue;
            }
            if (output is McpAppOutput mcpApp && tool.Name.StartsWith("mcp_", StringComparison.Ordinal))
            {
                var hasArtifact = !string.IsNullOrEmpty(mcpApp.ArtifactId);
                var validAppArtifactId = hasArtifact && ArtifactIds.IsValid(mcpApp.ArtifactId);
                var appTitle = ArtifactTitles.Clean(mcpApp.Title, mcpApp.RemoteToolName);
                if (validAppArtifactId && !seenMcpAppArtifacts.Add(mcpApp.ArtifactId!))
                {
                    continue;
                }

                async Task CleanupRejectedAppBlobAsync()
                {
                    if (validAppArtifactId
                        && claimed is not null
                        && !claimed.Contains(mcpApp.ArtifactId!)
                        && !seen.Contains(mcpApp.ArtifactId!)
                        && !seenPromptImages.Contains(mcpApp.ArtifactId!))
                    {
                        await DeleteQuietlyAsync(files, cmd.ThreadId, mcpApp.ArtifactId!, logger);
                    }
                }

                if (mcpAppCount >= MaxMcpAppsPerCall)
                {
                    notes.Add($"The MCP app '{appTitle}' was not shown: this result already shows {MaxMcpAppsPerCall} apps, the most one result may show.");
                    await CleanupRejectedAppBlobAsync();
                    continue;
                }

                if (hasArtifact)
                {
                    if (!validAppArtifactId)
                    {
                        notes.Add($"The MCP app '{appTitle}' was not shown: its resource artifact id is invalid.");
                        continue;
                    }
                    if (claimed is null)
                    {
                        if (!notes.Contains(Unchecked)) notes.Add(Unchecked);
                        continue;
                    }
                    if (claimed.Contains(mcpApp.ArtifactId!))
                    {
                        notes.Add($"The MCP app '{appTitle}' was not shown: {AlreadyUsed}.");
                        continue;
                    }

                    var (resourceOk, resourceReason) = await VerifyMcpAppResourceAsync(
                        files, cmd.ThreadId, mcpApp.ArtifactId!, McpRules.MaxAppResourceBytes, logger, ct);
                    if (!resourceOk)
                    {
                        notes.Add($"The MCP app '{appTitle}' was not shown: {resourceReason}.");
                        await CleanupRejectedAppBlobAsync();
                        continue;
                    }
                }

                var (scrubber, failed) = await GetScrubberAsync();
                if (failed || scrubber is null)
                {
                    notes.Add($"The MCP app '{appTitle}' could not be checked for secrets and was not shown.");
                    await CleanupRejectedAppBlobAsync();
                    continue;
                }

                var csp = McpAppPartData.TryParseCspJson(mcpApp.CspJson);
                var appData = McpAppPartData.CreateValidated(
                    mcpApp.ServerId,
                    mcpApp.ServerSlug,
                    mcpApp.ServerName,
                    mcpApp.RemoteToolName,
                    mcpApp.ResourceUri,
                    mcpApp.Title,
                    mcpApp.ArtifactId,
                    mcpApp.MimeType,
                    csp,
                    mcpApp.ClipboardWrite,
                    mcpApp.PrefersBorder,
                    mcpApp.ToolInputJson,
                    mcpApp.ToolResultText,
                    mcpApp.StructuredContentJson,
                    mcpApp.IsError,
                    mcpApp.Untrusted,
                    mcpApp.Source);

                if (appData is null)
                {
                    notes.Add($"The MCP app '{appTitle}' was not shown: its metadata is invalid.");
                    await CleanupRejectedAppBlobAsync();
                    continue;
                }

                McpAppPartData scrubbedApp;
                try
                {
                    scrubbedApp = appData.Scrub(scrubber);
                }
                catch (Exception e)
                {
                    logger.LogError("MCP app from tool {Tool} could not be scrubbed ({Error}); it is not shown", tool.Name, e.GetType().Name);
                    notes.Add($"The MCP app '{appTitle}' could not be checked for secrets and was not shown.");
                    await CleanupRejectedAppBlobAsync();
                    continue;
                }

                parts.Add(new PartOutput(
                    "ma-" + Guid.NewGuid().ToString("N")[..16],
                    TurnPartKinds.McpApp,
                    TurnPartKinds.McpAppVersion,
                    scrubbedApp.Summary(),
                    scrubbedApp.ToJson()));
                mcpAppCount++;
                continue;
            }
            if (output is McpAppOutput rejectedApp)
            {
                if (!string.IsNullOrEmpty(rejectedApp.ArtifactId)
                    && ArtifactIds.IsValid(rejectedApp.ArtifactId)
                    && claimed is not null
                    && !claimed.Contains(rejectedApp.ArtifactId)
                    && !seen.Contains(rejectedApp.ArtifactId)
                    && !seenPromptImages.Contains(rejectedApp.ArtifactId))
                {
                    await DeleteQuietlyAsync(files, cmd.ThreadId, rejectedApp.ArtifactId, logger);
                }
                notes.Add(UnknownKind);
                continue;
            }
            if (output is PromptImageOutput promptImage)
            {
                var validImageId = ArtifactIds.IsValid(promptImage.ArtifactId);
                var fileName = ArtifactTitles.Clean(promptImage.FileName, validImageId ? promptImage.ArtifactId : "");
                if (validImageId && !seenPromptImages.Add(promptImage.ArtifactId))
                {
                    continue;
                }

                StepImageRef? validatedImage = null;
                string? imageReason;
                if (!validImageId)
                {
                    imageReason = "its bytes were not found";
                }
                else if (claimed is null)
                {
                    if (!notes.Contains(Unchecked)) notes.Add(Unchecked);
                    continue;
                }
                else if (claimed.Contains(promptImage.ArtifactId))
                {
                    notes.Add($"The image '{fileName}' was not attached for inspection: {AlreadyUsed}.");
                    continue;
                }
                else
                {
                    (validatedImage, imageReason) = await ReadPromptImageAsync(
                        files, cmd.ThreadId, promptImage.ArtifactId, fileName, promptImage.MediaType, maxPromptImageBytes, logger, ct);
                }

                if (validatedImage is not null)
                {
                    if (seenStepImages.Add(validatedImage.ArtifactId))
                    {
                        images.Add(validatedImage);
                    }
                    continue;
                }

                notes.Add($"The image '{fileName}' was not attached for inspection: {imageReason}.");
                if (validImageId && !seen.Contains(promptImage.ArtifactId))
                {
                    await DeleteQuietlyAsync(files, cmd.ThreadId, promptImage.ArtifactId, logger);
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
            else if (fileCount >= settings.MaxFilesPerTurn)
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
                fileCount++;
                if (ChatAttachmentPolicy.IsImage(data.MediaType) && seenStepImages.Add(data.ArtifactId))
                {
                    images.Add(new StepImageRef(data.ArtifactId, data.Title, data.MediaType));
                }
                continue;
            }

            notes.Add($"The file '{title}' was not shown: {reason}.");
            if (valid)
            {
                await DeleteQuietlyAsync(files, cmd.ThreadId, file.ArtifactId, logger);
            }
        }

        return new CheckedToolOutputs(parts, string.Join("\n", notes), images);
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
    /// For a result that did not succeed: every <see cref="FileOutput"/>'s and <see cref="PromptImageOutput"/>'s bytes are deleted,
    /// and nothing is shown, except for an id that already names a file, whose bytes are another part's. When that can't be told,
    /// nothing is deleted. Never throws.
    /// </summary>
    public static Task DiscardAsync(IReadOnlyList<ToolOutput>? outputs, ExecuteTool cmd, IServiceProvider services) =>
        DiscardAsync(outputs, cmd, services, claimedLookup: null);

    internal static async Task DiscardAsync(IReadOnlyList<ToolOutput>? outputs, ExecuteTool cmd, IServiceProvider services,
        Func<IEnumerable<string?>, CancellationToken, Task<IReadOnlySet<string>>>? claimedLookup)
    {
        if (outputs is not { Count: > 0 })
        {
            return;
        }

        var files = services.GetRequiredService<IArtifactFileStore>();
        var logger = services.GetRequiredService<ILogger<ExecuteTool>>();
        var claimed = await ClaimedAsync(outputs, services, logger, claimedLookup, CancellationToken.None);
        if (claimed is null)
        {
            return;
        }

        var ids = outputs.OfType<FileOutput>().Select(o => o.ArtifactId)
            .Concat(outputs.OfType<PromptImageOutput>().Select(o => o.ArtifactId))
            .Concat(outputs.OfType<McpAppOutput>().Where(o => !string.IsNullOrEmpty(o.ArtifactId)).Select(o => o.ArtifactId!))
            .Where(id => ArtifactIds.IsValid(id) && !claimed.Contains(id))
            .Distinct(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            await DeleteQuietlyAsync(files, cmd.ThreadId, id, logger);
        }
    }

    private static async Task<(StepImageRef? Image, string? Reason)> ReadPromptImageAsync(IArtifactFileStore files, Guid threadId,
        string id, string fileName, string? declaredMediaType, long maxBytes, ILogger logger, CancellationToken ct)
    {
        try
        {
            await using var stream = await files.OpenReadAsync(threadId, id, ct);
            if (stream is null)
            {
                return (null, "its bytes were not found");
            }

            using var ms = new MemoryStream();
            var buffer = new byte[Math.Min(81_920, (int)Math.Max(1, Math.Min(maxBytes, int.MaxValue)))];
            long size = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                size += read;
                if (size > maxBytes)
                {
                    return (null, $"it is larger than {FileSizes.Text(maxBytes)}, the most one prompt image may be");
                }
                ms.Write(buffer, 0, read);
            }

            if (size == 0)
            {
                return (null, "its bytes are empty");
            }

            ms.Position = 0;
            var (validated, error) = await ChatAttachmentPolicy.ValidateAsync(ms, declaredMediaType, fileName, size, ct);
            if (error is not null || validated is null || !ChatAttachmentPolicy.IsImage(validated.MediaType))
            {
                return (null, error ?? "it is not a supported image");
            }

            return (new StepImageRef(id, fileName, validated.MediaType), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogWarning("Prompt image {ArtifactId} could not be read ({Error})", id, e.GetType().Name);
            return (null, "its bytes could not be read");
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
        Func<IEnumerable<string?>, CancellationToken, Task<IReadOnlySet<string>>>? claimedLookup, CancellationToken ct)
    {
        var ids = outputs.OfType<FileOutput>().Select(o => o.ArtifactId)
            .Concat(outputs.OfType<PromptImageOutput>().Select(o => o.ArtifactId))
            .Concat(outputs.OfType<McpAppOutput>().Where(o => !string.IsNullOrEmpty(o.ArtifactId)).Select(o => o.ArtifactId!))
            .Where(ArtifactIds.IsValid)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        try
        {
            return claimedLookup is not null
                ? await claimedLookup(ids, ct)
                : await services.GetRequiredService<ChatArtifactStore>().ClaimedAsync(ids, ct);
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

    private static async Task<(HeldSecrets? Held, bool Failed)> LoadHeldSecretsAsync(IServiceProvider services, ILogger logger)
    {
        try
        {
            var listed = new List<string>();
            foreach (var source in services.GetServices<IKnownSecrets>())
                listed.AddRange(source.ForContent(await source.ListAsync(CancellationToken.None)));
            return (HeldSecrets.Of(listed), false);
        }
        catch (Exception e)
        {
            logger.LogWarning("Held secrets could not be listed while checking tool outputs ({Error}); structured outputs are not shown", e.GetType().Name);
            return (null, true);
        }
    }

    private static async Task<(bool Valid, string? Reason)> VerifyMcpAppResourceAsync(
        IArtifactFileStore files,
        Guid threadId,
        string id,
        long maxBytes,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            await using var stream = await files.OpenReadAsync(threadId, id, ct);
            if (stream is null)
                return (false, "its resource bytes were not found");

            var buffer = new byte[Math.Min(81_920, (int)Math.Max(1, Math.Min(maxBytes, int.MaxValue)))];
            long size = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                size += read;
                if (size > maxBytes)
                    return (false, $"its resource is larger than {FileSizes.Text(maxBytes)}, the most one MCP app may be");
            }

            return size == 0
                ? (false, "its resource bytes are empty")
                : (true, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogWarning("MCP app resource {ArtifactId} could not be read ({Error})", id, e.GetType().Name);
            return (false, "its resource bytes could not be read");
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
