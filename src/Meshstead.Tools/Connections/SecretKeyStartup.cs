using Microsoft.Extensions.Hosting;

namespace Meshstead.Connections;

/// <summary>
/// Makes the host resolve (or auto-generate in quickstart mode) the secrets key when it starts, not when the first
/// connection needs it: a missing or unsafe key logs its one warning at start, where an admin looks, instead of never.
/// </summary>
internal sealed class SecretKeyStartup : IHostedService
{
    // Taking the key as a parameter is what makes the container build it, and so load/create it, when the host starts its services.
    public SecretKeyStartup(SecretKey key) { }

    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
