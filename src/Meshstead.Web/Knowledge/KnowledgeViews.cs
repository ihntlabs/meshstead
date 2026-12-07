using System.Text;
using System.Text.RegularExpressions;
using Meshstead.Knowledge;
using Meshstead.Orgs;

namespace Meshstead.Web.Knowledge;

/// <summary>
/// Sanitized source configuration view matching the shared <c>KnowledgeSourceView</c> contract.
/// Never exposes <c>EncryptedAuthToken</c> or <c>WebhookSecretHash</c>.
/// </summary>
public sealed record KnowledgeSourceView(
    string Kind,
    string? DirectoryPath,
    string? GitRepoUrl,
    string? GitBranch,
    string? PathPrefix,
    bool HasAuthToken,
    string? AuthTokenLast4,
    bool HasWebhookSecret,
    IReadOnlyList<string> IgnoreGlobs,
    int SyncIntervalMinutes,
    string? WritebackSubfolder,
    DateTimeOffset? LastSyncedAt,
    string? LastSyncError,
    string? LastSyncSummary)
{
    public static KnowledgeSourceView From(KnowledgeSourceConfig s) => new(
        Kind: s.Kind.ToString().ToLowerInvariant(),
        DirectoryPath: s.DirectoryPath,
        GitRepoUrl: s.GitRepoUrl,
        GitBranch: s.GitBranch,
        PathPrefix: s.PathPrefix,
        HasAuthToken: !string.IsNullOrEmpty(s.EncryptedAuthToken),
        AuthTokenLast4: s.AuthTokenLast4,
        HasWebhookSecret: !string.IsNullOrEmpty(s.WebhookSecretHash),
        IgnoreGlobs: [.. s.IgnoreGlobs],
        SyncIntervalMinutes: s.SyncIntervalMinutes,
        WritebackSubfolder: s.WritebackSubfolder,
        LastSyncedAt: s.LastSyncedAt,
        LastSyncError: s.LastSyncError,
        LastSyncSummary: s.LastSyncSummary);
}

public sealed record KnowledgeCollectionView(
    Guid Id,
    string Slug,
    string Name,
    string Description,
    KnowledgeScopeKind ScopeKind,
    Guid? OwnerPersonId,
    IReadOnlyList<Guid> GroupIds,
    bool CanManage,
    int DocumentCount,
    int ChunkCount,
    long TotalBytes,
    KnowledgeSourceView Source,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static KnowledgeCollectionView From(KnowledgeCollection c, PersonId caller, OrgSnapshot org) => new(
        c.Id,
        c.Slug,
        c.Name,
        c.Description,
        c.ScopeKind,
        c.OwnerPersonId,
        [.. c.GroupIds],
        KnowledgeStore.CanManageCollection(c, caller, org),
        c.DocumentCount,
        c.ChunkCount,
        c.TotalBytes,
        KnowledgeSourceView.From(c.Source),
        c.CreatedAt,
        c.UpdatedAt);
}

public sealed record KnowledgeDocumentSummaryView(
    Guid Id,
    Guid CollectionId,
    string Path,
    string Title,
    string? SourceUrl,
    string ContentType,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Aliases,
    IReadOnlyList<string> Links,
    int ByteCount,
    int ChunkCount,
    DateTimeOffset UpdatedAt)
{
    public static KnowledgeDocumentSummaryView From(KnowledgeDocument d) => new(
        d.Id,
        d.CollectionId,
        d.Path,
        d.Title,
        d.SourceUrl,
        d.ContentType,
        [.. d.Tags],
        [.. d.Aliases],
        [.. d.Links],
        d.ByteCount,
        d.ChunkCount,
        d.UpdatedAt);
}

public sealed record KnowledgeDocumentDetailView(
    Guid Id,
    Guid CollectionId,
    string Path,
    string Title,
    string? SourceUrl,
    string ContentType,
    string Content,
    string ContentHash,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Aliases,
    IReadOnlyList<string> Links,
    int ByteCount,
    int ChunkCount,
    DateTimeOffset UpdatedAt)
{
    public static KnowledgeDocumentDetailView From(KnowledgeDocument d) => new(
        d.Id,
        d.CollectionId,
        d.Path,
        d.Title,
        d.SourceUrl,
        d.ContentType,
        d.Content,
        d.ContentHash,
        [.. d.Tags],
        [.. d.Aliases],
        [.. d.Links],
        d.ByteCount,
        d.ChunkCount,
        d.UpdatedAt);
}

