using Meshstead.Secrets;

namespace Meshstead.Web.Tests;

/// <summary>
/// A source of held secrets the test host adds beside the real ones. It holds none; when <see cref="Fails"/> is set it
/// throws, as a source whose store can't be read would. Reset by <see cref="MeshsteadFixture.ResetAsync"/>.
/// </summary>
public sealed class TestSecrets : IKnownSecrets
{
    public volatile bool Fails;

    public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) =>
        Fails ? throw new InvalidOperationException("the secrets store can't be read") : Task.FromResult<IReadOnlyList<string>>([]);
}
