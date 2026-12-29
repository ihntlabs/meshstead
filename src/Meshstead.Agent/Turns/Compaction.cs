using System.Globalization;
using Microsoft.Extensions.AI;
using Meshstead.Artifacts;
using Meshstead.Rooms;

namespace Meshstead.Turns;

/// <summary>
/// When and how a long thread is summarised (<c>Meshstead:Compaction:*</c>). A singleton so tests can change it.
/// </summary>
public sealed class CompactionSettings
{
    /// <summary>The share of the context window a prompt may fill before the older history is summarised.</summary>
    public double Threshold { get; set; } = 0.75;

    /// <summary>The window assumed when neither the agent nor its provider says how big it is.</summary>
    public int AssumedWindow { get; set; } = 32_000;

    /// <summary>The share of the window the newest history keeps, word for word, after a summary.</summary>
    public double TailShare { get; set; } = 0.20;

    /// <summary>The most tokens a summary may take.</summary>
    public int MaxSummaryTokens { get; set; } = 2_000;

    /// <summary>The most characters of history the summarizer is sent; the oldest lines are dropped first.</summary>
    public int MaxInputChars { get; set; } = 120_000;

    /// <summary>The provider that writes summaries; null means the agent's own.</summary>
    public string? Provider { get; set; }

    /// <summary>The model that writes summaries; null means the agent's own.</summary>
    public string? Model { get; set; }

    /// <summary>Whether to prune old tool outputs without an LLM call before triggering full conversation compaction.</summary>
    public bool PruneOldToolOutputs { get; set; } = true;

    /// <summary>The share of the context window a prompt may fill before stale old tool outputs are pruned without an LLM call.</summary>
    public double PruneThreshold { get; set; } = 0.50;

    /// <summary>The number of most recent tool-call steps whose tool outputs are kept intact when pruning.</summary>
    public int PruneKeepRecentSteps { get; set; } = 4;

    /// <summary>Minimum character length a tool output must reach before zero-LLM pruning replaces it.</summary>
    public int PruneMinOutputChars { get; set; } = 400;

    /// <summary>Whether to fold large MCP tool catalogs behind the <c>tool_search</c> discovery tool.</summary>
    public bool EnableMcpToolFolding { get; set; } = true;

    /// <summary>Minimum number of ticked MCP tools that triggers <c>tool_search</c> folding.</summary>
    public int McpFoldMinTools { get; set; } = Meshstead.Mcp.McpToolSearch.DefaultMinToolsToFold;

    /// <summary>When true (default) and <see cref="EnableMcpToolFolding"/> is enabled, specialty built-in tool groups fold behind <c>tool_search</c> whenever any foldable built-ins exist.</summary>
    public bool FoldSpecialtyBuiltInsByDefault { get; set; } = true;

    /// <summary>Minimum total offered tools (built-in + MCP) that triggers unified <c>tool_search</c> folding of specialty built-in groups and MCP tools.</summary>
    public int UnifiedFoldMinTools { get; set; } = 0;

    /// <summary>Share of the context window (in estimated chars) above which MCP tool schemas fold behind <c>tool_search</c>.</summary>
    public double McpFoldContextShare { get; set; } = Meshstead.Mcp.McpToolSearch.DefaultContextShareThreshold;

    /// <summary>
    /// Soft cap on the window used for pruning and compaction thresholds so 1M+ context models do not
    /// balloon past long-context pricing cliffs (0 disables capping).
    /// </summary>
    public int MaxCompactionWindow { get; set; } = 256_000;
}

/// <summary>The arithmetic of when to compact.</summary>
public static class CompactionPolicy
{
    /// <summary>A rough token count: a token is about four characters.</summary>
    public static int Estimate(string text) => (text.Length + 3) / 4;

    /// <summary>
    /// Returns the window size used for pruning and compaction thresholds, capped at
    /// <see cref="CompactionSettings.MaxCompactionWindow"/> when positive.
    /// </summary>
    public static int EffectiveWindow(int modelWindow, CompactionSettings settings) =>
        settings.MaxCompactionWindow > 0 ? Math.Min(modelWindow, settings.MaxCompactionWindow) : modelWindow;

    /// <summary>
    /// True when the last call's input (<paramref name="lastInputTokens"/>, or nothing when it is unknown) plus what
    /// was added since reaches <paramref name="threshold"/> of the window.
    /// </summary>
    public static bool ShouldCompact(long? lastInputTokens, int addedTokens, int window, double threshold) =>
        (lastInputTokens ?? 0) + addedTokens >= window * threshold;

