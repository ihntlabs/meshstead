namespace Meshstead.Knowledge;

/// <summary>Tool names for the Knowledge feature, shared across Core, Agent, and Tools without cross-project references.</summary>
public static class KnowledgeTools
{
    public const string Search = "knowledge_search";
    public const string List = "knowledge_list";
    public const string Read = "knowledge_read";
    public const string Write = "knowledge_write";

    public static bool HasAnyReadTool(IReadOnlyCollection<string> agentTools) =>
        agentTools.Contains(Search) || agentTools.Contains(List) || agentTools.Contains(Read);
}
