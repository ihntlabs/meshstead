using Meshstead.Connections;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Tools.Git;

/// <summary>
/// The Git broker's provider catalog: every registered connection kind that is a Git provider (<see cref="IGitConnectionKind"/>),
/// validated once here and found by kind id, Git host or API host. The core is provider-neutral - the catalog is what a later task's broker
/// resolves through - so a provider's setup lives only in its plugin and the catalog asks a kind for nothing but the descriptor:
/// not even a display name.
/// </summary>
public sealed class GitProviderCatalog
{
    public GitProviderCatalog(IEnumerable<IConnectionKind> kinds)
    {
        ArgumentNullException.ThrowIfNull(kinds);

        var git = kinds.OfType<IGitConnectionKind>().ToList();
        foreach (var kind in git)
        {
            if (!GitHost.IsCanonical(kind.GitHost))
                throw new InvalidOperationException(
                    $"The Git connection kind {kind.GetType().FullName} names the Git host \"{kind.GitHost}\", which is not a canonical host: one spelling of one DNS name, the Git-host rule the sandbox's environment construction shares (GitHost.IsCanonical), not the wider Origin grammar non-Git connections use.");
            if (kind.HttpsRemotePrefix != $"https://{kind.GitHost}/")
                throw new InvalidOperationException(
                    $"The Git connection kind {kind.GetType().FullName} has the HTTPS remote prefix \"{kind.HttpsRemotePrefix}\", which is not exactly https://{kind.GitHost}/.");
        }

        foreach (var group in git.GroupBy(k => k.Id, StringComparer.Ordinal).Where(g => g.Count() > 1))
            throw new InvalidOperationException(
                $"The Git connection kind id \"{group.Key}\" is registered twice: by {string.Join(" and by ", group.Select(k => k.GetType().FullName))}.");
        foreach (var group in git.GroupBy(k => k.GitHost, StringComparer.Ordinal).Where(g => g.Count() > 1))
            throw new InvalidOperationException(
                $"The Git host \"{group.Key}\" is registered twice: by {string.Join(" and by ", group.Select(k => k.GetType().FullName))}.");

        foreach (var kind in git)
        foreach (var host in kind.ApiHosts)
        {
            if (!GitHost.IsCanonical(host))
                throw new InvalidOperationException(
                    $"The Git connection kind {kind.GetType().FullName} names the API host \"{host}\", which is not a canonical host (GitHost.IsCanonical).");
            if (!kind.Hosts.Contains(host, StringComparer.Ordinal))
                throw new InvalidOperationException(
                    $"The Git connection kind {kind.GetType().FullName} signs for the API host \"{host}\", which is not one of its hosts, so no connection of it would record that host.");
            if (git.FirstOrDefault(k => string.Equals(k.GitHost, host, StringComparison.Ordinal)) is { } owner)
                throw new InvalidOperationException(
                    $"The Git connection kind {kind.GetType().FullName} signs for the API host \"{host}\", which is the Git host of {owner.GetType().FullName}: a Git host is Git only.");
        }

        foreach (var group in git.SelectMany(k => k.ApiHosts.Select(h => (Kind: k, Host: h))).GroupBy(a => a.Host, StringComparer.Ordinal).Where(g => g.Count() > 1))
            throw new InvalidOperationException(
                $"The API host \"{group.Key}\" is registered twice: by {string.Join(" and by ", group.Select(a => a.Kind.GetType().FullName))}.");

        All = git;
    }

    /// <summary>Every registered Git provider, in registration order.</summary>
    public IReadOnlyList<IGitConnectionKind> All { get; }

    /// <summary>The Git provider of kind <paramref name="id"/>, or null when no registered provider has that id.</summary>
    public IGitConnectionKind? ForKind(string id) =>
        All.FirstOrDefault(k => string.Equals(k.Id, id, StringComparison.Ordinal));

    /// <summary>The Git provider whose Git host is <paramref name="host"/>, or null when no registered provider is at that host.</summary>
    public IGitConnectionKind? ForHost(string host) =>
        All.FirstOrDefault(k => string.Equals(k.GitHost, host, StringComparison.Ordinal));

    /// <summary>The Git provider that signs for the API host <paramref name="host"/>, or null when none does.</summary>
    public IGitConnectionKind? ForApiHost(string host) =>
        All.FirstOrDefault(k => k.ApiHosts.Contains(host, StringComparer.Ordinal));
}
