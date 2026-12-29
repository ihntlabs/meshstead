using System.Text;
using Marten;
using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Knowledge;

/// <summary>Result of syncing a <see cref="KnowledgeCollection"/> from an external source.</summary>
public sealed record KnowledgeSyncResult(
    int Upserted,
    int Unchanged,
    int Deleted,
    IReadOnlyList<string> Errors,
    DateTimeOffset SyncedAt);

/// <summary>Dispatches background embedding jobs for upserted knowledge documents.</summary>
public interface IKnowledgeEmbeddingDispatcher
{
    ValueTask DispatchEmbedAsync(Guid orgId, Guid collectionId, Guid documentId, string contentHash, CancellationToken ct);

    /// <summary>Publishes <c>EmbedKnowledgeDocument</c> inside <paramref name="session"/>'s outbox when supported.</summary>
    ValueTask DispatchEmbedAsync(IDocumentSession session, Guid orgId, Guid collectionId, Guid documentId, string contentHash, CancellationToken ct) =>
        DispatchEmbedAsync(orgId, collectionId, documentId, contentHash, ct);
}

/// <summary>Result of validating an external Git repository URL against SSRF / network policy.</summary>
public sealed record GitUrlValidationResult(
    bool Allowed,
    string? Error,
    string? Host = null,
    int? Port = null,
    string? PinnedIp = null);

/// <summary>Validates external Git repository URLs against SSRF / network policy.</summary>
public interface IKnowledgeGitUrlValidator
{
    Task<GitUrlValidationResult> ValidateAsync(Guid orgId, string? gitRepoUrl, CancellationToken ct);
}

/// <summary>
/// Exposes decrypted Knowledge source PATs to <see cref="IKnownSecrets"/> so agent outputs and logs never leak them.
/// </summary>
public sealed class KnowledgeSourceKnownSecrets(IServiceScopeFactory scopes) : IKnownSecrets
{
    public int ContentFloor => SecretForms.ContentMinLength;

    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<KnowledgeStore>();
        var protector = scope.ServiceProvider.GetRequiredService<ISecretProtector>();

        var encryptedTokens = await store.ListAllEncryptedAuthTokensAsync(ct);
        var secrets = new List<string>(encryptedTokens.Count);
        foreach (var enc in encryptedTokens)
        {
            if (protector.TryUnprotect(enc, out var plain) && !string.IsNullOrEmpty(plain))
                secrets.Add(plain);
        }
        return secrets;
    }
}

