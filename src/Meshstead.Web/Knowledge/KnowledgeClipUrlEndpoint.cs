using System.Text;
using Marten;
using Meshstead.Knowledge;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Tools;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Knowledge;

public sealed record ClipKnowledgeUrlRequest(
    string Url,
    string? Path = null,
    string? Title = null,
    IReadOnlyList<string>? Tags = null);

public static class ClipUrlToKnowledgeEndpoint
{
    private const int MaxTitleLength = 200;
    private const int MaxTags = 20;
    private const int MaxTagLength = 64;

    public sealed record ClippedPage(
        string NormalizedPath,
        string Title,
        string SourceUrl,
        string Markdown,
        KnowledgeDocument? Existing);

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

    public static async Task<(ProblemDetails, ClippedPage?)> ValidateAsync(
        ClipKnowledgeUrlRequest req,
        [NotBody] KnowledgeCollection col,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        WebFetchTool webFetch,
        IEnumerable<IKnownSecrets> secrets,
        TimeProvider clock,
        CancellationToken ct)
    {
        var rawUrl = req.Url?.Trim();
        if (string.IsNullOrWhiteSpace(rawUrl))
            return (Refusals.BadRequest("URL is required."), null);

        string? explicitPath = null;
        if (!string.IsNullOrWhiteSpace(req.Path))
        {
            if (!KnowledgeDocument.TryNormalizePath(req.Path, out var normalized, out var pathError))
                return (Refusals.BadRequest(pathError!), null);
            explicitPath = normalized;
        }

        string? explicitTitle = null;
        if (!string.IsNullOrWhiteSpace(req.Title))
        {
            explicitTitle = req.Title.Trim();
            if (explicitTitle.Length > MaxTitleLength)
                return (Refusals.BadRequest($"Title must be at most {MaxTitleLength} characters."), null);
        }

        var tags = NormalizeTags(req.Tags);

        var known = new List<string>();
        try
        {
            foreach (var source in secrets)
                known.AddRange(await source.ListAsync(ct));
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return (Refusals.BadRequest("Could not verify URL against secret guards."), null);
        }

        string? landedHost = null;
        var answer = await webFetch.FetchAsync(rawUrl, known, ct, host => landedHost = host);
        if (answer.Error is { } fetchErr)
        {
            if (answer.Fault == FetchFault.Own)
                return (Refusals.BadRequest(fetchErr), null);

            return (new ProblemDetails
            {
                Status = StatusCodes.Status502BadGateway,
                Title = "Bad Gateway",
                Detail = fetchErr,
            }, null);
        }

        var normalizedUrl = UrlText.Normalize(rawUrl) ?? rawUrl;
        var (bodyText, links) = SplitFetchedPage(answer.Text ?? "");
        var title = explicitTitle ?? DeriveTitle(bodyText, normalizedUrl, landedHost);
        var targetPath = explicitPath ?? DeriveClipPath(title, normalizedUrl);

        if (!KnowledgeDocument.TryNormalizePath(targetPath, out var finalPath, out var derivedPathErr))
            return (Refusals.BadRequest(derivedPathErr!), null);

        var markdown = FormatClippedMarkdown(title, normalizedUrl, clock.GetUtcNow(), tags, bodyText, links);
        if (Encoding.UTF8.GetByteCount(markdown) > KnowledgeDocument.MaxContentBytes)
            return (Refusals.BadRequest($"Clipped document exceeds the {KnowledgeDocument.MaxContentBytes / (1024 * 1024)} MB limit."), null);

        var existing = await knowledge.GetDocumentByPathAsync(caller.OrgId, col.Id, finalPath, ct);
        return (WolverineContinue.NoProblems, new ClippedPage(finalPath, title, normalizedUrl, markdown, existing));
    }

    [WolverinePost("/api/knowledge/collections/{id}/clip-url")]
    public static async Task<(KnowledgeDocumentDetailView, OutgoingMessages)> Post(
        Guid id,
        ClipKnowledgeUrlRequest req,
        [NotBody] ClippedPage clipped,
        [NotBody] KnowledgeCollection col,
        [NotBody] Person caller,
        IDocumentSession session,
        KnowledgeStore knowledge,
        TimeProvider clock,
        CancellationToken ct)
    {
        var (doc, drafts) = KnowledgeIngestion.PrepareDocument(
            caller.OrgId,
            col.Id,
            clipped.NormalizedPath,
            clipped.Title,
            clipped.Markdown,
            "text/markdown",
            clipped.SourceUrl,
            caller.Id,
            clipped.Existing);

        var now = clock.GetUtcNow();
        await knowledge.UpsertDocumentAsync(session, doc, drafts, now, ct);

        return (
            KnowledgeDocumentDetailView.From(doc),
            [new EmbedKnowledgeDocument(caller.OrgId, col.Id, doc.Id, doc.ContentHash)]);
    }

