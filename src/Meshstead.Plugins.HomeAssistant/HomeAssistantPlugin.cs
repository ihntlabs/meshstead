namespace Meshstead.Plugins.HomeAssistant;

/// <summary>
/// Home Assistant, over its REST API, with a long-lived access token the core holds. Everything the plugin brings is listed here, so
/// the core names it once, where the host is composed.
/// </summary>
public sealed class HomeAssistantPlugin : IMeshsteadPlugin
{
    public string Id => "home_assistant";

    public IReadOnlyList<Type> Tools => [typeof(HaListEntitiesTool), typeof(HaGetStateTool), typeof(HaCallServiceTool)];

    public IReadOnlyList<Type> ConnectionKinds => [typeof(HomeAssistantKind)];
}
