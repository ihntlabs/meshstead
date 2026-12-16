namespace Meshstead.Plugins.HomeAssistant;

/// <summary>
/// Home Assistant, over its REST API, with a long-lived access token the core holds. Everything the plugin brings is listed here, so
/// the core names it once, where the host is composed.
/// </summary>
public sealed class HomeAssistantPlugin : IMeshsteadPlugin
{
    public string Id => "home_assistant";

    public string Name => "Home Assistant";

    public string Description => "Smart-home entity inspection and service control over your local network or Nabu Casa.";

    public string Category => "Smart Home";

    public bool DefaultEnabled => false;

    public IReadOnlyList<Type> Tools => [typeof(HaListEntitiesTool), typeof(HaGetStateTool), typeof(HaCallServiceTool)];

    public IReadOnlyList<Type> ConnectionKinds => [typeof(HomeAssistantKind)];
}
