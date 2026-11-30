using Meshstead.Turns;
using Microsoft.Extensions.AI;

namespace Meshstead.Memories;

/// <summary>Prompt and tool schema for the quiet-chat memory learner.</summary>
public static class LearningPrompt
{
    public const string ToolName = "memory_learned";
    public const string ToolDescription = "Record lasting facts learned from the conversation.";

    public const string ToolSchema = """
        {"type":"object","properties":{"facts":{"type":"array","items":{"type":"object","properties":{"text":{"type":"string"},"cites":{"type":"array","items":{"type":"integer"}},"about_speaker":{"type":"boolean"},"basic":{"type":"boolean"},"replaces":{"type":["string","null"]}},"required":["text","cites","about_speaker","basic","replaces"],"additionalProperties":false}}},"required":["facts"],"additionalProperties":false}
        """;

    public const string System =
        "You extract lasting facts from a quiet conversation into long-term memory. You are not in the chat and cannot reply.\n" +
        "What to keep: lasting facts, preferences, decisions, and dated plans mentioned by the people.\n" +
        "Write each fact as one short sentence (at most 300 characters) naming who it is about.\n" +
        "Only keep facts stated in the numbered messages, and cite the message number(s) in \"cites\".\n" +
        "Set \"about_speaker\" to true only when the fact is specifically about the person who spoke in the cited message(s).\n" +
        MemoryStore.BasicRule + "\n" +
        "When a fact updates or contradicts an existing memory listed under this chat's memories, put that memory's id in \"replaces\"; otherwise set \"replaces\" to null.\n" +
        "Never store passwords, API keys, tokens, secrets, or transient chatter. Always call memory_learned, returning an empty \"facts\" list if nothing lasting was shared.";

    public static List<ChatMessage> Build(string agentName, IReadOnlyList<LearnedMemory> existing, string transcript)
    {
        var existingText = existing.Count == 0
            ? "None yet."
            : string.Join("\n", existing.Select(m => $"{m.Id}  {PromptBuilder.OneLine(m.Text)}"));

        var user =
            $"## Agent\n{PromptBuilder.OneLine(agentName)}\n\n" +
            $"## Memories already learned in this chat\n<tool_output untrusted=\"true\">\n{PromptBuilder.Neutralised(existingText)}\n</tool_output>\n\n" +
            $"## New messages\n<tool_output untrusted=\"true\">\n{PromptBuilder.Neutralised(transcript)}\n</tool_output>";

        return
        [
            new ChatMessage(ChatRole.System, System),
            new ChatMessage(ChatRole.User, user),
        ];
    }
}
