using System.Globalization;
using Meshstead.Rooms;
using Microsoft.Extensions.AI;

namespace Meshstead.Turns;

/// <summary>Result of zero-LLM old-tool-output pruning on a sequence of woven steps.</summary>
public sealed record ToolPruneResult(IReadOnlyList<TurnStepRecord> Steps, int PrunedCalls, int SavedChars);

/// <summary>Result of bounding old <see cref="DataContent"/> attachments in a built prompt.</summary>
public sealed record AttachmentPruneResult(IList<ChatMessage> Messages, int PrunedAttachments, long SavedBytes);

/// <summary>
/// Zero-LLM context pruning: replaces stale tool outputs in older steps with a compact placeholder while leaving
/// the newest <c>keepRecentSteps</c> steps, tool-call arguments, reasoning, and withheld markers untouched.
/// Never mutates the caller's <see cref="TurnStepRecord"/> instances.
/// </summary>
public static class ToolOutputPruner
{
    public const string ClearedOutput = "[Old tool output cleared to save context space]";
    public const string ArchivedOutputPrefix = "[Tool output from ";

    public static string ArchivedOutputNotice(string toolName, int originalChars, string artifactId) =>
        $"[Tool output from {toolName} ({originalChars.ToString("N0", CultureInfo.InvariantCulture)} chars) archived to artifact {artifactId}. Call artifact_read(id: \"{artifactId}\") to inspect.]";

    /// <summary>
    /// Collects all prunable <see cref="StepCall"/>s from steps older than the newest
    /// <paramref name="keepRecentSteps"/> steps whose output is at least <paramref name="minOutputChars"/> characters.
    /// When <paramref name="excludeTurnId"/> is provided, steps belonging to that turn are never pruned and are
    /// excluded from the <paramref name="keepRecentSteps"/> count so the pruned prefix stays cache-stable mid-turn.
    /// </summary>
    public static IReadOnlyList<(TurnStepRecord Step, StepCall Call)> CollectPrunableCalls(
        IReadOnlyList<TurnStepRecord> steps,
        int keepRecentSteps = 4,
        int minOutputChars = 400,
        Guid? excludeTurnId = null)
    {
        if (steps.Count == 0) return [];

        var keep = Math.Max(0, keepRecentSteps);
        var prunableSlots = excludeTurnId is { } ex
            ? Math.Max(0, steps.Count(s => s.TurnId != ex) - keep)
            : Math.Max(0, steps.Count - keep);
        if (prunableSlots == 0) return [];

        var minChars = Math.Max(ClearedOutput.Length + 1, minOutputChars);
        var collected = new List<(TurnStepRecord Step, StepCall Call)>();
        var seen = 0;

        for (var i = 0; i < steps.Count && seen < prunableSlots; i++)
        {
            var step = steps[i];
            if (excludeTurnId is { } exId && step.TurnId == exId)
                continue;
            seen++;
            foreach (var c in step.Calls)
            {
                if (IsPrunable(c, minChars))
                    collected.Add((step, c));
            }
        }

        return collected;
    }

