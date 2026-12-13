using System.Reflection;
using Marten;
using Meshstead.Skills;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Meshstead.Web.Tests.SkillTestData;

namespace Meshstead.Web.Tests.Api;

/// <summary>The skill store's reads: what the index lists, in what order, and which skill a name resolves to.</summary>
[Collection("meshstead")]
public class SkillStoreTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static IEnumerable<string> Names(IEnumerable<SkillIndexLine> index) => index.Select(l => l.Name);

    [Fact]
    public async Task the_index_is_ordered_by_name()
    {
        var w = await f.SkillWorldAsync();
        // Seeded out of order. By ordinal value '-' < '0' < 'b'; a culture or a database collation puts a0 first.
        foreach (var name in new[] { "ab", "a0", "a-b" })
            await f.SeedLibrarySkillAsync(w.Org, name, "body", sharedAgents: [SkillWorld.Agent]);

        Names(await f.SkillIndexAsync(Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA))).ShouldBe(["a-b", "a0", "ab"]);
    }

    [Fact]
    public async Task the_index_sorts_by_character_value_not_by_the_culture()
    {
        var w = await f.SkillWorldAsync();
        // A legal name (lower-case letters, digits, dashes) sorts the same by ordinal value and by ICU's culture rules, so the row
        // above cannot tell them apart on Linux. These names are not legal ones (the write path refuses them); they are seeded
        // directly, only to pin the comparison: by value 'Z' comes before 'a', by culture it comes after.
        foreach (var name in new[] { "alpha", "Zeta" })
            await f.SeedLibrarySkillAsync(w.Org, name, "body", sharedAgents: [SkillWorld.Agent]);

        Names(await f.SkillIndexAsync(Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA))).ShouldBe(["Zeta", "alpha"]);
    }

    [Fact]
    public async Task a_rooms_own_skill_shadows_the_library_and_a_bundled_one_of_the_same_name()
    {
        var w = await f.SkillWorldAsync();
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.Shared), "deploy-checks", "room body", description: "The room's");
        await f.SeedLibrarySkillAsync(w.Org, "deploy-checks", "library body", description: "The library's", sharedAgents: [SkillWorld.Agent]);
        var bundled = new TestBundledSkills(new BundledSkill("deploy-checks", "The bundled one", "bundled body", []));

        var inRoom = Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA);
        var index = await f.SkillIndexAsync(inRoom, bundled);
        index.ShouldBe([new SkillIndexLine("deploy-checks", "The room's")]);
        (await f.ViewSkillAsync(inRoom, "deploy-checks", bundled))!.Body.ShouldBe("room body");
        (await f.ResolveSkillAsync(inRoom, "deploy-checks", bundled))!.Stored!.Reach.ShouldBe(ReachOf(w.Shared));

        // Control: in another room it is the library's.
        var elsewhere = Use(w.Org, SkillWorld.Agent, w.OtherShared, w.MemberA);
        (await f.SkillIndexAsync(elsewhere, bundled)).ShouldBe([new SkillIndexLine("deploy-checks", "The library's")]);
        (await f.ViewSkillAsync(elsewhere, "deploy-checks", bundled))!.Body.ShouldBe("library body");
    }

    [Fact]
    public async Task a_library_skill_shadows_a_bundled_one_of_the_same_name()
    {
        var w = await f.SkillWorldAsync();
        await f.SeedLibrarySkillAsync(w.Org, "deploy-checks", "library body", description: "The library's", sharedAgents: [SkillWorld.Agent]);
        var bundled = new TestBundledSkills(new BundledSkill("deploy-checks", "The bundled one", "bundled body", []));
        var use = Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA);

        (await f.SkillIndexAsync(use, bundled)).ShouldBe([new SkillIndexLine("deploy-checks", "The library's")]);
        var resolved = await f.ResolveSkillAsync(use, "deploy-checks", bundled);
        resolved!.Stored.ShouldNotBeNull();
        resolved.Bundled.ShouldBeNull();

        // Control: with no library skill assigned to OtherAgent, the bundled one is what the name is.
        var other = Use(w.Org, SkillWorld.OtherAgent, w.Shared, w.MemberA);
        (await f.SkillIndexAsync(other, bundled)).ShouldBe([new SkillIndexLine("deploy-checks", "The bundled one")]);
        var bundledOnly = await f.ResolveSkillAsync(other, "deploy-checks", bundled);
        bundledOnly!.Stored.ShouldBeNull();
        bundledOnly.Bundled!.Body.ShouldBe("bundled body");
        (await f.ViewSkillAsync(other, "deploy-checks", bundled))!.Body.ShouldBe("bundled body");
    }

    [Fact]
    public async Task a_deleted_skill_is_in_no_index()
    {
        var w = await f.SkillWorldAsync();
        var gone = await f.SeedLibrarySkillAsync(w.Org, "gone", "body", sharedAgents: [SkillWorld.Agent]);
        await f.SeedLibrarySkillAsync(w.Org, "stays", "body", sharedAgents: [SkillWorld.Agent]);
        var use = Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA);

        // Control: both are listed until one is deleted.
        Names(await f.SkillIndexAsync(use)).ShouldBe(["gone", "stays"]);
        await f.DeleteSkillAsync(gone);

        Names(await f.SkillIndexAsync(use)).ShouldBe(["stays"]);
    }

    [Fact]
    public void the_skill_head_holds_no_content()
    {
        // The index loads heads; if a head held a body, a note or files, every turn would carry them all.
        var properties = typeof(Skill).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).ToList();
        properties.ShouldNotBeEmpty();
        properties.ShouldNotContain("Body");
        properties.ShouldNotContain("Note");
        properties.ShouldNotContain("Files");
    }

    [Fact]
    public async Task a_skill_whose_current_version_is_gone_reads_as_not_found()
    {
        var w = await f.SkillWorldAsync();
        var broken = await f.SeedLibrarySkillAsync(w.Org, "broken", "body", sharedAgents: [SkillWorld.Agent]);
        await f.SeedLibrarySkillAsync(w.Org, "fine", "body", sharedAgents: [SkillWorld.Agent]);
        var use = Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA);
        (await f.ViewSkillAsync(use, "broken")).ShouldNotBeNull("control: it reads while its version is there");

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.HardDelete<SkillVersion>(broken.CurrentVersion);
            await session.SaveChangesAsync();
        }

        (await f.ViewSkillAsync(use, "broken")).ShouldBeNull();
        (await f.ViewSkillAsync(use, "fine")).ShouldNotBeNull();
    }

    [Fact]
    public async Task a_skill_whose_current_version_is_another_skills_reads_as_not_found()
    {
        var w = await f.SkillWorldAsync();
        var mine = await f.SeedLibrarySkillAsync(w.Org, "mine", "my body", sharedAgents: [SkillWorld.Agent]);
        var theirs = await f.SeedLibrarySkillAsync(w.Org, "theirs", "their body", sharedAgents: [SkillWorld.Agent]);
        var use = Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA);
        (await f.ViewSkillAsync(use, "mine"))!.Body.ShouldBe("my body", "control: it reads its own version");

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var head = (await session.LoadAsync<Skill>(mine.Id))!;
            head.CurrentVersion = theirs.CurrentVersion;
            session.Store(head);
            await session.SaveChangesAsync();
        }

        (await f.ViewSkillAsync(use, "mine")).ShouldBeNull();
    }

    [Fact]
    public void the_host_reads_skills_through_a_scoped_store_with_meshstead_bundled_skills()
    {
        using var first = f.Host.Services.CreateScope();
        var store = first.ServiceProvider.GetRequiredService<SkillStore>();
        first.ServiceProvider.GetRequiredService<SkillStore>().ShouldBeSameAs(store, "one store for the whole scope (one session)");
        var bundled = first.ServiceProvider.GetRequiredService<IBundledSkills>().ShouldBeOfType<MeshsteadBundledSkills>();
        bundled.All.Select(b => b.Name).ShouldBe([MeshsteadBundledSkills.GuideName, MeshsteadBundledSkills.IntegrationsName]);

        using var second = f.Host.Services.CreateScope();
        second.ServiceProvider.GetRequiredService<SkillStore>().ShouldNotBeSameAs(store, "another scope, another store");
    }

    [Fact]
    public async Task live_skill_names_are_unique_within_a_reach_under_a_fixed_index_name()
    {
        var w = await f.SkillWorldAsync();
        await f.SeedLibrarySkillAsync(w.Org, "deploy-checks", "body", sharedAgents: [SkillWorld.Agent]);

        // The conflict handler (a later task) tells this violation from any other by the index's name.
        var duplicate = await Should.ThrowAsync<Exception>(() => f.SeedLibrarySkillAsync(w.Org, "deploy-checks", "other body", sharedAgents: [SkillWorld.Agent]));
        Exception inner = duplicate;
        while (inner is not PostgresException && inner.InnerException is { } next) inner = next;
        var violation = inner.ShouldBeOfType<PostgresException>($"a duplicate live name is a unique violation: {duplicate.Message}");
        violation.SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
        violation.ConstraintName.ShouldBe(SkillStore.LiveKeyIndex);
    }

    [Fact]
    public async Task one_name_can_be_live_in_another_org_agent_room_and_again_after_a_delete()
    {
        var w = await f.SkillWorldAsync();
        var first = await f.SeedLibrarySkillAsync(w.Org, "deploy-checks", "body", sharedAgents: [SkillWorld.Agent]);

        // The unique index is on (org, agent, live key): none of these meets it. Each would, were a column left out.
        await f.SeedLibrarySkillAsync(Guid.NewGuid(), "deploy-checks", "another org's", sharedAgents: [SkillWorld.Agent]);
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.Shared), "deploy-checks", "a room's");
        await f.SeedSkillAsync(w.Org, SkillWorld.OtherAgent, ReachOf(w.Shared), "deploy-checks", "another agent's room");
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.OtherShared), "deploy-checks", "another room's");

        // And once the first is deleted, its reach can hold the name again.
        await f.DeleteSkillAsync(first);
        await f.SeedLibrarySkillAsync(w.Org, "deploy-checks", "its replacement", sharedAgents: [SkillWorld.Agent]);
    }

}
