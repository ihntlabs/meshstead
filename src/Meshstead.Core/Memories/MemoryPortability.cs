using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Meshstead.Memories;

/// <summary>Supported formats for importing memories.</summary>
public enum MemoryImportFormat
{
    Auto,
    Json,
    Markdown,
    Text,
}

/// <summary>A single parsed memory candidate prior to deduplication and capacity planning.</summary>
public sealed record MemoryImportCandidate(string Text, string? Agent = null, bool? AllAgents = null);

/// <summary>Status assigned to a candidate during import planning.</summary>
public static class MemoryImportStatus
{
    public const string Add = "add";
    public const string Duplicate = "duplicate";
    public const string TooLong = "too_long";
    public const string OverLimit = "over_limit";
}

/// <summary>One planned item in a memory import preview.</summary>
public sealed record MemoryImportPreviewItem(string Text, string Status, string Agent, bool AllAgents);

/// <summary>Complete plan produced by <see cref="MemoryImportPlanner"/>.</summary>
public sealed record MemoryImportPlan(
    IReadOnlyList<MemoryImportPreviewItem> Items,
    IReadOnlyList<MemoryImportPreviewItem> ToAdd,
    int DuplicateCount,
    int TooLongCount,
    int OverLimitCount,
    int RemainingCapacity)
{
    public int TotalCount => Items.Count;
    public int AddCount => ToAdd.Count;
}