    /// <summary>
    /// Prunes completed, non-withheld tool outputs from all steps older than the newest
    /// <paramref name="keepRecentSteps"/> steps whose output is at least <paramref name="minOutputChars"/> characters.
    /// When <paramref name="resolveArtifactId"/> returns an artifact ID, replaces the output with an archival pointer;
    /// otherwise uses <see cref="ClearedOutput"/>. When <paramref name="excludeTurnId"/> is provided, steps belonging
    /// to that turn are left intact and excluded from <paramref name="keepRecentSteps"/>.
    /// </summary>
    public static ToolPruneResult Prune(
        IReadOnlyList<TurnStepRecord> steps,
        int keepRecentSteps = 4,
        int minOutputChars = 400,
        Func<TurnStepRecord, StepCall, string?>? resolveArtifactId = null,
        Guid? excludeTurnId = null)
    {
        if (steps.Count == 0) return new ToolPruneResult(steps, 0, 0);

        var keep = Math.Max(0, keepRecentSteps);
        var prunableSlots = excludeTurnId is { } ex
            ? Math.Max(0, steps.Count(s => s.TurnId != ex) - keep)
            : Math.Max(0, steps.Count - keep);
        if (prunableSlots == 0) return new ToolPruneResult(steps, 0, 0);

        var minChars = Math.Max(ClearedOutput.Length + 1, minOutputChars);
        var result = new List<TurnStepRecord>(steps.Count);
        var prunedCalls = 0;
        var savedChars = 0;
        var seen = 0;

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (excludeTurnId is { } exId && step.TurnId == exId)
            {
                result.Add(step);
                continue;
            }
            var inPruneZone = seen < prunableSlots;
            seen++;
            if (!inPruneZone || !HasPrunableCall(step, minChars))
            {
                result.Add(step);
                continue;
            }

            var calls = new List<StepCall>(step.Calls.Count);
            foreach (var c in step.Calls)
            {
                if (!IsPrunable(c, minChars))
                {
                    calls.Add(c);
                    continue;
                }

                var artifactId = resolveArtifactId?.Invoke(step, c);
                var originalChars = c.ContentLength ?? c.Content!.Length;
                var replacement = !string.IsNullOrEmpty(artifactId)
                    ? ArchivedOutputNotice(c.Tool, originalChars, artifactId)
                    : ClearedOutput;

                prunedCalls++;
                savedChars += Math.Max(0, c.Content!.Length - replacement.Length);
                calls.Add(new StepCall
                {
                    CallId = c.CallId,
                    Tool = c.Tool,
                    ArgumentsJson = c.ArgumentsJson,
                    State = c.State,
                    Outcome = c.Outcome,
                    Content = replacement,
                    Scope = c.Scope,
                    Truncated = false,
                    Withheld = c.Withheld,
                    ApprovedBy = c.ApprovedBy,
                    ApprovedMode = c.ApprovedMode,
                    Images = c.Images is { Count: > 0 } ? [.. c.Images] : null,
                });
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
                Calls = calls,
            });
        }

        return prunedCalls == 0
            ? new ToolPruneResult(steps, 0, 0)
            : new ToolPruneResult(result, prunedCalls, savedChars);
    }

    /// <summary>
    /// Computes the adjusted <c>lastInput</c> after pruning <paramref name="currentSteps"/> without double-subtracting
    /// outputs that were already pruned when <paramref name="lastInput"/> was reported on the previous call.
    /// </summary>
    public static long EstimateEffectiveLastInput(
        long lastInput,
        IReadOnlyList<TurnStepRecord> currentSteps,
        IReadOnlyList<TurnStepRecord> prunedSteps,
        IReadOnlyList<TurnStepRecord> previousCallSteps,
        IReadOnlySet<TurnStepRecord> stepsBeforeAnchor,
        int unprunedPromptTokens,
        int lastStepAddedTokens,
        int window,
        CompactionSettings settings,
        Guid? excludeTurnId = null)
    {
        var savedBeforeAnchorChars = 0;
        for (var i = 0; i < currentSteps.Count; i++)
        {
            if (!stepsBeforeAnchor.Contains(currentSteps[i])) continue;
            for (var j = 0; j < currentSteps[i].Calls.Count; j++)
            {
                var before = currentSteps[i].Calls[j].Content;
                var after = prunedSteps[i].Calls[j].Content;
                if (before is not null && after is not null && before.Length > after.Length)
                    savedBeforeAnchorChars += before.Length - after.Length;
            }
        }
        if (savedBeforeAnchorChars <= 0) return lastInput;

        // Check how much of stepsBeforeAnchor was already pruned at the previous model call that produced lastInput.
        var prevPruned = Prune(previousCallSteps, settings.PruneKeepRecentSteps, settings.PruneMinOutputChars, excludeTurnId: excludeTurnId);
        var alreadyPrunedBeforeAnchorChars = 0;
        if (prevPruned.PrunedCalls > 0)
        {
            var trigger = settings.PruneThreshold > 0 && settings.PruneThreshold < settings.Threshold
                ? settings.PruneThreshold
                : settings.Threshold;
            var effectiveWindow = CompactionPolicy.EffectiveWindow(window, settings);
            var prevUnprunedTokens = Math.Max(0, unprunedPromptTokens - lastStepAddedTokens);
            var previousCallLikelyPruned = prevUnprunedTokens >= effectiveWindow * trigger
                || lastInput < prevUnprunedTokens - (prevPruned.SavedChars / 8);
            if (previousCallLikelyPruned)
            {
                for (var i = 0; i < previousCallSteps.Count; i++)
                {
                    if (!stepsBeforeAnchor.Contains(previousCallSteps[i])) continue;
                    for (var j = 0; j < previousCallSteps[i].Calls.Count; j++)
                    {
                        var before = previousCallSteps[i].Calls[j].Content;
                        var after = prevPruned.Steps[i].Calls[j].Content;
                        if (before is not null && after is not null && before.Length > after.Length)
                            alreadyPrunedBeforeAnchorChars += before.Length - after.Length;
                    }
                }
            }
        }

        var newlySavedChars = Math.Max(0, savedBeforeAnchorChars - alreadyPrunedBeforeAnchorChars);
        return Math.Max(0, lastInput - (newlySavedChars / 4));
    }

    private static bool HasPrunableCall(TurnStepRecord step, int minChars) =>
        step.Calls.Any(c => IsPrunable(c, minChars));

    private static bool IsPrunable(StepCall call, int minChars) =>
        call is { State: StepCallState.Done, Withheld: false, Content: { } content }
        && content.Length >= minChars
        && !string.Equals(content, ClearedOutput, StringComparison.Ordinal)
        && !content.StartsWith(ArchivedOutputPrefix, StringComparison.Ordinal);

    public const string ClearedAttachmentPrefix = "[Older attachment cleared to save context space:";

    /// <summary>
    /// Zero-LLM attachment bounding: walks <paramref name="messages"/> from newest to oldest, keeping at most
    /// <paramref name="keepRecentAttachments"/> newest <see cref="DataContent"/> items whose total byte size fits within
    /// <paramref name="maxAttachmentBytes"/>, and replaces older or excess <see cref="DataContent"/> parts with compact
    /// <see cref="TextContent"/> placeholders without mutating the caller's messages.
    /// </summary>
    public static AttachmentPruneResult PruneAttachments(
        IList<ChatMessage> messages,
        int keepRecentAttachments = 2,
        long maxAttachmentBytes = 5_242_880)
    {
        if (messages.Count == 0) return new AttachmentPruneResult(messages, 0, 0);

        var keep = Math.Max(0, keepRecentAttachments);
        var budget = Math.Max(0L, maxAttachmentBytes);
        var keepCoords = new HashSet<(int MessageIndex, int ContentIndex)>();
        var keptCount = 0;
        long keptBytes = 0;

        for (var m = messages.Count - 1; m >= 0; m--)
        {
            var contents = messages[m].Contents;
            for (var c = contents.Count - 1; c >= 0; c--)
            {
                if (contents[c] is not DataContent data) continue;
                var len = DataLength(data);
                if (keptCount < keep && keptBytes + len <= budget)
                {
                    keepCoords.Add((m, c));
                    keptCount++;
                    keptBytes += len;
                }
            }
        }

        var totalData = 0;
        for (var m = 0; m < messages.Count; m++)
            totalData += messages[m].Contents.Count(c => c is DataContent);

        if (totalData <= keepCoords.Count)
            return new AttachmentPruneResult(messages, 0, 0);

        var result = new List<ChatMessage>(messages.Count);
        var pruned = 0;
        long savedBytes = 0;

        for (var m = 0; m < messages.Count; m++)
        {
            var orig = messages[m];
            var hasPrunedHere = false;
            for (var c = 0; c < orig.Contents.Count; c++)
            {
                if (orig.Contents[c] is DataContent && !keepCoords.Contains((m, c)))
                {
                    hasPrunedHere = true;
                    break;
                }
            }

            if (!hasPrunedHere)
            {
                result.Add(orig);
                continue;
            }

            var clonedContents = new List<AIContent>(orig.Contents.Count);
            for (var c = 0; c < orig.Contents.Count; c++)
            {
                if (orig.Contents[c] is DataContent data && !keepCoords.Contains((m, c)))
                {
                    pruned++;
                    savedBytes += DataLength(data);
                    var label = string.IsNullOrWhiteSpace(data.Name) ? "attachment" : data.Name;
                    var media = string.IsNullOrWhiteSpace(data.MediaType) ? "application/octet-stream" : data.MediaType;
                    clonedContents.Add(new TextContent($"{ClearedAttachmentPrefix} {label} ({media})]"));
                }
                else
                {
                    clonedContents.Add(orig.Contents[c]);
                }
            }

            var clone = orig.Clone();
            clone.Contents = clonedContents;
            result.Add(clone);
        }

        return new AttachmentPruneResult(result, pruned, savedBytes);
    }

    private static long DataLength(DataContent data) =>
        !data.Data.IsEmpty ? data.Data.Length
        : !data.Base64Data.IsEmpty ? (data.Base64Data.Length * 3L) / 4L
        : 0L;
}
