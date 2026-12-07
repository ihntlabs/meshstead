using System.Text;
using System.Text.RegularExpressions;

namespace Meshstead.Knowledge;

/// <summary>A drafted chunk produced by <see cref="KnowledgeChunker"/> before persistence.</summary>
public sealed record KnowledgeChunkDraft(string HeadingPath, int ChunkIndex, string Text);

/// <summary>
/// Heading-aware Markdown splitter (<c>#</c> through <c>####</c>) targeting ~1,000-char chunks with ~150-char overlap,
/// splitting at clean paragraph or sentence boundaries.
/// </summary>
public static partial class KnowledgeChunker
{
    public const int TargetChunkChars = 1_000;
    public const int OverlapChars = 150;

    [GeneratedRegex(@"^(#{1,4})\s+(.+?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex HeadingRegex();

    public static IReadOnlyList<KnowledgeChunkDraft> Chunk(string markdown, int targetChars = TargetChunkChars, int overlapChars = OverlapChars)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return [];

        var sections = SplitByHeadings(markdown);
        var chunks = new List<KnowledgeChunkDraft>();
        var index = 0;

        foreach (var (headingPath, body) in sections)
        {
            var trimmed = body.Trim();
            if (trimmed.Length == 0) continue;

            // Skip heading-only sections when there are other sections with content.
            if (sections.Count > 1 && !trimmed.Contains('\n') && HeadingRegex().IsMatch(trimmed))
                continue;

            if (trimmed.Length <= targetChars)
            {
                chunks.Add(new KnowledgeChunkDraft(headingPath, index++, trimmed));
                continue;
            }

            foreach (var piece in SplitWithOverlap(trimmed, targetChars, overlapChars))
            {
                chunks.Add(new KnowledgeChunkDraft(headingPath, index++, piece));
            }
        }

        return chunks;
    }

    private static List<(string HeadingPath, string Body)> SplitByHeadings(string markdown)
    {
        var sections = new List<(string HeadingPath, string Body)>();
        var stack = new string?[4]; // levels 1..4
        var currentPath = "";
        var sb = new StringBuilder();
        var inFence = false;
        var fenceChar = '\0';

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        foreach (var line in lines)
        {
            var trimmedStart = line.TrimStart();
            if (!inFence && (trimmedStart.StartsWith("```", StringComparison.Ordinal) || trimmedStart.StartsWith("~~~", StringComparison.Ordinal)))
            {
                inFence = true;
                fenceChar = trimmedStart[0];
                sb.AppendLine(line);
                continue;
            }
            if (inFence)
            {
                sb.AppendLine(line);
                if (trimmedStart.Length >= 3 && trimmedStart[0] == fenceChar && trimmedStart.TakeWhile(c => c == fenceChar).Count() >= 3)
                    inFence = false;
                continue;
            }

            var match = HeadingRegex().Match(line);
            if (match.Success)
            {
                if (sb.Length > 0)
                {
                    sections.Add((currentPath, sb.ToString()));
                    sb.Clear();
                }

                var level = match.Groups[1].Value.Length; // 1..4
                var headingText = match.Groups[2].Value.Trim();
                stack[level - 1] = headingText;
                for (var i = level; i < 4; i++) stack[i] = null;
                currentPath = string.Join(" > ", stack.Where(s => !string.IsNullOrEmpty(s)));
                sb.AppendLine(line);
            }
            else
            {
                sb.AppendLine(line);
            }
        }

        if (sb.Length > 0)
            sections.Add((currentPath, sb.ToString()));

        return sections;
    }

    private static IEnumerable<string> SplitWithOverlap(string text, int targetChars, int overlapChars)
    {
        var start = 0;
        while (start < text.Length)
        {
            var remaining = text.Length - start;
            if (remaining <= targetChars)
            {
                var tail = text[start..].Trim();
                if (tail.Length > 0) yield return tail;
                yield break;
            }

            var end = FindSplitBoundary(text, start, start + targetChars);
            var slice = text[start..end].Trim();
            if (slice.Length > 0) yield return slice;

            if (end >= text.Length) yield break;

            var nextStart = Math.Max(start + 1, end - overlapChars);
            // Snap overlap start forward to a whitespace/newline boundary so we don't start mid-word.
            if (nextStart > start + 1 && nextStart < end)
            {
                var ws = text.IndexOfAny([' ', '\n', '\t'], nextStart, end - nextStart);
                if (ws >= 0 && ws + 1 < end) nextStart = ws + 1;
            }
            start = nextStart;
        }
    }

    private static int FindSplitBoundary(string text, int start, int maxEnd)
    {
        var minAcceptable = start + (maxEnd - start) / 2;

        // 1. Prefer paragraph boundary (\n\n)
        var para = text.LastIndexOf("\n\n", maxEnd, maxEnd - minAcceptable, StringComparison.Ordinal);
        if (para > minAcceptable) return para;

        // 2. Sentence boundary (. / ! / ? followed by whitespace or newline)
        for (var i = maxEnd - 1; i > minAcceptable; i--)
        {
            if (text[i] is '.' or '!' or '?' && i + 1 < text.Length && char.IsWhiteSpace(text[i + 1]))
                return i + 1;
        }

        // 3. Single newline
        var nl = text.LastIndexOf('\n', maxEnd - 1, maxEnd - minAcceptable);
        if (nl > minAcceptable) return nl;

        // 4. Word boundary
        var sp = text.LastIndexOf(' ', maxEnd - 1, maxEnd - minAcceptable);
        if (sp > minAcceptable) return sp;

        return maxEnd;
    }
}