/// <summary>
/// Pure parser for memory imports in JSON (Meshstead export, Hindsight dumps, string arrays, or object arrays),
/// Markdown bullet/checkbox lists, or plain text lines.
/// </summary>
public static partial class MemoryImportParser
{
    public static bool TryParseFormat(string? format, out MemoryImportFormat parsed)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            parsed = MemoryImportFormat.Auto;
            return true;
        }

        switch (format.Trim().ToLowerInvariant())
        {
            case "auto":
                parsed = MemoryImportFormat.Auto;
                return true;
            case "json":
                parsed = MemoryImportFormat.Json;
                return true;
            case "markdown":
            case "md":
                parsed = MemoryImportFormat.Markdown;
                return true;
            case "text":
            case "txt":
                parsed = MemoryImportFormat.Text;
                return true;
            default:
                parsed = default;
                return false;
        }
    }

    public static IReadOnlyList<MemoryImportCandidate> Parse(string? content, string? format = null, bool includeLearned = true)
    {
        if (!TryParseFormat(format, out var parsedFormat))
            throw new FormatException($"Unsupported memory import format '{format}'.");
        return Parse(content, parsedFormat, includeLearned);
    }

    public static IReadOnlyList<MemoryImportCandidate> Parse(string? content, MemoryImportFormat format, bool includeLearned = true)
    {
        if (string.IsNullOrWhiteSpace(content)) return [];

        return format switch
        {
            MemoryImportFormat.Json => ParseJson(content, includeLearned),
            MemoryImportFormat.Markdown or MemoryImportFormat.Text => ParseLines(content),
            MemoryImportFormat.Auto => ParseAuto(content, includeLearned),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
        };
    }

    private static IReadOnlyList<MemoryImportCandidate> ParseAuto(string content, bool includeLearned)
    {
        var trimmed = content.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                return ParseJson(trimmed, includeLearned);
            }
            catch (JsonException)
            {
                // Fall back to line-based parsing if a Markdown/text snippet happens to start with '[' or '{'.
            }
        }

        return ParseLines(content);
    }

    private static IReadOnlyList<MemoryImportCandidate> ParseJson(string content, bool includeLearned)
    {
        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;
        var results = new List<MemoryImportCandidate>();

        if (root.ValueKind == JsonValueKind.Array)
        {
            ParseJsonArray(root, results);
            return results;
        }

        if (root.ValueKind == JsonValueKind.Object)
        {
            if (TryGetPropertyIgnoreCase(root, "memories", out var memoriesProp) && memoriesProp.ValueKind == JsonValueKind.Array)
                ParseJsonArray(memoriesProp, results);
            else if (TryGetPropertyIgnoreCase(root, "items", out var itemsProp) && itemsProp.ValueKind == JsonValueKind.Array)
                ParseJsonArray(itemsProp, results);

            if (includeLearned
                && TryGetPropertyIgnoreCase(root, "learnedMemories", out var learnedProp)
                && learnedProp.ValueKind == JsonValueKind.Array)
            {
                ParseJsonArray(learnedProp, results);
            }
        }

        return results;
    }

    private static void ParseJsonArray(JsonElement arrayElement, List<MemoryImportCandidate> results)
    {
        foreach (var item in arrayElement.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var line = MemoryStore.Line(item.GetString() ?? "");
                if (line.Length > 0) results.Add(new MemoryImportCandidate(line));
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                var rawText = ReadFirstString(item, "text", "content", "fact");
                if (rawText is null) continue;
                var line = MemoryStore.Line(rawText);
                if (line.Length == 0) continue;

                var agent = ReadFirstString(item, "agent");
                bool? allAgents = TryGetPropertyIgnoreCase(item, "allAgents", out var allProp) && allProp.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? allProp.GetBoolean()
                    : null;
                results.Add(new MemoryImportCandidate(line, string.IsNullOrWhiteSpace(agent) ? null : agent.Trim(), allAgents));
            }
        }
    }

    private static IReadOnlyList<MemoryImportCandidate> ParseLines(string content)
    {
        var results = new List<MemoryImportCandidate>();
        var inFence = false;
        var fenceChar = '\0';

        foreach (var rawLine in content.ReplaceLineEndings("\n").Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0) continue;

            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                var currentChar = trimmed[0];
                if (!inFence)
                {
                    inFence = true;
                    fenceChar = currentChar;
                }
                else if (currentChar == fenceChar)
                {
                    inFence = false;
                    fenceChar = '\0';
                }
                continue;
            }

            if (inFence) continue;
            if (Heading().IsMatch(trimmed) || HorizontalRule().IsMatch(trimmed)
                || (trimmed.StartsWith("<!--", StringComparison.Ordinal) && trimmed.EndsWith("-->", StringComparison.Ordinal)))
                continue;

            var stripped = ListPrefix().Replace(trimmed, "");
            var line = MemoryStore.Line(stripped);
            if (line.Length > 0) results.Add(new MemoryImportCandidate(line));
        }

        return results;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? ReadFirstString(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryGetPropertyIgnoreCase(obj, name, out var prop) && prop.ValueKind == JsonValueKind.String)
                return prop.GetString();
        }
        return null;
    }

    [GeneratedRegex(@"^#{1,6}(\s|$)")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^(?:-{3,}|\*{3,}|_{3,})$")]
    private static partial Regex HorizontalRule();

    [GeneratedRegex(@"^(?:[-*]\s+\[[ xX]\]\s+|[-*•]\s+|\d+[.)]\s+)")]
    private static partial Regex ListPrefix();
}

