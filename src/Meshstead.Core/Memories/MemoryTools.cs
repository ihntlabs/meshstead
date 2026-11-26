namespace Meshstead.Memories;

/// <summary>The memory tools' names, here so the agent module can ask whether an agent has them.</summary>
public static class MemoryTools
{
    public const string Save = "memory_save";
    public const string Search = "memory_search";
    public const string Forget = "memory_forget";

    /// <summary>What an agent that learns from its chats is told <see cref="Save"/> is for: it pins only what it is asked to remember.</summary>
    public const string SaveWhenLearning = "Pin one note that someone asks you to remember (\"remember that…\"), in one short sentence that names who it is about. "
        + "Everything else people say is learned after the chat goes quiet, so do not save facts on your own.";

    /// <summary>Whether an agent learns from its chats: it has memory (<see cref="Search"/>) and an admin has not turned learning off.</summary>
    public static bool LearnsFromChats(Meshstead.Agents.AgentDefinition agent) => !agent.MemoryLearningOff && agent.Tools.Contains(Search);
}
