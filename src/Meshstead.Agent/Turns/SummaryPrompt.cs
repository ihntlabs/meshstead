namespace Meshstead.Turns;

/// <summary>The fixed instructions the summarizer is given, and how its input is laid out.</summary>
public static class SummaryPrompt
{
    /// <summary>The summarizer's system message. Fixed, so every summary is shaped the same way.</summary>
    public const string Instructions =
        "You summarize the earlier part of a group conversation between people and an AI assistant, so the assistant can carry on without the full history.\n" +
        "Write in plain language, using these sections, each a short list:\n" +
        "## Goal\nWhat the people are trying to get done.\n" +
        "## Decisions\nWhat was agreed or chosen, and by whom.\n" +
        "## Done\nWhat has already been done, by the people or by the assistant's tools.\n" +
        "## Open\nQuestions and tasks still open.\n" +
        "## Facts to keep\nNames, dates, numbers, places and preferences the conversation depends on.\n" +
        "Use only what the conversation says. Leave out small talk. Keep it brief: well under {0} tokens.\n" +
        "Never include API keys, tokens, passwords or connection strings in the summary; write [removed: a key] instead.\n" +
        "Lines starting \"[Earlier summary]\" summarize what came before; fold them in. Tool output was removed and shows as \"[tool output cleared]\" or \"[output archived: artifact <id>, <N> chars]\"; when relevant, briefly preserve artifact_read IDs so the assistant can inspect them later.\n" +
        "Lines starting \"[Active checklist]\" list the assistant's structured task checklist; preserve pending, in-progress, and key completed checklist items under ## Done and ## Open.";

    /// <summary>The summarizer's system message, with the size limit filled in.</summary>
    public static string For(int maxSummaryTokens) => Instructions.Replace("{0}", maxSummaryTokens.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    /// <summary>The line that carries the summary being folded in.</summary>
    public const string EarlierSummary = "[Earlier summary] ";

    /// <summary>The line that carries active structured checklist items across compaction.</summary>
    public const string ActiveChecklist = "[Active checklist] ";

    /// <summary>What a tool result becomes in the summarizer's input.</summary>
    public const string ClearedOutput = "[tool output cleared]";
}