/// <summary>
/// Pure planner that compares import candidates against existing caller memories, target scope,
/// <see cref="MemoryStore.MaxChars"/>, and <see cref="MemoryStore.MaxPerScope"/>.
/// </summary>
public static class MemoryImportPlanner
{
    public static MemoryImportPlan Plan(
        IReadOnlyList<MemoryImportCandidate> candidates,
        IReadOnlyList<Memory> existingMemories,
        bool allAgents,
        string? agentId,
        int maxPerScope = MemoryStore.MaxPerScope,
        int maxChars = MemoryStore.MaxChars)
    {
        var seen = new HashSet<string>(
            existingMemories.Select(m => MemoryStore.Line(m.Text)).Where(t => t.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        var remaining = Math.Max(0, maxPerScope - existingMemories.Count);
        var items = new List<MemoryImportPreviewItem>(candidates.Count);
        var toAdd = new List<MemoryImportPreviewItem>();
        var duplicates = 0;
        var tooLong = 0;
        var overLimit = 0;

        var targetAgent = allAgents ? "" : (agentId?.Trim() ?? "");

        foreach (var candidate in candidates)
        {
            var line = MemoryStore.Line(candidate.Text);
            if (line.Length == 0) continue;

            if (line.Length > maxChars)
            {
                tooLong++;
                items.Add(new MemoryImportPreviewItem(line, MemoryImportStatus.TooLong, targetAgent, allAgents));
                continue;
            }

            if (!seen.Add(line))
            {
                duplicates++;
                items.Add(new MemoryImportPreviewItem(line, MemoryImportStatus.Duplicate, targetAgent, allAgents));
                continue;
            }

            if (toAdd.Count >= remaining)
            {
                overLimit++;
                items.Add(new MemoryImportPreviewItem(line, MemoryImportStatus.OverLimit, targetAgent, allAgents));
                continue;
            }

            var planned = new MemoryImportPreviewItem(line, MemoryImportStatus.Add, targetAgent, allAgents);
            toAdd.Add(planned);
            items.Add(planned);
        }

        return new MemoryImportPlan(items, toAdd, duplicates, tooLong, overLimit, remaining);
    }
}

/// <summary>Exported JSON payload for a person's memories.</summary>
public sealed record MemoryExportDocument(
    int Version,
    DateTimeOffset ExportedAt,
    IReadOnlyList<MemoryExportItem> Memories,
    IReadOnlyList<LearnedMemoryExportItem>? LearnedMemories = null);

public sealed record MemoryExportItem(Guid Id, string Text, string Agent, bool AllAgents, DateTimeOffset At);

public sealed record LearnedMemoryExportItem(Guid Id, string Text, string Agent, DateTimeOffset At, string Home, Guid ThreadId);

/// <summary>Pure formatter for exporting memories as JSON (version 1) or grouped Markdown.</summary>
public static class MemoryExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static string ToJson(
        IReadOnlyList<Memory> memories,
        DateTimeOffset exportedAt,
        IReadOnlyList<LearnedMemory>? learnedMemories = null)
    {
        var doc = new MemoryExportDocument(
            Version: 1,
            ExportedAt: exportedAt,
            Memories: [.. memories.Select(m => new MemoryExportItem(m.Id, m.Text, m.Agent, m.AllAgents, m.At))],
            LearnedMemories: learnedMemories is null
                ? null
                : [.. learnedMemories.Select(l => new LearnedMemoryExportItem(l.Id, l.Text, l.Agent, l.At, l.Home, l.ThreadId))]);

        return JsonSerializer.Serialize(doc, JsonOptions);
    }

    public static string ToMarkdown(
        IReadOnlyList<Memory> memories,
        DateTimeOffset exportedAt,
        IReadOnlyList<LearnedMemory>? learnedMemories = null,
        IReadOnlyDictionary<string, string>? agentNames = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Meshstead Memories");
        sb.AppendLine();
        sb.AppendLine($"<!-- Exported: {exportedAt:O} -->");

        var allAgents = memories.Where(m => m.AllAgents).ToList();
        if (allAgents.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## All Agents");
            sb.AppendLine();
            foreach (var m in allAgents)
                sb.AppendLine($"- {m.Text}");
        }

        var byAgent = memories
            .Where(m => !m.AllAgents)
            .GroupBy(m => m.Agent ?? "", StringComparer.Ordinal)
            .OrderBy(g => ResolveAgentLabel(g.Key, agentNames), StringComparer.OrdinalIgnoreCase);

        foreach (var group in byAgent)
        {
            sb.AppendLine();
            sb.AppendLine($"## {ResolveAgentLabel(group.Key, agentNames)}");
            sb.AppendLine();
            foreach (var m in group)
                sb.AppendLine($"- {m.Text}");
        }

        if (learnedMemories is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("## Learned Memories");
            sb.AppendLine();
            foreach (var l in learnedMemories)
                sb.AppendLine($"- {l.Text}");
        }

        return sb.ToString();
    }

    private static string ResolveAgentLabel(string agentId, IReadOnlyDictionary<string, string>? agentNames)
    {
        if (string.IsNullOrWhiteSpace(agentId)) return "Unassigned Agent";
        if (agentNames is not null && agentNames.TryGetValue(agentId, out var display) && !string.IsNullOrWhiteSpace(display))
            return display;
        return agentId;
    }
}
