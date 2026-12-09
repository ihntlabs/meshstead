using Meshstead.Skills;
using Meshstead.Web.Skills;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class SkillUpgradeTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task migrates_legacy_agent_and_org_skills_merges_identical_collisions_and_disambiguates_different_ones()
    {
        var w = await f.SkillWorldAsync();
        await f.CreateAgentAsync(w.Admin, SkillWorld.OtherAgent, provider: "echo", displayName: "Other");

        // 1. Live legacy "agent" skill -> library assigned to [Agent].
        var single = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "single-agent", "1. Single.");

        // 2. Deleted legacy "agent" skill -> library with deleted LiveKey.
        var deleted = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "old-deleted", "1. Gone.");
        await f.DeleteSkillAsync(deleted);

        // 3. Identical-content collision across two agents -> merged into one library skill assigned to both.
        var sameA = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "shared-same", "1. Identical.",
            createdAt: DateTimeOffset.UtcNow.AddMinutes(-5));
        var sameB = await f.SeedSkillAsync(w.Org, SkillWorld.OtherAgent, "agent", "shared-same", "1. Identical.",
            createdAt: DateTimeOffset.UtcNow.AddMinutes(-10));

        // 4. Different-content collision across two agents -> both kept, second disambiguated.
        var diffA = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "shared-diff", "1. Version A.",
            createdAt: DateTimeOffset.UtcNow.AddMinutes(-2));
        var diffB = await f.SeedSkillAsync(w.Org, SkillWorld.OtherAgent, "agent", "shared-diff", "1. Version B.",
            createdAt: DateTimeOffset.UtcNow.AddMinutes(-10));

        // 5. Legacy "org" skill -> library preserving AllAgents.
        var legacyOrg = await f.SeedSkillAsync(w.Org, "", "org", "legacy-org", "1. Org.");
        await f.UpdateSkillAsync(legacyOrg.Id, s => s.AllAgents = true);

        var count = await SkillUpgrade.RunAsync(f.Host.DocumentStore(), TimeProvider.System, CancellationToken.None);
        count.ShouldBe(7);

        var all = await f.AllSkillsAsync();
        all.ShouldNotContain(s => s.Reach == "agent" || s.Reach == "org");

        // 1. Single agent skill
        var migratedSingle = all.Single(s => s.Id == single.Id);
        (migratedSingle.Reach, migratedSingle.Agent, migratedSingle.LiveKey, migratedSingle.AllAgents)
            .ShouldBe(("library", "", "library|single-agent", false));
        migratedSingle.SharedAgents.ShouldBe([SkillWorld.Agent]);
        (await f.AllSkillVersionsAsync(single.Id)).ShouldAllBe(v => v.Reach == "library" && v.Agent == "");

        // 2. Deleted skill
        var migratedDeleted = all.Single(s => s.Id == deleted.Id);
        (migratedDeleted.Reach, migratedDeleted.Agent, migratedDeleted.LiveKey)
            .ShouldBe(("library", "", $"library|old-deleted|{deleted.Id:N}"));

        // 3. Identical collision merged
        var merged = all.Where(s => s.Name == "shared-same").ShouldHaveSingleItem();
        merged.SharedAgents.Order().ShouldBe([SkillWorld.Agent, SkillWorld.OtherAgent]);
        all.ShouldNotContain(s => s.Id == sameB.Id);
        (await f.AllSkillVersionsAsync(sameB.Id)).ShouldBeEmpty();

        // 4. Different collision disambiguated
        var keptA = all.Single(s => s.Id == diffA.Id);
        var keptB = all.Single(s => s.Id == diffB.Id);
        keptA.Name.ShouldBe("shared-diff");
        keptB.Name.ShouldNotBe("shared-diff");
        keptB.Name.ShouldStartWith("shared-diff-");
        SkillStore.LegalName(keptB.Name).ShouldBeTrue();
        keptB.LiveKey.ShouldBe($"library|{keptB.Name}");
        (await f.AllSkillVersionsAsync(keptB.Id)).Single().Name.ShouldBe(keptB.Name);

        // 5. Legacy org skill
        var migratedOrg = all.Single(s => s.Id == legacyOrg.Id);
        (migratedOrg.Reach, migratedOrg.AllAgents).ShouldBe(("library", true));

        // 6. Idempotent on second run
        var secondRun = await SkillUpgrade.RunAsync(f.Host.DocumentStore(), TimeProvider.System, CancellationToken.None);
        secondRun.ShouldBe(0);
    }
}
