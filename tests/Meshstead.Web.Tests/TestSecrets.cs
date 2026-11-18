using Meshstead.Secrets;

namespace Meshstead.Web.Tests;

/// <summary>
/// A source of held secrets the test host adds beside the real ones. It holds <see cref="Held"/> (none unless a test sets some); when <see cref="Fails"/> is set, or
/// <see cref="FailsWhen"/> says so for this listing, it throws, as a source whose store can't be read would. Reset by
/// <see cref="MeshsteadFixture.ResetAsync"/>.
/// </summary>
public sealed class TestSecrets : IKnownSecrets
{
    public volatile bool Fails;

    /// <summary>When set, a failing listing throws what Npgsql throws for a dropped connection (transient), not a plain error.</summary>
    public volatile bool Transient;

    /// <summary>The secrets this source lists: a test's own key, for a rule about a name that carries one.</summary>
    public volatile IReadOnlyList<string> Held = [];

    /// <summary>Asked at each listing, when set: whether this one fails (one caller's listing, say, and not another's).</summary>
    public volatile Func<bool>? FailsWhen;

    public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) =>
        Fails || FailsWhen?.Invoke() == true
            ? throw (Transient ? DatabaseBlips.Transient() : new InvalidOperationException("the secrets store can't be read"))
            : Task.FromResult(Held);
}
