namespace Meshstead.Plugins.GitHub;

/// <summary>
/// GitHub, over its REST API and Git smart HTTP, with a personal access token the core holds. Everything the plugin
/// brings is listed here, so the core names it once, where the host is composed.
/// </summary>
public sealed class GitHubPlugin : IMeshsteadPlugin
{
    public string Id => "github";

    public string Name => "GitHub";

    public string Description => "Authenticated Git over HTTPS and GitHub API access for your repositories.";

    public string Category => "Developer";

    public bool DefaultEnabled => false;

    public IReadOnlyList<Type> Tools => [];

    public IReadOnlyList<Type> ConnectionKinds => [typeof(GitHubKind)];
}
