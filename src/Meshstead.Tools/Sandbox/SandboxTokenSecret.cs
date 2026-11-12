using Meshstead.Secrets;
using Microsoft.Extensions.Options;

namespace Meshstead.Tools;

/// <summary>The sandbox token (<c>Meshstead:Sandbox:Token</c>) as a known secret, when one is set.</summary>
public sealed class SandboxTokenSecret(IOptions<SandboxOptions> options) : IKnownSecrets
{
    public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>(options.Value.Token is { Length: > 0 } token ? [token] : []);
}