/// <summary>
/// Shared directory scanning, parsing, SHA-256 delta upsert, and delete propagation
/// used by both <see cref="DirectoryKnowledgeSyncer"/> and <see cref="GitKnowledgeSyncer"/>.
/// </summary>
internal static class KnowledgeDirectoryScanner
{
    private static readonly Dictionary<string, string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".md"] = "text/markdown",
        [".txt"] = "text/plain",
        [".json"] = "application/json",
        [".csv"] = "text/csv",
        [".html"] = "text/html",
        [".pdf"] = "application/pdf",
    };

    public static async Task<KnowledgeSyncResult> ScanAndSyncAsync(
        IDocumentSession session,
        KnowledgeStore store,
        KnowledgeCollection collection,
        string canonicalRoot,
        KnowledgeSyncOptions options,
        IKnowledgeEmbeddingDispatcher? embedder,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var errors = new List<string>();
        var upserted = 0;
        var unchanged = 0;
        var deleted = 0;
        var toEmbed = new List<(Guid DocumentId, string ContentHash)>();

        var existingDocs = await store.ListAllDocumentsInCollectionAsync(collection.OrgId, collection.Id, ct);
        var existingByPath = existingDocs.ToDictionary(d => d.Path, StringComparer.Ordinal);
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);

        var files = EnumerateSafeFiles(canonicalRoot, collection.Source.IgnoreGlobs, options.MaxFilesPerSync, errors, ct);

        foreach (var (fullPath, relPath, ext) in files)
        {
            ct.ThrowIfCancellationRequested();

            if (!KnowledgeDocument.TryNormalizePath(relPath, out var normalizedPath, out var pathError))
            {
                errors.Add($"{relPath}: {pathError}");
                continue;
            }

            if (!KnowledgeSyncOptions.IsEntryInsideRoot(fullPath, canonicalRoot, out var resolvedFilePath))
            {
                // Skip symlinks that escape the root.
                continue;
            }

            seenPaths.Add(normalizedPath);

            try
            {
                var fi = new FileInfo(resolvedFilePath);
                if (fi.Length > options.MaxFileBytes)
                {
                    errors.Add($"{normalizedPath}: exceeds max file size ({options.MaxFileBytes} bytes).");
                    continue;
                }

                string title;
                string content;
                string contentType = SupportedExtensions[ext];
                List<string> tags = [];
                List<string> aliases = [];
                List<string> links = [];

                var fallbackTitle = Path.GetFileNameWithoutExtension(normalizedPath);

                if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    var bytes = await File.ReadAllBytesAsync(resolvedFilePath, ct);
                    var pdf = PdfTextExtractor.TryExtract(bytes);
                    if (!pdf.Success)
                    {
                        errors.Add($"{normalizedPath}: {pdf.Error}");
                        continue;
                    }
                    title = fallbackTitle;
                    content = pdf.Markdown;
                }
                else
                {
                    var raw = await File.ReadAllTextAsync(resolvedFilePath, Encoding.UTF8, ct);
                    if (ext.Equals(".md", StringComparison.OrdinalIgnoreCase))
                    {
                        var parsed = ObsidianMarkdownParser.Parse(raw, fallbackTitle);
                        title = string.IsNullOrWhiteSpace(parsed.Title) ? fallbackTitle : parsed.Title;
                        content = parsed.Body;
                        tags = parsed.Tags;
                        aliases = parsed.Aliases;
                        links = parsed.Links;
                    }
                    else
                    {
                        title = fallbackTitle;
                        content = raw;
                    }
                }

                var byteCount = Encoding.UTF8.GetByteCount(content);
                if (byteCount > KnowledgeDocument.MaxContentBytes)
                {
                    errors.Add($"{normalizedPath}: extracted content exceeds {KnowledgeDocument.MaxContentBytes} bytes.");
                    continue;
                }

                var contentHash = KnowledgeDocument.ComputeContentHash(content);
                if (existingByPath.TryGetValue(normalizedPath, out var existing)
                    && string.Equals(existing.ContentHash, contentHash, StringComparison.Ordinal)
                    && string.Equals(existing.Title, title, StringComparison.Ordinal)
                    && existing.Tags.SequenceEqual(tags)
                    && existing.Aliases.SequenceEqual(aliases)
                    && existing.Links.SequenceEqual(links))
                {
                    unchanged++;
                    continue;
                }

                var doc = existing ?? new KnowledgeDocument
                {
                    Id = Guid.NewGuid(),
                    OrgId = collection.OrgId,
                    CollectionId = collection.Id,
                    Path = normalizedPath,
                };

                doc.Title = title;
                doc.ContentType = contentType;
                doc.Content = content;
                doc.ContentHash = contentHash;
                doc.Tags = tags;
                doc.Aliases = aliases;
                doc.Links = links;
                doc.ByteCount = byteCount;
                doc.UpdatedBy = null;

                var drafts = KnowledgeChunker.Chunk(content);
                await store.UpsertDocumentAsync(session, doc, drafts, now, ct, recomputeStats: false);
                toEmbed.Add((doc.Id, doc.ContentHash));
                upserted++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"{normalizedPath}: {ex.Message}");
            }
        }

        // Delete documents that no longer exist in the source.
        foreach (var existing in existingDocs)
        {
            if (!seenPaths.Contains(existing.Path))
            {
                await store.DeleteDocumentAsync(session, collection.OrgId, existing.Id, now, ct, recomputeStats: false);
                deleted++;
            }
        }

        await session.SaveChangesAsync(ct);

        var lastSyncError = errors.Count > 0 ? string.Join("; ", errors.Take(5)) : null;
        var lastSyncSummary = $"Upserted {upserted}, unchanged {unchanged}, deleted {deleted}" +
            (errors.Count > 0 ? $", {errors.Count} error(s)" : "");

        await store.FinalizeSyncCollectionAsync(session, collection.OrgId, collection.Id, now, col =>
        {
            col.Source.LastSyncedAt = now;
            col.Source.LastSyncError = lastSyncError;
            col.Source.LastSyncSummary = lastSyncSummary;
        }, ct);

        if (embedder is not null)
        {
            foreach (var (docId, hash) in toEmbed)
            {
                await embedder.DispatchEmbedAsync(session, collection.OrgId, collection.Id, docId, hash, ct);
            }
        }

        await session.SaveChangesAsync(ct);

        return new KnowledgeSyncResult(upserted, unchanged, deleted, errors, now);
    }

    private static List<(string FullPath, string RelPath, string Ext)> EnumerateSafeFiles(
        string canonicalRoot,
        IReadOnlyList<string> ignoreGlobs,
        int maxFiles,
        List<string> errors,
        CancellationToken ct)
    {
        var results = new List<(string FullPath, string RelPath, string Ext)>();
        var stack = new Stack<string>();
        stack.Push(canonicalRoot);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(dir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                errors.Add($"{dir}: {ex.Message}");
                continue;
            }

            foreach (var subDir in subDirs)
            {
                if (!KnowledgeSyncOptions.IsEntryInsideRoot(subDir, canonicalRoot, out var resolvedSub))
                    continue;

                var relSub = Path.GetRelativePath(canonicalRoot, subDir).Replace('\\', '/');
                // Check both "dir/" and "dir/sentinel" so globs like ".obsidian/**" skip the whole directory immediately.
                if (KnowledgeGlobMatcher.IsIgnored(relSub + "/_", ignoreGlobs)
                    || KnowledgeGlobMatcher.IsIgnored(relSub, ignoreGlobs))
                    continue;

                stack.Push(resolvedSub);
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                errors.Add($"{dir}: {ex.Message}");
                continue;
            }

            foreach (var file in files)
            {
                var ext = Path.GetExtension(file);
                if (!SupportedExtensions.ContainsKey(ext))
                    continue;

                var relFile = Path.GetRelativePath(canonicalRoot, file).Replace('\\', '/');
                if (KnowledgeGlobMatcher.IsIgnored(relFile, ignoreGlobs))
                    continue;

                if (results.Count >= maxFiles)
                {
                    errors.Add($"Sync reached the maximum of {maxFiles} files.");
                    return results;
                }

                results.Add((file, relFile, ext));
            }
        }

        return results;
    }
}
