using System.Globalization;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Meshstead.Tools;

namespace Meshstead.Artifacts;

/// <summary>
/// Pure helper reconstructing prompt tool-output text from stored preview + content reference metadata
/// and a batch-hydrated <see cref="HydratedToolOutput"/> dictionary.
/// </summary>
public static class ToolOutputHydrator
{
    public const int DefaultMaxResultChars = 64_000;
    public const int DefaultInlineResultChars = 4_096;
    public const int DefaultPreviewChars = 1_024;
    public const string ExpiredNoticeSuffix = "expired under organization retention policy; preview shown above.]";

    public static bool IsExpiredHydratedContent(string? content) =>
        content is not null && content.EndsWith(ExpiredNoticeSuffix, StringComparison.Ordinal);

    /// <summary>At most <paramref name="max"/> characters of <paramref name="text"/>, never ending on half of a surrogate pair.</summary>
    public static string Cut(string text, int max) =>
        max <= 0 ? "" : text.Length <= max ? text : text[..TextCuts.End(text, max)];

    /// <summary>
    /// Formats the trailing cut notice for a result exceeding its prompt cap.
    /// </summary>
    public static string FormatCutNotice(
        int? cap,
        string? artifactId,
        int keptChars,
        int totalChars,
        bool artifactCut,
        bool includeReadHint = false)
    {
        static string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);
        var at = cap is { } c ? $"Result cut at {N(c)} characters." : "Result truncated.";
        if (string.IsNullOrEmpty(artifactId))
            return $"[{at}]";
        var saved = artifactCut
            ? $"The first {N(keptChars)} of its {N(totalChars)} characters are saved as artifact {artifactId}."
            : $"All {N(totalChars)} characters are saved as artifact {artifactId}.";
        return includeReadHint
            ? $"[{at} {saved} Call artifact_read(id: \"{artifactId}\") to inspect.]"
            : $"[{at} {saved}]";
    }

    /// <summary>
    /// Formats the post-purge notice appended to the stored preview when an offloaded artifact has expired or is unavailable.
    /// </summary>
    public static string FormatExpiredNotice(int? contentLength) =>
        contentLength is { } len
            ? $"[Full tool output ({len.ToString("N0", CultureInfo.InvariantCulture)} characters) expired under organization retention policy; preview shown above.]"
            : "[Full tool output expired under organization retention policy; preview shown above.]";

    /// <summary>
    /// Reconstructs the prompt text for a single tool call.
    /// </summary>
    public static string HydrateText(
        string? content,
        string? contentId,
        int? contentLength,
        bool truncated,
        int? cutAtChars,
        IReadOnlyDictionary<string, HydratedToolOutput>? hydratedLookup,
        int defaultMaxResultChars = DefaultMaxResultChars,
        bool includeReadHint = false)
    {
        var raw = content ?? "";
        if (string.IsNullOrEmpty(contentId))
            return raw;

        if (hydratedLookup is not null && hydratedLookup.TryGetValue(contentId, out var hydrated))
        {
            if (!truncated)
                return hydrated.Text;

            var effectiveCap = cutAtChars is > 0 ? cutAtChars.Value : defaultMaxResultChars;
            var slice = Cut(hydrated.Text, effectiveCap);
            int? noticeCap = cutAtChars is null && includeReadHint && hydrated.Text.Length <= effectiveCap
                ? null
                : effectiveCap;
            var notice = FormatCutNotice(noticeCap, hydrated.Id, hydrated.Text.Length, hydrated.Length, hydrated.Cut, includeReadHint);
            return string.IsNullOrEmpty(slice) ? notice : $"{slice}\n{notice}";
        }

        var preview = StripTrailingSavedArtifactNotice(raw);
        var expired = FormatExpiredNotice(contentLength);
        return string.IsNullOrEmpty(preview) ? expired : $"{preview}\n{expired}";
    }

    /// <summary>
    /// Strips any trailing <c>[Result cut at ... saved as artifact ...]</c> line from <paramref name="preview"/>
    /// so the model is never instructed to call <c>artifact_read</c> on a purged artifact ID.
    /// </summary>
    public static string StripTrailingSavedArtifactNotice(string preview)
    {
        if (string.IsNullOrEmpty(preview))
            return "";

        var lastNewline = preview.LastIndexOf('\n');
        var tail = lastNewline >= 0 ? preview[(lastNewline + 1)..] : preview;
        if ((tail.StartsWith("[Result cut at ", StringComparison.Ordinal) || tail.StartsWith("[Result truncated.", StringComparison.Ordinal))
            && tail.Contains("saved as artifact ", StringComparison.Ordinal)
            && tail.EndsWith(']'))
        {
            return lastNewline >= 0 ? preview[..lastNewline] : "";
        }

        return preview;
    }

    /// <summary>Collects distinct non-empty <see cref="StepCall.ContentId"/>s from non-withheld calls.</summary>
    public static IReadOnlyList<string> CollectContentIds(IEnumerable<TurnStepRecord> steps)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in steps)
        {
            foreach (var call in step.Calls)
            {
                if (!StepWithholding.IsWithheld(call)
                    && !string.IsNullOrEmpty(call.ContentId)
                    && seen.Add(call.ContentId))
                {
                    ids.Add(call.ContentId);
                }
            }
        }
        return ids;
    }

    /// <summary>
    /// Clones steps containing offloaded calls and hydrates each non-withheld call's <see cref="StepCall.Content"/>
    /// without mutating input records.
    /// </summary>
    public static List<TurnStepRecord> HydrateSteps(
        IReadOnlyList<TurnStepRecord> steps,
        IReadOnlyDictionary<string, HydratedToolOutput> hydratedLookup,
        int defaultMaxResultChars = DefaultMaxResultChars)
    {
        var result = new List<TurnStepRecord>(steps.Count);
        foreach (var step in steps)
        {
            if (!step.Calls.Any(c => !StepWithholding.IsWithheld(c) && !string.IsNullOrEmpty(c.ContentId)))
            {
                result.Add(step);
                continue;
            }

            result.Add(new TurnStepRecord
            {
                Id = step.Id,
                ThreadId = step.ThreadId,
                TurnId = step.TurnId,
                Step = step.Step,
                Agent = step.Agent,
                InReplyTo = step.InReplyTo,
                Text = step.Text,
                Reasoning = step.Reasoning,
                ReasoningItems = step.ReasoningItems,
                ReasoningSource = step.ReasoningSource,
                Provider = step.Provider,
                Version = step.Version,
                Calls = [.. step.Calls.Select(c =>
                {
                    if (StepWithholding.IsWithheld(c) || string.IsNullOrEmpty(c.ContentId))
                        return c;

                    return new StepCall
                    {
                        CallId = c.CallId,
                        Tool = c.Tool,
                        ArgumentsJson = c.ArgumentsJson,
                        State = c.State,
                        Outcome = c.Outcome,
                        Content = HydrateText(c.Content, c.ContentId, c.ContentLength, c.Truncated, c.CutAtChars, hydratedLookup, defaultMaxResultChars),
                        Scope = c.Scope,
                        Truncated = c.Truncated,
                        Withheld = c.Withheld,
                        ApprovedBy = c.ApprovedBy,
                        ApprovedMode = c.ApprovedMode,
                        Images = c.Images is { Count: > 0 } ? [.. c.Images] : null,
                        ContentId = c.ContentId,
                        ContentLength = c.ContentLength,
                        CutAtChars = c.CutAtChars,
                    };
                })],
            });
        }
        return result;
    }

    /// <summary>Collects distinct non-empty <see cref="SubagentCall.ContentId"/>s from non-withheld subagent calls.</summary>
    public static IReadOnlyList<string> CollectSubagentContentIds(IEnumerable<SubagentStepRecord> steps)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in steps)
        {
            foreach (var call in step.Calls)
            {
                if (!call.Withheld
                    && !string.IsNullOrEmpty(call.ContentId)
                    && seen.Add(call.ContentId))
                {
                    ids.Add(call.ContentId);
                }
            }
        }
        return ids;
    }

    /// <summary>
    /// Clones subagent steps containing offloaded calls and hydrates each non-withheld call's <see cref="SubagentCall.Content"/>
    /// without mutating input records.
    /// </summary>
    public static List<SubagentStepRecord> HydrateSubagentSteps(
        IReadOnlyList<SubagentStepRecord> steps,
        IReadOnlyDictionary<string, HydratedToolOutput> hydratedLookup,
        int defaultMaxResultChars = DefaultMaxResultChars,
        bool includeReadHint = true)
    {
        var result = new List<SubagentStepRecord>(steps.Count);
        foreach (var step in steps)
        {
            if (!step.Calls.Any(c => !c.Withheld && !string.IsNullOrEmpty(c.ContentId)))
            {
                result.Add(step);
                continue;
            }

            result.Add(new SubagentStepRecord
            {
                Id = step.Id,
                RunId = step.RunId,
                OrgId = step.OrgId,
                RoomId = step.RoomId,
                ParentThreadId = step.ParentThreadId,
                Step = step.Step,
                AssistantText = step.AssistantText,
                Reasoning = step.Reasoning,
                Usage = step.Usage,
                At = step.At,
                Calls = [.. step.Calls.Select(c =>
                {
                    if (c.Withheld || string.IsNullOrEmpty(c.ContentId))
                        return c;

                    return new SubagentCall
                    {
                        CallId = c.CallId,
                        Tool = c.Tool,
                        ArgumentsJson = c.ArgumentsJson,
                        Outcome = c.Outcome,
                        Content = HydrateText(c.Content, c.ContentId, c.ContentLength, c.Truncated, c.CutAtChars, hydratedLookup, defaultMaxResultChars, includeReadHint),
                        Scope = c.Scope,
                        Truncated = c.Truncated,
                        Withheld = c.Withheld,
                        SpawnedChildRunId = c.SpawnedChildRunId,
                        ContentId = c.ContentId,
                        ContentLength = c.ContentLength,
                        CutAtChars = c.CutAtChars,
                    };
                })],
            });
        }
        return result;
    }
}