internal static partial class KnowledgeIngestion
{
    public static string InferContentType(string path, string? explicitContentType)
    {
        if (!string.IsNullOrWhiteSpace(explicitContentType))
            return explicitContentType.Trim();

        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".md" or ".markdown" or ".pdf" => "text/markdown",
            ".txt" => "text/plain",
            ".json" => "application/json",
            ".csv" => "text/csv",
            ".html" or ".htm" => "text/html",
            _ => "text/markdown",
        };
    }

    public static (KnowledgeDocument Document, IReadOnlyList<KnowledgeChunkDraft> Drafts) PrepareDocument(
        Guid orgId,
        Guid collectionId,
        string normalizedPath,
        string? explicitTitle,
        string content,
        string? explicitContentType,
        string? sourceUrl,
        Guid updatedBy,
        KnowledgeDocument? existing)
    {
        var contentType = InferContentType(normalizedPath, explicitContentType);
        var fallbackTitle = !string.IsNullOrWhiteSpace(explicitTitle)
            ? explicitTitle.Trim()
            : Path.GetFileNameWithoutExtension(normalizedPath);

        string title;
        List<string> tags;
        List<string> aliases;
        List<string> links;
        string bodyForChunking;

        if (string.Equals(contentType, "text/markdown", StringComparison.OrdinalIgnoreCase))
        {
            var parsed = ObsidianMarkdownParser.Parse(content, fallbackTitle);
            title = !string.IsNullOrWhiteSpace(explicitTitle) ? explicitTitle.Trim() : (parsed.Title ?? fallbackTitle);
            tags = parsed.Tags;
            aliases = parsed.Aliases;
            links = parsed.Links;
            bodyForChunking = parsed.Body;
        }
        else
        {
            title = fallbackTitle;
            tags = [];
            aliases = [];
            links = [];
            bodyForChunking = content;
        }

        if (string.IsNullOrWhiteSpace(title))
            title = normalizedPath;

        var drafts = KnowledgeChunker.Chunk(bodyForChunking);
        var doc = existing ?? new KnowledgeDocument
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            CollectionId = collectionId,
            Path = normalizedPath,
        };

        doc.Title = title;
        doc.SourceUrl = string.IsNullOrWhiteSpace(sourceUrl) ? null : sourceUrl.Trim();
        doc.ContentType = contentType;
        doc.Content = content;
        doc.ContentHash = KnowledgeDocument.ComputeContentHash(content);
        doc.Tags = tags;
        doc.Aliases = aliases;
        doc.Links = links;
        doc.ByteCount = Encoding.UTF8.GetByteCount(content);
        doc.UpdatedBy = updatedBy;

        return (doc, drafts);
    }

    public static bool IsIgnored(string normalizedPath, IReadOnlyList<string> ignoreGlobs)
    {
        foreach (var raw in ignoreGlobs)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var pattern = raw.Trim().Replace('\\', '/').TrimStart('/');
            if (GlobToRegex(pattern).IsMatch(normalizedPath))
                return true;
        }
        return false;
    }

    private static Regex GlobToRegex(string glob)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    if (i + 2 < glob.Length && glob[i + 2] == '/')
                    {
                        sb.Append("(?:.*/)?");
                        i += 2;
                    }
                    else
                    {
                        sb.Append(".*");
                        i++;
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                }
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public static string Slugify(string name)
    {
        var lower = name.Trim().ToLowerInvariant();
        var sb = new StringBuilder(lower.Length);
        var lastDash = false;
        foreach (var c in lower)
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                sb.Append(c);
                lastDash = false;
            }
            else if (!lastDash && sb.Length > 0)
            {
                sb.Append('-');
                lastDash = true;
            }
        }
        var result = sb.ToString().Trim('-');
        if (result.Length > KnowledgeCollection.MaxSlugLength)
            result = result[..KnowledgeCollection.MaxSlugLength].TrimEnd('-');
        return result;
    }
}