    /// <summary>
    /// True when zero-LLM old-tool-output pruning should run before deciding whether full LLM compaction is needed.
    /// </summary>
    public static bool ShouldPrune(long? lastInputTokens, int addedTokens, int promptTokens, int window, CompactionSettings settings)
    {
        if (!settings.PruneOldToolOutputs) return false;
        var trigger = settings.PruneThreshold > 0 && settings.PruneThreshold < settings.Threshold
            ? settings.PruneThreshold
            : settings.Threshold;
        return ShouldCompact(null, promptTokens, window, trigger)
            || (lastInputTokens is { } last && ShouldCompact(last, addedTokens, window, trigger));
    }

    /// <summary>
    /// What a summary call may use within the summarizer's <paramref name="window"/>. The summary gets
    /// <paramref name="maxSummaryTokens"/>, or a quarter of the window when that is less, so a small window still
    /// leaves room to read. The input gets what is left after the instructions and the summary, at four characters a
    /// token with a tenth to spare, and never more than <paramref name="maxInputChars"/>.
    /// </summary>
    public static (int SummaryTokens, int InputChars) SummarizerBudget(int window, int maxSummaryTokens, int maxInputChars)
    {
        var summaryTokens = Math.Max(1, Math.Min(maxSummaryTokens, window / 4));
        var room = window - summaryTokens - Estimate(SummaryPrompt.For(summaryTokens));
        return (summaryTokens, Math.Max(0, Math.Min(maxInputChars, (int)(4 * room * 0.9))));
    }
}

/// <summary>
/// One message or tool step of a prompt, as compaction sees it: its place in the thread, its rough size, and whether
/// it is a person's message or a job's trigger (where an exchange starts, and so where a summary may stop).
/// </summary>
public sealed record PromptItem(long Version, int Tokens, bool StartsExchange);

/// <summary>Where a summary stops.</summary>
public static class CompactionPlan
{
    /// <summary>
    /// The version of the last item to summarise, or null when there is nothing to summarise. The tail is the newest
    /// items within <paramref name="tailBudget"/>, and the trigger (the item at <paramref name="triggerVersion"/>) and
    /// everything after it are always in the tail, whatever their size. The cut falls only immediately before a
    /// person's message or a job's trigger, moving towards the newest when it must, so an agent's steps and reply are never
    /// split from the question they answer. Items are taken in version order.
    /// </summary>
    public static long? Boundary(IReadOnlyList<PromptItem> items, long triggerVersion, int tailBudget)
    {
        var ordered = items.OrderBy(i => i.Version).ToList();
        if (ordered.Count < 2) return null;

        // The trigger and everything after it stay, whatever they cost.
        var trigger = ordered.FindIndex(i => i.Version >= triggerVersion);
        if (trigger < 0) trigger = ordered.Count;
        var tail = trigger;
        var used = ordered.Skip(trigger).Sum(i => (long)i.Tokens);

        // Then the newest items before it, while they fit.
        while (tail > 0 && used + ordered[tail - 1].Tokens <= tailBudget)
        {
            tail--;
            used += ordered[tail].Tokens;
        }
        if (tail == 0) return null;

        // The cut: the first person's message at or after the oldest item that fits, never past the trigger.
        var last = Math.Min(trigger, ordered.Count - 1);
        for (var cut = Math.Max(tail, 1); cut <= last; cut++)
            if (ordered[cut].StartsExchange) return ordered[cut - 1].Version;
        return null;
    }
}

