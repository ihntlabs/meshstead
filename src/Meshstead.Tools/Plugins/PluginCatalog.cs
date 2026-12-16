using Meshstead.Connections;
using Meshstead.Plugins;

namespace Meshstead.Tools;

internal sealed record RegisteredPlugin(
    string Id,
    string Name,
    string Description,
    string Category,
    bool DefaultEnabled,
    IReadOnlyList<Type> ToolTypes,
    IReadOnlyList<string> ConnectionKindIds,
    IReadOnlyList<string> OAuthAppIds);

/// <summary>
/// Runtime index of every <see cref="IMeshsteadPlugin"/> registered via <see cref="ToolsServices.AddMeshsteadPlugin"/>,
/// mapping plugin IDs, tool names, connection kind IDs, and OAuth app IDs cleanly.
/// </summary>
public sealed class PluginCatalog : IPluginCatalog
{
    private readonly Dictionary<string, PluginInfo> _byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _toolToPlugin = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _kindToPlugin = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _oauthToPlugin = new(StringComparer.OrdinalIgnoreCase);

    internal PluginCatalog(
        IEnumerable<RegisteredPlugin> plugins,
        IEnumerable<ITool> tools,
        IEnumerable<IConnectionKind> kinds)
    {
        var toolNamesByType = tools.GroupBy(t => t.GetType()).ToDictionary(g => g.Key, g => g.First().Definition.Name);
        var kindsById = kinds.GroupBy(k => k.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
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

            var oauthIds = new List<string>();
            var seenOAuth = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var oauthId in p.OAuthAppIds)
            {
                if (!string.IsNullOrWhiteSpace(oauthId) && seenOAuth.Add(oauthId))
                {
                    oauthIds.Add(oauthId);
                    _oauthToPlugin[oauthId] = p.Id;
                }
            }

            foreach (var kindId in p.ConnectionKindIds)
            {
                _kindToPlugin[kindId] = p.Id;
                if (kindsById.TryGetValue(kindId, out var kind)
                    && kind is IOAuthConnectionKind oauthKind
                    && seenOAuth.Add(oauthKind.OAuth.Id))
                {
                    oauthIds.Add(oauthKind.OAuth.Id);
                    _oauthToPlugin[oauthKind.OAuth.Id] = p.Id;
                }
            }

            var displayName = !string.IsNullOrWhiteSpace(p.Name) ? p.Name : FallbackName(p, kindsById);
            var description = !string.IsNullOrWhiteSpace(p.Description) ? p.Description : "Bundled integration module.";
            var category = !string.IsNullOrWhiteSpace(p.Category) ? p.Category : "Integration";

            var info = new PluginInfo(
                p.Id,
                displayName,
                description,
                category,
                p.DefaultEnabled,
                toolNames,
                p.ConnectionKindIds,
                oauthIds);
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

    public string? PluginOfOAuthApp(string oauthAppId) =>
        _oauthToPlugin.TryGetValue(oauthAppId, out var id) ? id : null;

    public bool TryGet(string pluginId, out PluginInfo? info) =>
        _byId.TryGetValue(pluginId, out info);

    private static string FallbackName(RegisteredPlugin p, IReadOnlyDictionary<string, IConnectionKind> kindsById)
    {
        foreach (var k in p.ConnectionKindIds)
        {
            if (kindsById.TryGetValue(k, out var kind)) return kind.DisplayName;
        }
        return p.Id;
    }
}
