using System.IO.Compression;
using System.Text;
using Marten;
using Meshstead.Knowledge;
using Meshstead.Messages;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Knowledge;

public sealed record KnowledgeUploadResult(
    int Uploaded,
    int Skipped,
    IReadOnlyList<string> Errors,
    IReadOnlyList<KnowledgeDocumentSummaryView> Documents);

public static class KnowledgeUploadEndpoint
{
    public const long MaxTotalBytes = 50L * 1024 * 1024; // 50 MB
    public const int MaxFiles = 500;

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".markdown", ".txt", ".json", ".csv", ".html", ".htm",
    };

    public static async Task<(ProblemDetails, KnowledgeCollection?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, col, _) = await KnowledgeAccess.LoadManageableAsync(id, caller, knowledge, snapshots, ct);
        return (problem, col);
    }

    public static async Task<(ProblemDetails, IFormCollection?)> ValidateAsync(
        HttpRequest request,
        CancellationToken ct)
    {
        if (!request.HasFormContentType)
            return (Refusals.BadRequest("Multipart form-data is required."), null);

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(ct);
        }
        catch (InvalidDataException)
        {
            return (Refusals.BadRequest("Invalid multipart upload payload."), null);
        }

        if (form.Files.Count == 0)
            return (Refusals.BadRequest("Select at least one file to upload."), null);

        return (WolverineContinue.NoProblems, form);
    }

    [RequestSizeLimit(MaxTotalBytes + 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxTotalBytes + 1024 * 1024)]
    [WolverinePost("/api/knowledge/collections/{id}/upload")]
    public static async Task<(KnowledgeUploadResult, OutgoingMessages)> Post(
        Guid id,
        [NotBody] IFormCollection form,
        [NotBody] KnowledgeCollection col,
        [NotBody] Person caller,
        IDocumentSession session,
        KnowledgeStore knowledge,
        TimeProvider clock,
        CancellationToken ct)
    {

        var now = clock.GetUtcNow();
        var uploadedDocs = new List<KnowledgeDocument>();
        var errors = new List<string>();
        var skipped = 0;
        long totalBytes = 0;
        var fileCount = 0;

        foreach (var file in form.Files)
        {
            if (file.Length == 0)
            {
                skipped++;
                continue;
            }

            if (totalBytes + file.Length > MaxTotalBytes)
            {
                errors.Add($"Upload exceeds the {MaxTotalBytes / (1024 * 1024)} MB total limit.");
                break;
            }

            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (ext == ".zip")
            {
                try
                {
                    using var ms = new MemoryStream();
                    await file.CopyToAsync(ms, ct);
                    ms.Position = 0;
                    using var archive = new ZipArchive(ms, ZipArchiveMode.Read);

                    foreach (var entry in archive.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                            continue;

                        if (fileCount >= MaxFiles)
                        {
                            errors.Add($"Reached maximum of {MaxFiles} files per upload.");
                            break;
                        }

                        var rawPath = entry.FullName.TrimStart('/', '\\');
                        if (!KnowledgeDocument.TryNormalizePath(rawPath, out var normalized, out var pathErr))
                        {
                            errors.Add($"Rejected unsafe zip entry '{entry.FullName}': {pathErr}");
                            skipped++;
                            continue;
                        }

                        if (KnowledgeIngestion.IsIgnored(normalized, col.Source.IgnoreGlobs))
                        {
                            skipped++;
                            continue;
                        }

                        var entryExt = Path.GetExtension(normalized).ToLowerInvariant();
                        if (entryExt != ".pdf" && !TextExtensions.Contains(entryExt))
                        {
                            skipped++;
                            continue;
                        }

                        var maxEntryBytes = entryExt == ".pdf" ? PdfTextExtractor.MaxPdfBytes : KnowledgeDocument.MaxContentBytes;
                        await using var entryStream = entry.Open();
                        var (bytes, tooLarge) = await ReadCappedAsync(entryStream, maxEntryBytes, ct);
                        if (tooLarge)
                        {
                            errors.Add($"'{normalized}' exceeds the {maxEntryBytes / (1024 * 1024)} MB file size limit.");
                            skipped++;
                            continue;
                        }

                        totalBytes += bytes.Length;
                        if (totalBytes > MaxTotalBytes)
                        {
                            errors.Add($"Uncompressed upload exceeds the {MaxTotalBytes / (1024 * 1024)} MB total limit.");
                            break;
                        }

                        fileCount++;
                        var doc = await IngestFileAsync(
                            normalized, entryExt, bytes, col, caller.Id, session, knowledge, now, errors, ct);
                        if (doc is not null)
                            uploadedDocs.Add(doc);
                        else
                            skipped++;
                    }
                }
                catch (InvalidDataException)
                {
                    errors.Add($"'{file.FileName}' is not a valid ZIP archive.");
                }
            }
            else
            {
                if (fileCount >= MaxFiles)
                {
                    errors.Add($"Reached maximum of {MaxFiles} files per upload.");
                    break;
                }

                var rawPath = Path.GetFileName(file.FileName);
                if (!KnowledgeDocument.TryNormalizePath(rawPath, out var normalized, out var pathErr))
                {
                    errors.Add($"Invalid filename '{file.FileName}': {pathErr}");
                    skipped++;
                    continue;
                }

                if (KnowledgeIngestion.IsIgnored(normalized, col.Source.IgnoreGlobs))
                {
                    skipped++;
                    continue;
                }

                if (ext != ".pdf" && !TextExtensions.Contains(ext))
                {
                    errors.Add($"Unsupported file type '{ext}' for '{normalized}'.");
                    skipped++;
                    continue;
                }

                var maxFileBytes = ext == ".pdf" ? PdfTextExtractor.MaxPdfBytes : KnowledgeDocument.MaxContentBytes;
                await using var stream = file.OpenReadStream();
                var (bytes, tooLarge) = await ReadCappedAsync(stream, maxFileBytes, ct);
                if (tooLarge)
                {
                    errors.Add($"'{normalized}' exceeds the {maxFileBytes / (1024 * 1024)} MB file size limit.");
                    skipped++;
                    continue;
                }

                totalBytes += bytes.Length;
                fileCount++;
                var doc = await IngestFileAsync(
                    normalized, ext, bytes, col, caller.Id, session, knowledge, now, errors, ct);
                if (doc is not null)
                    uploadedDocs.Add(doc);
                else
                    skipped++;
            }
        }

        var outgoing = new OutgoingMessages();
        if (uploadedDocs.Count > 0)
        {
            await knowledge.RecalculateCollectionStatsAsync(
                session, caller.OrgId, col.Id, uploadedDocs, new HashSet<Guid>(), now, ct);

            foreach (var doc in uploadedDocs)
                outgoing.Add(new EmbedKnowledgeDocument(caller.OrgId, col.Id, doc.Id, doc.ContentHash));
        }

        return (
            new KnowledgeUploadResult(
                Uploaded: uploadedDocs.Count,
                Skipped: skipped,
                Errors: errors,
                Documents: [.. uploadedDocs.Select(KnowledgeDocumentSummaryView.From)]),
            outgoing);
    }

    private static async Task<KnowledgeDocument?> IngestFileAsync(
        string normalizedPath,
        string ext,
        byte[] bytes,
        KnowledgeCollection col,
        Guid callerId,
        IDocumentSession session,
        KnowledgeStore knowledge,
        DateTimeOffset now,
        List<string> errors,
        CancellationToken ct)
    {
        string content;
        string? contentType = null;
        if (ext == ".pdf")
        {
            var pdf = PdfTextExtractor.TryExtract(bytes);
            if (!pdf.Success)
            {
                errors.Add($"'{normalizedPath}': {pdf.Error}");
                return null;
            }
            content = pdf.Markdown;
            contentType = "text/markdown";
        }
        else
        {
            content = Encoding.UTF8.GetString(bytes);
        }

        var existing = await knowledge.GetDocumentByPathAsync(col.OrgId, col.Id, normalizedPath, ct);
        var (doc, drafts) = KnowledgeIngestion.PrepareDocument(
            col.OrgId,
            col.Id,
            normalizedPath,
            explicitTitle: null,
            content,
            contentType,
            sourceUrl: null,
            callerId,
            existing);

        await knowledge.UpsertDocumentAsync(session, doc, drafts, now, ct, recomputeStats: false);
        return doc;
    }

    private static async Task<(byte[] Bytes, bool TooLarge)> ReadCappedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > maxBytes)
                return ([], true);
            ms.Write(buffer, 0, read);
        }
        return (ms.ToArray(), false);
    }
}
