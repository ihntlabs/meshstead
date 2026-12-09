using Marten;
using Meshstead.Skills;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meshstead.Web.Skills;

/// <summary>
/// One-time startup migration converting legacy <c>agent</c> and <c>org</c> skills into unified <c>library</c> skills.
/// Safe to run on every startup: a second run finds zero legacy rows and changes nothing.
/// </summary>
public static class SkillUpgrade
{
    public static async Task<int> RunAsync(IDocumentStore store, TimeProvider clock, CancellationToken ct, ILogger? log = null)
    {
        await using var session = store.LightweightSession();
        return await SkillStore.MigrateLegacyReachesAsync(session, clock.GetUtcNow(), ct, log);
    }
}

/// <summary>Runs <see cref="SkillUpgrade"/> once at startup, after Marten has made the schema.</summary>
public sealed class SkillUpgradeStartup(IDocumentStore store, TimeProvider clock, ILogger<SkillUpgradeStartup> log) : IHostedService
{
    public async Task StartAsync(CancellationToken ct) => await SkillUpgrade.RunAsync(store, clock, ct, log);

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
