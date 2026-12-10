using System.Text.RegularExpressions;
using Meshstead.Connections;

namespace Meshstead.Tools.Connections;

/// <summary>
/// Runtime catalog of all registered <see cref="OAuthAppDescriptor"/>s, collected from standalone descriptors
/// (e.g. Google Mail &amp; Calendar) and any <see cref="IOAuthConnectionKind"/> contributed by plugins.
/// </summary>
public sealed partial class OAuthAppCatalog : IOAuthAppCatalog
{
    private readonly Dictionary<string, OAuthAppDescriptor> _byId = new(StringComparer.OrdinalIgnoreCase);

    public OAuthAppCatalog(IEnumerable<OAuthAppDescriptor> descriptors, IEnumerable<IConnectionKind> kinds)
    {
        var list = new List<OAuthAppDescriptor>();

        foreach (var d in descriptors)
            Add(d, list);

        foreach (var kind in kinds)
        {
            if (kind is IOAuthConnectionKind oauthKind)
                Add(oauthKind.OAuth, list);
        }

        All = list;
    }

    public IReadOnlyList<OAuthAppDescriptor> All { get; }

    public bool TryGet(string providerId, out OAuthAppDescriptor? descriptor)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            descriptor = null;
            return false;
        }
        return _byId.TryGetValue(providerId.Trim(), out descriptor);
    }

    private void Add(OAuthAppDescriptor d, List<OAuthAppDescriptor> list)
    {
        ArgumentNullException.ThrowIfNull(d);
        if (string.IsNullOrWhiteSpace(d.Id) || !IdRegex().IsMatch(d.Id))
            throw new InvalidOperationException($"OAuth app descriptor id '{d.Id}' must be lowercase alphanumeric/hyphens/underscores.");
        if (string.IsNullOrWhiteSpace(d.DisplayName))
            throw new InvalidOperationException($"OAuth app '{d.Id}' must specify DisplayName.");
        if (string.IsNullOrWhiteSpace(d.SetupHelp))
            throw new InvalidOperationException($"OAuth app '{d.Id}' must specify SetupHelp.");
        if (string.IsNullOrWhiteSpace(d.AuthorizeEndpoint) || string.IsNullOrWhiteSpace(d.TokenEndpoint))
            throw new InvalidOperationException($"OAuth app '{d.Id}' must specify AuthorizeEndpoint and TokenEndpoint.");
        if (string.IsNullOrWhiteSpace(d.CallbackPath) || !d.CallbackPath.StartsWith("/api/oauth/", StringComparison.Ordinal))
            throw new InvalidOperationException($"OAuth app '{d.Id}' CallbackPath '{d.CallbackPath}' must start with '/api/oauth/'.");

        if (_byId.ContainsKey(d.Id))
            throw new InvalidOperationException($"Duplicate OAuth app descriptor id '{d.Id}'.");

        _byId[d.Id] = d;
        list.Add(d);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex IdRegex();
}