/// <summary>
/// What compaction reads from a turn's prompt: its history as <see cref="PromptItem"/>s, and the lines the summarizer
/// is given. Both come from the same woven history the prompt is built from, so nothing reaches a summary that the
/// turn's whole audience may not see.
/// </summary>
public static class CompactionInput
{
    /// <summary>
    /// Where each woven entry sits, for compaction: a message at its own version, and a step at the version of the
    /// message it answers. A step can be decided after a later person's message (its turn was still working when that
    /// message came); placed by its own version, a cut before that message would leave the step out of the summary,
    /// and the reader would leave it out of the tail too. A step whose message is not in the history keeps its own.
    /// </summary>
    public static Func<PromptEntry, long> Versions(IReadOnlyList<PromptEntry> woven)
    {
        var messages = woven.Select(e => e.Message).OfType<MessageRecord>().GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First().Version);
        return e => e.Message?.Version ?? (messages.TryGetValue(e.Step!.InReplyTo, out var asked) ? asked : e.Step.Version);
    }

    /// <summary>
    /// Each entry as compaction sees it. A person's message starts an exchange, and so does a job's trigger, which a turn answers as
    /// it answers a person's message: a chat of jobs' turns alone can then be summarised. Nothing else does: not an agent's reply or
    /// step, nor a job's output post or notice.
    /// </summary>
    public static List<PromptItem> Items(IReadOnlyList<PromptEntry> woven)
    {
        var version = Versions(woven);
        return woven.Select(e => new PromptItem(version(e), Tokens(e),
            e.Message is { AuthorKind: AuthorKind.Person or AuthorKind.Process or AuthorKind.Subagent } || (e.Message is { } m && JobPosts.IsTrigger(m)))).ToList();
    }

    /// <summary>A rough size of one entry: its text, attachments, and for a step every call's arguments and result.</summary>
    public static int Tokens(PromptEntry entry)
    {
        if (entry.Message is { } m)
        {
            var baseTokens = CompactionPolicy.Estimate(m.Text) + 4; // and the "[Name] " in front
            if (m.Attachments is { Count: > 0 } atts)
                baseTokens += atts.Sum(EstimateAttachmentTokens);
            return baseTokens;
        }
        var step = entry.Step!;
        // Reasoning is only ever on the turn being decided's own steps (MartenConversationReader), so it is counted only there.
        return CompactionPolicy.Estimate(step.Text ?? "") + CompactionPolicy.Estimate(step.Reasoning ?? "")
            + step.Calls.Sum(c => CompactionPolicy.Estimate(c.Tool) + CompactionPolicy.Estimate(c.ArgumentsJson) + ((EffectivePromptChars(c) + 3) / 4) + 8);
    }

    internal static int EffectivePromptChars(StepCall c)
    {
        if (StepWithholding.IsWithheld(c) || string.IsNullOrEmpty(c.Content))
            return 0;
        if (string.Equals(c.Content, ToolOutputPruner.ClearedOutput, StringComparison.Ordinal)
            || c.Content.StartsWith(ToolOutputPruner.ArchivedOutputPrefix, StringComparison.Ordinal)
            || ToolOutputHydrator.IsExpiredHydratedContent(c.Content))
            return c.Content.Length;
        if (!string.IsNullOrEmpty(c.ContentId))
        {
            var fullLen = c.ContentLength ?? c.Content.Length;
            var cap = c.CutAtChars is > 0 ? c.CutAtChars.Value : ToolOutputHydrator.DefaultMaxResultChars;
            return Math.Max(c.Content.Length, Math.Min(fullLen, cap));
        }
        return c.Content.Length;
    }

    /// <summary>A rough size of a whole prompt: every text, attachment, call's arguments and result.</summary>
    public static int Tokens(IEnumerable<ChatMessage> prompt) =>
        prompt.SelectMany(m => m.Contents).Sum(c => c switch
        {
            TextContent t => CompactionPolicy.Estimate(t.Text),
            TextReasoningContent r => CompactionPolicy.Estimate(r.Text),
            DataContent d => EstimateDataContentTokens(d),
            FunctionCallContent call => CompactionPolicy.Estimate(call.Name) + CompactionPolicy.Estimate(
                System.Text.Json.JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>(), AIJsonUtilities.DefaultOptions)),
            FunctionResultContent result => CompactionPolicy.Estimate(result.Result?.ToString() ?? ""),
            _ => 0,
        });

    private static int EstimateAttachmentTokens(MessageAttachment att) => att.Kind switch
    {
        AttachmentKind.Image => 1_000,
        AttachmentKind.Audio => (int)Math.Clamp(att.Size / 200, 256, 8_000),
        _ when ChatAttachmentPolicy.IsText(att.MediaType) => (int)Math.Clamp(att.Size / 4, 16, 8_000),
        _ => (int)Math.Clamp(att.Size / 400, 256, 4_000),
    };

    private static int EstimateDataContentTokens(DataContent data)
    {
        var bytes = !data.Data.IsEmpty ? data.Data.Length : !data.Base64Data.IsEmpty ? (data.Base64Data.Length * 3L) / 4L : 0L;
        var media = ChatAttachmentPolicy.NormalizeDeclaredMime(data.MediaType) ?? "";
        if (ChatAttachmentPolicy.IsImage(media)) return 1_000;
        if (ChatAttachmentPolicy.IsAudio(media)) return (int)Math.Clamp(bytes / 200, 256, 8_000);
        if (media.StartsWith("text/", StringComparison.Ordinal) || media is "application/json" or "application/xml")
            return (int)Math.Clamp(bytes / 4, 16, 8_000);
        return (int)Math.Clamp(bytes / 400, 256, 4_000);
    }

    /// <summary>
    /// What was added to the prompt since <paramref name="agent"/>'s last model call: everything from its newest reply
    /// or step on (that reply or step included, so the estimate errs high). Null when the prompt holds neither.
    /// </summary>
    public static int? AddedSince(IReadOnlyList<PromptEntry> woven, string agent)
    {
        var version = Versions(woven);
        var anchor = woven
            .Where(e => e.Message is { AuthorKind: AuthorKind.Agent } m ? m.AuthorId == agent : e.Step?.Agent == agent)
            .Select(version)
            .DefaultIfEmpty(-1)
            .Max();
        if (anchor < 0) return null;
        return woven.Where(e => version(e) >= anchor).Sum(Tokens);
    }

    /// <summary>
    /// The summarizer's input: the summary being folded in, then every entry up to <paramref name="upTo"/> as a
    /// <c>[Name] text</c> line. Tool results are never sent: each call shows as its name and arguments, then
    /// <see cref="SummaryPrompt.ClearedOutput"/>; a job's message that is not <paramref name="speaker"/>'s own instruction
    /// (<see cref="JobPosts.IsOutsideFor"/>; every job message when no speaker is given) shows as its name, then the same. When the
    /// lines pass <paramref name="maxChars"/>, the oldest go first; the summary folded in is kept while it fits, since it stands for
    /// everything older.
    /// </summary>
    public static string Lines(IReadOnlyList<PromptEntry> woven, long upTo, string? previous, Func<MessageRecord, string> author,
        string agentName, int maxChars, PersonId? speaker = null, IReadOnlySet<string>? archivedArtifactIds = null,
        IReadOnlyList<ChecklistItem>? activeChecklist = null)
    {
        var version = Versions(woven);
        // What a step said and asked goes only as far as it would go in a prompt (StepWithholding).
        var steps = woven.Select(e => e.Step).OfType<TurnStepRecord>().ToList();
        var shown = new Dictionary<TurnStepRecord, TurnStepRecord>(ReferenceEqualityComparer.Instance);
        foreach (var (stored, cut) in steps.Zip(StepWithholding.Apply(steps))) shown[stored] = cut;
        var lines = new List<string>();
        foreach (var entry in woven.Where(e => version(e) <= upTo))
        {
            if (entry.Message is { } m)
            {
                // A job's message that is not the speaker's own instruction is outside content: like a tool's result, the
                // summarizer never reads it. With no speaker, no trigger is anyone's instruction.
                var outside = (m.AuthorKind == AuthorKind.Job && (speaker is not { } who || JobPosts.IsOutsideFor(m, who)))
                    || m.AuthorKind is AuthorKind.Process or AuthorKind.Subagent;
                var text = outside ? SummaryPrompt.ClearedOutput : m.Text;
                var attSuffix = !outside && m.Attachments is { Count: > 0 }
                    ? (string.IsNullOrEmpty(text) ? "" : " ") + string.Join(" ", m.Attachments.Select(a =>
                        $"[Attached: {PromptBuilder.OneLine(a.FileName)} ({a.MediaType}, {FileSizes.Text(a.Size)})]"))
                    : "";
                lines.Add($"[{author(m)}] {text}{attSuffix}");
                continue;
            }
            var step = shown[entry.Step!];
            if (!string.IsNullOrEmpty(step.Text)) lines.Add($"[{agentName}] {step.Text}");
            foreach (var call in step.Calls)
            {
                var candidateId = !string.IsNullOrEmpty(call.ContentId)
                    ? call.ContentId
                    : ArchivedToolOutput.IdFor(step.TurnId, call.CallId);
                var artifactId = !call.Withheld && call.Content is { Length: > 0 } && archivedArtifactIds is not null
                    ? candidateId
                    : null;
                var charCount = call.ContentLength ?? call.Content?.Length ?? 0;
                var marker = artifactId is not null && archivedArtifactIds!.Contains(artifactId)
                    ? $"[output archived: artifact {artifactId}, {charCount.ToString("N0", CultureInfo.InvariantCulture)} chars]"
                    : SummaryPrompt.ClearedOutput;
                lines.Add($"[{agentName} called {call.Tool}] {call.ArgumentsJson} {marker}");
            }
        }

        // The summary folded in first, when it fits; then any active checklist; then the newest lines that fit after it.
        var earlier = previous is null ? null : SummaryPrompt.EarlierSummary + previous;
        var checklistBlock = activeChecklist is { Count: > 0 } && TurnScratchpad.FormatChecklist(activeChecklist) is { } formattedChecklist
            ? SummaryPrompt.ActiveChecklist + formattedChecklist
            : null;
        var budget = maxChars;
        if (earlier is not null && earlier.Length + 1 <= budget) budget -= earlier.Length + 1;
        else earlier = null;
        if (checklistBlock is not null && checklistBlock.Length + 1 <= budget) budget -= checklistBlock.Length + 1;
        else checklistBlock = null;

        var kept = new List<string>();
        var used = 0;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            used += lines[i].Length + 1;
            if (used > budget) break;
            kept.Add(lines[i]);
        }
        if (checklistBlock is not null) kept.Add(checklistBlock);
        if (earlier is not null) kept.Add(earlier);
        kept.Reverse();
        return string.Join("\n", kept);
    }
}
