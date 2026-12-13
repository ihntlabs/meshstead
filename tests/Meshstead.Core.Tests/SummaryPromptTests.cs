using Meshstead.Turns;

namespace Meshstead.Core.Tests;

/// <summary>The summarizer's instructions, pinned whole: a sentence dropped or reworded is a change a reviewer must see.</summary>
public class SummaryPromptTests
{
    [Fact]
    public void the_summarizer_is_told_the_sections_and_to_leave_credentials_out()
    {
        SummaryPrompt.Instructions.ShouldBe(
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
            "Lines starting \"[Active checklist]\" list the assistant's structured task checklist; preserve pending, in-progress, and key completed checklist items under ## Done and ## Open.");
    }
}
