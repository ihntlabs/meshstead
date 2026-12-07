using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Meshstead.Knowledge;

/// <summary>Who can access a <see cref="KnowledgeCollection"/>.</summary>
public enum KnowledgeScopeKind
{
    Org = 0,
    Group = 1,
    Personal = 2,
}

/// <summary>How documents enter a <see cref="KnowledgeCollection"/>.</summary>
public enum KnowledgeSourceKind
{
    Manual = 0,
    Directory = 1,
    Git = 2,
}

/// <summary>
/// Source and sync configuration for a <see cref="KnowledgeCollection"/>.
/// <see cref="ToString"/> omits <see cref="EncryptedAuthToken"/> and <see cref="WebhookSecretHash"/>.
/// </summary>
public sealed class KnowledgeSourceConfig
{
    public KnowledgeSourceKind Kind { get; set; } = KnowledgeSourceKind.Manual;
    public string? DirectoryPath { get; set; }
    public string? GitRepoUrl { get; set; }
    public string? GitBranch { get; set; }
    public string? PathPrefix { get; set; }
    public string? EncryptedAuthToken { get; set; }
    public string? AuthTokenLast4 { get; set; }
    public string? WebhookSecretHash { get; set; }
    public string? EncryptedWebhookSecret { get; set; }
    public List<string> IgnoreGlobs { get; set; } = [".obsidian/**", ".trash/**", ".git/**", "node_modules/**"];
    public int SyncIntervalMinutes { get; set; } = 15;
    public string? WritebackSubfolder { get; set; }
    public DateTimeOffset? LastSyncedAt { get; set; }
    public string? LastSyncError { get; set; }
    public string? LastSyncSummary { get; set; }

    public override string ToString() =>
        $"KnowledgeSourceConfig {{ Kind = {Kind}, DirectoryPath = {DirectoryPath}, GitRepoUrl = {GitRepoUrl}, GitBranch = {GitBranch}, PathPrefix = {PathPrefix}, AuthTokenLast4 = {AuthTokenLast4}, SyncIntervalMinutes = {SyncIntervalMinutes}, LastSyncedAt = {LastSyncedAt} }}";
}

/// <summary>A scoped collection of indexed knowledge documents.</summary>
public sealed partial class KnowledgeCollection
{
    public const int MinSlugLength = 2;
    public const int MaxSlugLength = 64;
    public const int MaxNameLength = 100;
    public const int MaxDescriptionLength = 500;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public KnowledgeScopeKind ScopeKind { get; set; } = KnowledgeScopeKind.Org;
    public Guid? OwnerPersonId { get; set; }
    public List<Guid> GroupIds { get; set; } = [];
    public KnowledgeSourceConfig Source { get; set; } = new();
    public int DocumentCount { get; set; }
    public int ChunkCount { get; set; }
    public long TotalBytes { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    [GeneratedRegex("^[a-z0-9-]{2,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex SlugRegex();

    public static bool IsValidSlug(string? slug) =>
        !string.IsNullOrEmpty(slug) && SlugRegex().IsMatch(slug);
}

/// <summary>A single document stored inside a <see cref="KnowledgeCollection"/>.</summary>
public sealed class KnowledgeDocument
{
    public const int MaxPathLength = 300;
    public const int MaxContentBytes = 2 * 1024 * 1024; // 2 MB UTF-8

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid CollectionId { get; set; }
    public string Path { get; set; } = "";
    public string Title { get; set; } = "";
    public string? SourceUrl { get; set; }
    public string ContentType { get; set; } = "text/markdown";
    public string Content { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public List<string> Aliases { get; set; } = [];
    public List<string> Links { get; set; } = [];
    public int ByteCount { get; set; }
    public int ChunkCount { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Guid? UpdatedBy { get; set; }

    /// <summary>
    /// Normalizes backslashes to forward slashes and validates that the path is relative, non-empty,
    /// at most <see cref="MaxPathLength"/> characters, has no leading slash, and contains no <c>..</c> segments.
    /// </summary>
    public static bool TryNormalizePath(string? raw, out string normalized, out string? error)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Path is required.";
            return false;
        }

        var candidate = raw.Trim().Replace('\\', '/');
        if (candidate.Length > MaxPathLength)
        {
            error = $"Path must be at most {MaxPathLength} characters.";
            return false;
        }

        if (candidate.StartsWith('/'))
        {
            error = "Path must not start with '/'.";
            return false;
        }

        if (candidate.IndexOf('\0') >= 0)
        {
            error = "Path contains invalid null character.";
            return false;
        }

        var segments = candidate.Split('/');
        foreach (var seg in segments)
        {
            if (seg.Length == 0 || seg is "." or "..")
            {
                error = "Path must not contain empty, '.', or '..' segments.";
                return false;
            }
        }

        normalized = candidate;
        error = null;
        return true;
    }

    /// <summary>Computes the lowercase SHA-256 hex digest of UTF-8 <paramref name="content"/>.</summary>
    public static string ComputeContentHash(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
}

/// <summary>An indexed chunk of a <see cref="KnowledgeDocument"/> with optional embedding vector.</summary>
public sealed class KnowledgeChunk
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid CollectionId { get; set; }
    public Guid DocumentId { get; set; }
    public string DocumentPath { get; set; } = "";
    public string DocumentTitle { get; set; } = "";
    public string HeadingPath { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public int ChunkIndex { get; set; }
    public string Text { get; set; } = "";
    public float[]? Embedding { get; set; }
    public string? EmbeddingKey { get; set; }
}
