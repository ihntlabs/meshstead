namespace Meshstead.Tools.Git;

/// <summary>
/// Where the broker's one upstream request goes out: a fresh handler per request, so no connection a provider's request opened
/// is ever reused for another. The production shape is <see cref="GuardedGitUpstreamTransport"/>; tests replace it so nothing
/// reaches the network.
/// </summary>
public interface IGitUpstreamTransport
{
    /// <summary>A new handler for one request, disposed with the client that holds it.</summary>
    HttpMessageHandler Create();
}
