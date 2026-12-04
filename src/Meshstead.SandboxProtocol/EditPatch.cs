using System.Globalization;
using System.Text;

namespace Meshstead.Sandbox.Protocol;

/// <summary>
/// Pure exact-match search/replace patcher shared by the sandbox API and client fallback.
/// Produces diagnostic mismatch errors (occurrence line numbers, whitespace/line-ending hints) without mutating
/// anything when a match is missing or ambiguous.
/// </summary>
public static class EditPatch
{
    public sealed record Outcome(
        EditFileOutcome Kind,
        string? UpdatedText,
        int Replacements,
        string? Error = null,
        int? FirstLine = null,
        int? LineDelta = null);

    public static Outcome Apply(string fileText, string path, string oldText, string newText, bool replaceAll)
    {
        if (string.IsNullOrEmpty(oldText))
            return new Outcome(EditFileOutcome.NotFound, null, 0, "Give the exact text to replace in \"old_text\".");

        if (string.Equals(oldText, newText, StringComparison.Ordinal))
            return new Outcome(EditFileOutcome.Identical, null, 0, "\"new_text\" is identical to \"old_text\"; nothing to change.");

        var matchIndices = FindAllIndices(fileText, oldText);
        if (matchIndices.Count == 0)
        {
            var hint = BuildMismatchHint(fileText, oldText);
            var totalLines = CountLines(fileText);
            return new Outcome(
                EditFileOutcome.NotFound,
                null,
                0,
                $"No exact match found for \"old_text\" in {path} ({totalLines.ToString(CultureInfo.InvariantCulture)} {(totalLines == 1 ? "line" : "lines")}).{hint}");
        }

        if (matchIndices.Count > 1 && !replaceAll)
        {
            var lines = string.Join(", ", matchIndices.Take(8).Select(i => LineNumberAt(fileText, i).ToString(CultureInfo.InvariantCulture)));
            var suffix = matchIndices.Count > 8 ? ", ..." : "";
            return new Outcome(
                EditFileOutcome.MultipleMatches,
                null,
                0,
                $"Found {matchIndices.Count.ToString(CultureInfo.InvariantCulture)} occurrences of \"old_text\" in {path} (at lines {lines}{suffix}). "
                + "Include more surrounding context in \"old_text\" to match a single location, or set \"replace_all\": true.");
        }

        var updated = replaceAll
            ? fileText.Replace(oldText, newText, StringComparison.Ordinal)
            : string.Concat(fileText.AsSpan(0, matchIndices[0]), newText, fileText.AsSpan(matchIndices[0] + oldText.Length));

        if (Encoding.UTF8.GetByteCount(updated) > SandboxLimits.MaxFileBytes)
        {
            return new Outcome(
                EditFileOutcome.TooLarge,
                null,
                0,
                $"The edited file would exceed the {SandboxLimits.MaxFileBytes.ToString("N0", CultureInfo.InvariantCulture)}-byte limit.");
        }

        var firstLine = LineNumberAt(fileText, matchIndices[0]);
        var oldLineCount = CountNewlines(oldText);
        var newLineCount = CountNewlines(newText);
        var lineDelta = (newLineCount - oldLineCount) * matchIndices.Count;
        return new Outcome(EditFileOutcome.Applied, updated, matchIndices.Count, FirstLine: firstLine, LineDelta: lineDelta);
    }

    private static List<int> FindAllIndices(string text, string pattern)
    {
        var indices = new List<int>();
        var pos = 0;
        while (pos <= text.Length - pattern.Length)
        {
            var found = text.IndexOf(pattern, pos, StringComparison.Ordinal);
            if (found < 0) break;
            indices.Add(found);
            pos = found + pattern.Length;
        }
        return indices;
    }

    private static string BuildMismatchHint(string fileText, string oldText)
    {
        var normalizedFile = fileText.Replace("\r\n", "\n", StringComparison.Ordinal);
        var normalizedOld = oldText.Replace("\r\n", "\n", StringComparison.Ordinal);
        var crlfIdx = normalizedFile.IndexOf(normalizedOld, StringComparison.Ordinal);
        if (crlfIdx >= 0)
        {
            var line = LineNumberAt(normalizedFile, crlfIdx);
            return $" Hint: line endings differ (CRLF vs LF) near line {line.ToString(CultureInfo.InvariantCulture)}.";
        }

        var oldLines = SplitLinesTrimmed(normalizedOld);
        if (oldLines.Length == 0) return " Read the file to check exact text, indentation, and line endings.";

        var fileLines = normalizedFile.Split('\n');
        for (var i = 0; i <= fileLines.Length - oldLines.Length; i++)
        {
            var matched = true;
            for (var j = 0; j < oldLines.Length; j++)
            {
                if (!string.Equals(fileLines[i + j].Trim(), oldLines[j], StringComparison.Ordinal))
                {
                    matched = false;
                    break;
                }
            }
            if (matched)
                return $" Hint: found a match differing only in leading/trailing whitespace at line {(i + 1).ToString(CultureInfo.InvariantCulture)}.";
        }

        return " Read the file to check exact text, indentation, and line endings.";
    }

    private static string[] SplitLinesTrimmed(string text)
    {
        var lines = text.Split('\n');
        var end = lines.Length;
        while (end > 0 && string.IsNullOrWhiteSpace(lines[end - 1])) end--;
        var start = 0;
        while (start < end && string.IsNullOrWhiteSpace(lines[start])) start++;
        if (start >= end) return [];
        var trimmed = new string[end - start];
        for (var i = start; i < end; i++) trimmed[i - start] = lines[i].Trim();
        return trimmed;
    }

    private static int LineNumberAt(string text, int index)
    {
        var line = 1;
        for (var i = 0; i < index && i < text.Length; i++)
        {
            if (text[i] == '\n') line++;
        }
        return line;
    }

    private static int CountNewlines(string text)
    {
        var count = 0;
        foreach (var ch in text)
        {
            if (ch == '\n') count++;
        }
        return count;
    }

    private static int CountLines(string text)
    {
        if (text.Length == 0) return 0;
        var count = CountNewlines(text);
        return text.EndsWith('\n') ? count : count + 1;
    }
}