    private static List<string> NormalizeTags(IReadOnlyList<string>? rawTags)
    {
        if (rawTags is null || rawTags.Count == 0)
            return [];

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawTags)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var tag = raw.Trim().TrimStart('#').Trim();
            if (tag.Length == 0 || tag.Length > MaxTagLength) continue;
            if (seen.Add(tag))
            {
                result.Add(tag);
                if (result.Count >= MaxTags) break;
            }
        }
        return result;
    }

    private static (string Body, IReadOnlyList<string> Links) SplitFetchedPage(string text)
    {
        var remaining = text;
        var truncated = false;
        if (remaining.StartsWith(WebFetchTool.CutNotice, StringComparison.Ordinal))
        {
            truncated = true;
            remaining = remaining[WebFetchTool.CutNotice.Length..];
        }

        IReadOnlyList<string> links = [];
        const string linksPrefix = "Links:\n";
        const string textMarker = "\n\nText:\n";

        if (remaining.StartsWith(linksPrefix, StringComparison.Ordinal))
        {
            var markerIdx = remaining.IndexOf(textMarker, linksPrefix.Length, StringComparison.Ordinal);
            if (markerIdx >= 0)
            {
                var linksBlock = remaining[linksPrefix.Length..markerIdx];
                links = [.. linksBlock
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Take(50)];
                remaining = remaining[(markerIdx + textMarker.Length)..];
            }
        }

        var body = remaining.Trim();
        if (truncated)
            body = "> Note: Only the first 2 MB of this page was fetched.\n\n" + body;

        return (body, links);
    }

    private static string DeriveTitle(string bodyText, string url, string? landedHost)
    {
        var firstLine = bodyText
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => !l.StartsWith('>'));

        if (!string.IsNullOrWhiteSpace(firstLine)
            && !string.Equals(firstLine, "(The page has no text.)", StringComparison.Ordinal))
        {
            var cleaned = firstLine.TrimStart('#', ' ').Trim();
            if (cleaned.Length is >= 2 and <= 120)
                return cleaned;
            if (cleaned.Length > 120)
                return cleaned[..120].TrimEnd();
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var parsed))
        {
            var lastSeg = parsed.AbsolutePath
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault();
            if (!string.IsNullOrWhiteSpace(lastSeg))
                return Uri.UnescapeDataString(lastSeg).Trim();
            if (!string.IsNullOrWhiteSpace(parsed.Host))
                return parsed.Host;
        }

        return !string.IsNullOrWhiteSpace(landedHost) ? landedHost : "Clipped page";
    }

    private static string DeriveClipPath(string title, string url)
    {
        var slug = KnowledgeIngestion.Slugify(title);
        if (slug.Length < 2 && Uri.TryCreate(url, UriKind.Absolute, out var parsed))
        {
            slug = KnowledgeIngestion.Slugify($"{parsed.Host} {parsed.AbsolutePath}");
        }
        if (slug.Length < 2)
            slug = "clipped-page";

        return $"clips/{slug}.md";
    }

    private static string FormatClippedMarkdown(
        string title,
        string sourceUrl,
        DateTimeOffset clippedAt,
        IReadOnlyList<string> tags,
        string bodyText,
        IReadOnlyList<string> links)
    {
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.Append("title: ").AppendLine(YamlQuote(title));
        sb.Append("source_url: ").AppendLine(YamlQuote(sourceUrl));
        sb.Append("clipped_at: ").AppendLine(YamlQuote(clippedAt.ToString("O")));
        if (tags.Count > 0)
        {
            sb.AppendLine("tags:");
            foreach (var tag in tags)
                sb.Append("  - ").AppendLine(YamlQuote(tag));
        }
        sb.AppendLine("---");
        sb.AppendLine();
        sb.Append("# ").AppendLine(title);
        sb.AppendLine();
        sb.AppendLine(bodyText);

        if (links.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Links");
            sb.AppendLine();
            foreach (var link in links)
                sb.Append("- ").AppendLine(link);
        }

        return sb.ToString();
    }

    private static string YamlQuote(string value)
    {
        var escaped = value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }
}
