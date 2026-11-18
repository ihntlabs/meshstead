using System.Runtime.Versioning;
using System.Security.Cryptography;
using Meshstead.Connections;
using Meshstead.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meshstead.Web.Tests.Connections;

/// <summary>
/// The secrets key is read when the host starts, from the folders the configuration names (HA-first plan, Task T2): a key that is
/// missing or unsafe logs its one warning at start, not at the first connection, and connections are off. The host is a bare container
/// with the tools registered, started as a host starts its services; the fixture's host shows the same wiring with a present key
/// (<see cref="ConnectionSpecs"/> connects through it).
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class SecretKeyWiringTests : IDisposable
{
    private readonly SecretKeyFiles _files = new();

    public void Dispose() => _files.Dispose();

    [Theory]
    // The control: a good key in the configured folder is loaded, with no warning. Then: no key in the configured folder, and a key that
    // sits under the configured data folder (which a backup would take).
    [InlineData("a good key in the configured folder", true, "")]
    [InlineData("no key in the configured folder", false, "missing")]
    [InlineData("a key under the configured data folder", false, "under the data folder")]
    public async Task the_key_is_read_from_the_configured_folders_when_the_host_starts(string situation, bool present, string problem)
    {
        // Given a configuration naming a key folder and a data folder
        var keyDir = situation == "no key in the configured folder" ? Path.Combine(_files.Root, "no-keys") : _files.Write(RandomNumberGenerator.GetBytes(32), "keys");
        var dataDir = situation == "a key under the configured data folder" ? _files.Root : _files.DataDir;
        var logs = new CapturedLogs();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(logs));
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Meshstead:Secrets:KeyDir"] = keyDir, ["Meshstead:DataDir"] = dataDir })
            .Build();
        services.AddMeshsteadTools(config);
        await using var provider = services.BuildServiceProvider();

        // When the host starts its services
        foreach (var service in provider.GetServices<IHostedService>()) await service.StartAsync(CancellationToken.None);

        // Then the key was read, and a problem was warned about once, before anything asked for the key
        var warnings = logs.Entries.Where(e => e.StartsWith("Warning ", StringComparison.Ordinal)).ToList();
        warnings.Count.ShouldBe(present ? 0 : 1, string.Join("; ", logs.Entries));
        if (!present) warnings[0].ShouldContain($"Connections are off: the secrets key is {problem}");

        // And it is one key for the host's life: asked for again, at the root and in a scope (as a step asks), it is the same key, read
        // and warned about no more
        var key = provider.GetRequiredService<SecretKey>();
        provider.GetRequiredService<SecretKey>().ShouldBeSameAs(key);
        await using (var scope = provider.CreateAsyncScope()) scope.ServiceProvider.GetRequiredService<SecretKey>().ShouldBeSameAs(key);
        key.Present.ShouldBe(present);
        logs.Entries.Count(e => e.StartsWith("Warning ", StringComparison.Ordinal)).ShouldBe(present ? 0 : 1, string.Join("; ", logs.Entries));
    }
}
