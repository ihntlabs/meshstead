namespace Meshstead.Plugins.GitHub;

/// <summary>
/// GitHub, over its REST API and Git smart HTTP, with a fine-grained personal access token the core holds. Everything the plugin
/// brings is listed here, so the core names it once, where the host is composed.
/// </summary>
public sealed class GitHubPlugin : IMeshsteadPlugin
{
    public string Id => "github";

    public IReadOnlyList<Type> Tools => [];

    public IReadOnlyList<Type> ConnectionKinds => [typeof(GitHubKind)];
}
