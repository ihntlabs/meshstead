using Meshstead.Connections;
using Meshstead.Plugins;

namespace Meshstead.Tools;

internal sealed record RegisteredPlugin(string Id, IReadOnlyList<Type> ToolTypes, IReadOnlyList<string> ConnectionKindIds);

/// <summary>
/// Runtime index of every <see cref="IMeshsteadPlugin"/> registered via <see cref="ToolsServices.AddMeshsteadPlugin"/>, mapping plugin
/// IDs, tool names, and connection kind IDs cleanly.
/// </summary>
public sealed class PluginCatalog : IPluginCatalog
{
    private static readonly IReadOnlyDictionary<string, (string Name, string Description)> Descriptions =
        new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase)
        {
            ["home_assistant"] = ("Home Assistant", "Smart-home entity inspection and service control over your local network or Nabu Casa."),
            ["github"] = ("GitHub", "Authenticated Git over HTTPS and GitHub API access for your repositories."),
        };

    private readonly Dictionary<string, PluginInfo> _byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _toolToPlugin = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _kindToPlugin = new(StringComparer.Ordinal);

    internal PluginCatalog(
        IEnumerable<RegisteredPlugin> plugins,
        IEnumerable<ITool> tools,
        IEnumerable<IConnectionKind> kinds)
    {
        var toolNamesByType = tools.GroupBy(t => t.GetType()).ToDictionary(g => g.Key, g => g.First().Definition.Name);
        var kindDisplayById = kinds.GroupBy(k => k.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().DisplayName, StringComparer.Ordinal);
        var list = new List<PluginInfo>();

        foreach (var p in plugins)
        {
            var toolNames = new List<string>();
            foreach (var tt in p.ToolTypes)
            {
                if (toolNamesByType.TryGetValue(tt, out var name))
                {
                    toolNames.Add(name);
                    _toolToPlugin[name] = p.Id;
                }
            }
            foreach (var kindId in p.ConnectionKindIds)
                _kindToPlugin[kindId] = p.Id;

            var (displayName, desc) = Descriptions.TryGetValue(p.Id, out var known)
                ? known
                : (FallbackName(p, kindDisplayById), "Bundled integration plugin.");

            var info = new PluginInfo(p.Id, displayName, desc, toolNames, p.ConnectionKindIds);
            _byId[p.Id] = info;
            list.Add(info);
        }

        All = list;
    }

    public IReadOnlyList<PluginInfo> All { get; }

    public string? PluginOfTool(string toolName) =>
        _toolToPlugin.TryGetValue(toolName, out var id) ? id : null;

    public string? PluginOfConnectionKind(string kindId) =>
        _kindToPlugin.TryGetValue(kindId, out var id) ? id : null;

    public bool TryGet(string pluginId, out PluginInfo? info) =>
        _byId.TryGetValue(pluginId, out info);

    private static string FallbackName(RegisteredPlugin p, IReadOnlyDictionary<string, string> kindDisplayById)
    {
        foreach (var k in p.ConnectionKindIds)
        {
            if (kindDisplayById.TryGetValue(k, out var display)) return display;
        }
        return p.Id;
    }
}
