using Microsoft.Extensions.AI;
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
}

/// <summary>The arithmetic of when to compact.</summary>
public static class CompactionPolicy
{
    /// <summary>A rough token count: a token is about four characters.</summary>
    public static int Estimate(string text) => (text.Length + 3) / 4;

    /// <summary>
    /// True when the last call's input (<paramref name="lastInputTokens"/>, or nothing when it is unknown) plus what
    /// was added since reaches <paramref name="threshold"/> of the window.
    /// </summary>
    public static bool ShouldCompact(long? lastInputTokens, int addedTokens, int window, double threshold) =>
        (lastInputTokens ?? 0) + addedTokens >= window * threshold;
}

/// <summary>
/// One message or tool step of a prompt, as compaction sees it: its place in the thread, its rough size, and whether
/// it is a person's message (where an exchange starts, and so where a summary may stop).
/// </summary>
public sealed record PromptItem(long Version, int Tokens, bool StartsExchange);

/// <summary>Where a summary stops.</summary>
public static class CompactionPlan
{
    /// <summary>
    /// The version of the last item to summarise, or null when there is nothing to summarise. The tail is the newest
    /// items within <paramref name="tailBudget"/>, and the trigger (the item at <paramref name="triggerVersion"/>) and
    /// everything after it are always in the tail, whatever their size. The cut falls only immediately before a
    /// person's message, moving towards the newest when it must, so an agent's steps and reply are never split from
    /// the question they answer. Items are taken in version order.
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
    /// <summary>The thread version a woven entry sits at: the message's, or the version that decided the step.</summary>
    public static long VersionOf(PromptEntry entry) => entry.Message?.Version ?? entry.Step!.Version;

    /// <summary>Each entry as compaction sees it. A person's message starts an exchange; nothing else does.</summary>
    public static List<PromptItem> Items(IReadOnlyList<PromptEntry> woven) =>
        woven.Select(e => new PromptItem(VersionOf(e), Tokens(e), e.Message is { AuthorKind: AuthorKind.Person })).ToList();

    /// <summary>A rough size of one entry: its text, and for a step every call's arguments and result.</summary>
    public static int Tokens(PromptEntry entry)
    {
        if (entry.Message is { } m) return CompactionPolicy.Estimate(m.Text) + 4; // and the "[Name] " in front
        var step = entry.Step!;
        return CompactionPolicy.Estimate(step.Text ?? "")
            + step.Calls.Sum(c => CompactionPolicy.Estimate(c.Tool) + CompactionPolicy.Estimate(c.ArgumentsJson) + CompactionPolicy.Estimate(c.Content ?? "") + 8);
    }

    /// <summary>A rough size of a whole prompt: every text, every call's arguments and every result.</summary>
    public static int Tokens(IEnumerable<ChatMessage> prompt) =>
        prompt.SelectMany(m => m.Contents).Sum(c => c switch
        {
            TextContent t => CompactionPolicy.Estimate(t.Text),
            FunctionCallContent call => CompactionPolicy.Estimate(call.Name) + CompactionPolicy.Estimate(
                System.Text.Json.JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>(), AIJsonUtilities.DefaultOptions)),
            FunctionResultContent result => CompactionPolicy.Estimate(result.Result?.ToString() ?? ""),
            _ => 0,
        });

    /// <summary>
    /// What was added to the prompt since <paramref name="agent"/>'s last model call: everything from its newest reply
    /// or step on (that reply or step included, so the estimate errs high). Null when the prompt holds neither.
    /// </summary>
    public static int? AddedSince(IReadOnlyList<PromptEntry> woven, string agent)
    {
        var anchor = woven
            .Where(e => e.Message is { AuthorKind: AuthorKind.Agent } m ? m.AuthorId == agent : e.Step?.Agent == agent)
            .Select(VersionOf)
            .DefaultIfEmpty(-1)
            .Max();
        if (anchor < 0) return null;
        return woven.Where(e => VersionOf(e) >= anchor).Sum(Tokens);
    }

    /// <summary>
    /// The summarizer's input: the summary being folded in, then every entry up to <paramref name="upTo"/> as a
    /// <c>[Name] text</c> line. Tool results are never sent: each call shows as its name and arguments, then
    /// <see cref="SummaryPrompt.ClearedOutput"/>. When the lines pass <paramref name="maxChars"/>, the oldest go first.
    /// </summary>
    public static string Lines(IReadOnlyList<PromptEntry> woven, long upTo, string? previous, Func<MessageRecord, string> author,
        string agentName, int maxChars)
    {
        var lines = new List<string>();
        if (previous is not null) lines.Add(SummaryPrompt.EarlierSummary + previous);
        foreach (var entry in woven.Where(e => VersionOf(e) <= upTo))
        {
            if (entry.Message is { } m)
            {
                lines.Add($"[{author(m)}] {m.Text}");
                continue;
            }
            var step = entry.Step!;
            if (!string.IsNullOrEmpty(step.Text)) lines.Add($"[{agentName}] {step.Text}");
            foreach (var call in step.Calls)
                lines.Add($"[{agentName} called {call.Tool}] {call.ArgumentsJson} {SummaryPrompt.ClearedOutput}");
        }

        // Keep the newest lines that fit.
        var kept = new List<string>();
        var used = 0;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            used += lines[i].Length + 1;
            if (used > maxChars) break;
            kept.Add(lines[i]);
        }
        kept.Reverse();
        return string.Join("\n", kept);
    }

    /// <summary>
    /// Every tag on what a summary is built from: the messages up to <paramref name="upTo"/>, the readable results of
    /// the steps up to it (cleared from the input, but their content may still show through the conversation), and
    /// the summary being folded in.
    /// </summary>
    public static List<string> Tags(IReadOnlyList<PromptEntry> woven, long upTo, IEnumerable<string>? previous) =>
        woven.Where(e => VersionOf(e) <= upTo)
            .SelectMany(e => e.Message?.Tags ?? e.Step!.Calls
                .Where(c => c is { Withheld: false, State: StepCallState.Done, Content: not null })
                .SelectMany(c => c.Tags))
            .Concat(previous ?? [])
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
}
