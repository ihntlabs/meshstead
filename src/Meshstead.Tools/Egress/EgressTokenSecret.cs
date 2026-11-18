using Meshstead.Secrets;
using Microsoft.Extensions.Options;

namespace Meshstead.Tools;

/// <summary>The egress token as a secret: no request a workspace or <c>web_fetch</c> makes may carry it, and no call's arguments keep it.</summary>
public sealed class EgressTokenSecret(IOptions<EgressOptions> options) : IKnownSecrets
{
    public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>(options.Value.Token is { Length: > 0 } token ? [token] : []);
}
