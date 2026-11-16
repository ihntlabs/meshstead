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
            await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", name, "body");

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
            await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", name, "body");

        Names(await f.SkillIndexAsync(Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA))).ShouldBe(["Zeta", "alpha"]);
    }

    [Fact]
    public async Task a_rooms_own_skill_shadows_the_agents_own_and_a_bundled_one_of_the_same_name()
    {
        var w = await f.SkillWorldAsync();
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.Shared), "deploy-checks", "room body", description: "The room's");
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "deploy-checks", "agent body", description: "The agent's");
        var bundled = new TestBundledSkills(new BundledSkill("deploy-checks", "The bundled one", "bundled body", []));

        var inRoom = Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA);
        var index = await f.SkillIndexAsync(inRoom, bundled);
        index.ShouldBe([new SkillIndexLine("deploy-checks", "The room's")]);
        (await f.ViewSkillAsync(inRoom, "deploy-checks", bundled))!.Body.ShouldBe("room body");
        (await f.ResolveSkillAsync(inRoom, "deploy-checks", bundled))!.Stored!.Reach.ShouldBe(ReachOf(w.Shared));

        // Control: in another room it is the agent's own.
        var elsewhere = Use(w.Org, SkillWorld.Agent, w.OtherShared, w.MemberA);
        (await f.SkillIndexAsync(elsewhere, bundled)).ShouldBe([new SkillIndexLine("deploy-checks", "The agent's")]);
        (await f.ViewSkillAsync(elsewhere, "deploy-checks", bundled))!.Body.ShouldBe("agent body");
    }

    [Fact]
    public async Task the_agents_own_skill_shadows_a_bundled_one_of_the_same_name()
    {
        var w = await f.SkillWorldAsync();
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "deploy-checks", "agent body", description: "The agent's");
        var bundled = new TestBundledSkills(new BundledSkill("deploy-checks", "The bundled one", "bundled body", []));
        var use = Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA);

        (await f.SkillIndexAsync(use, bundled)).ShouldBe([new SkillIndexLine("deploy-checks", "The agent's")]);
        var resolved = await f.ResolveSkillAsync(use, "deploy-checks", bundled);
        resolved!.Stored.ShouldNotBeNull();
        resolved.Bundled.ShouldBeNull();

        // Control: with no skill of the agent's own, the bundled one is what the name is.
        var other = Use(w.Org, SkillWorld.OtherAgent, w.Shared, w.MemberA);
        (await f.SkillIndexAsync(other, bundled)).ShouldBe([new SkillIndexLine("deploy-checks", "The bundled one")]);
        var bundledOnly = await f.ResolveSkillAsync(other, "deploy-checks", bundled);
        bundledOnly!.Stored.ShouldBeNull();
        bundledOnly.Bundled!.Body.ShouldBe("bundled body");
        (await f.ViewSkillAsync(other, "deploy-checks", bundled))!.Body.ShouldBe("bundled body");
    }

    [Fact]
    public async Task a_housemates_skill_comes_before_the_agents_own()
    {
        var w = await f.SkillWorldAsync();
        await f.ShareMemberSkillsAsync(w.Org, on: true);
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.PrivateA), "deploy-checks", "housemate body", description: "The housemate's", privateTo: w.MemberA);
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "deploy-checks", "agent body", description: "The agent's");

        var use = Use(w.Org, SkillWorld.Agent, w.PrivateB, w.MemberB);
        (await f.SkillIndexAsync(use)).ShouldBe([new SkillIndexLine("deploy-checks", "The housemate's")]);
        (await f.ViewSkillAsync(use, "deploy-checks"))!.Body.ShouldBe("housemate body");

        // Control: with the setting off the housemate's is not usable, and the agent's own is what the name is.
        await f.ShareMemberSkillsAsync(w.Org, on: false);
        (await f.ViewSkillAsync(use, "deploy-checks"))!.Body.ShouldBe("agent body");
    }

    [Fact]
    public async Task two_housemates_skills_of_one_name_list_the_earlier()
    {
        var w = await f.SkillWorldAsync();
        await f.ShareMemberSkillsAsync(w.Org, on: true);
        var now = DateTimeOffset.UtcNow;
        // Seeded later one first, so neither the order they were stored in nor the order of the rooms picks the winner.
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.PrivateA), "deploy-checks", "later body", description: "The later one",
            privateTo: w.MemberA, createdAt: now);
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.PrivateB), "deploy-checks", "earlier body", description: "The earlier one",
            privateTo: w.MemberB, createdAt: now.AddHours(-1));

        var use = Use(w.Org, SkillWorld.Agent, w.PrivateAdmin, w.Admin);
        (await f.SkillIndexAsync(use)).ShouldBe([new SkillIndexLine("deploy-checks", "The earlier one")]);
        (await f.ViewSkillAsync(use, "deploy-checks"))!.Body.ShouldBe("earlier body");
    }

    [Fact]
    public async Task housemates_skills_made_at_one_moment_go_to_the_lowest_id()
    {
        var w = await f.SkillWorldAsync();
        await f.ShareMemberSkillsAsync(w.Org, on: true);
        var moment = DateTimeOffset.UtcNow;
        var low = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var high = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.PrivateA), "deploy-checks", "high body", privateTo: w.MemberA, createdAt: moment, id: high);
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.PrivateB), "deploy-checks", "low body", privateTo: w.MemberB, createdAt: moment, id: low);

        (await f.ViewSkillAsync(Use(w.Org, SkillWorld.Agent, w.PrivateAdmin, w.Admin), "deploy-checks"))!.Body.ShouldBe("low body");
    }

    [Fact]
    public async Task a_deleted_skill_is_in_no_index()
    {
        var w = await f.SkillWorldAsync();
        var gone = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "gone", "body");
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "stays", "body");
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
        var broken = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "broken", "body");
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "fine", "body");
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
        var mine = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "mine", "my body");
        var theirs = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "theirs", "their body");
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
    public void the_host_reads_skills_through_a_scoped_store_with_no_bundled_skills_yet()
    {
        using var first = f.Host.Services.CreateScope();
        var store = first.ServiceProvider.GetRequiredService<SkillStore>();
        first.ServiceProvider.GetRequiredService<SkillStore>().ShouldBeSameAs(store, "one store for the whole scope (one session)");
        first.ServiceProvider.GetRequiredService<IBundledSkills>().ShouldBeOfType<NoBundledSkills>().All.ShouldBeEmpty();

        using var second = f.Host.Services.CreateScope();
        second.ServiceProvider.GetRequiredService<SkillStore>().ShouldNotBeSameAs(store, "another scope, another store");
    }

    [Fact]
    public async Task live_skill_names_are_unique_within_a_reach_under_a_fixed_index_name()
    {
        var w = await f.SkillWorldAsync();
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "deploy-checks", "body");

        // The conflict handler (a later task) tells this violation from any other by the index's name.
        var duplicate = await Should.ThrowAsync<Exception>(() => f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "deploy-checks", "other body"));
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
        var first = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "deploy-checks", "body");

        // The unique index is on (org, agent, live key): none of these meets it. Each would, were a column left out.
        await f.SeedSkillAsync(Guid.NewGuid(), SkillWorld.Agent, "agent", "deploy-checks", "another org's");
        await f.SeedSkillAsync(w.Org, SkillWorld.OtherAgent, "agent", "deploy-checks", "another agent's own");
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.Shared), "deploy-checks", "a room's");
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.OtherShared), "deploy-checks", "another room's");

        // And once the first is deleted, its reach can hold the name again.
        await f.DeleteSkillAsync(first);
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "deploy-checks", "its replacement");
    }

    [Fact]
    public async Task a_rooms_own_skill_shadows_a_housemates_of_the_same_name()
    {
        var w = await f.SkillWorldAsync();
        await f.ShareMemberSkillsAsync(w.Org, on: true);
        var now = DateTimeOffset.UtcNow;
        // The housemate's is the earlier one, so only the rank can put the viewer's own first.
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.PrivateA), "deploy-checks", "housemate body", description: "The housemate's",
            privateTo: w.MemberA, createdAt: now.AddHours(-1));
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.PrivateB), "deploy-checks", "own body", description: "The viewer's own",
            privateTo: w.MemberB, createdAt: now);

        var own = Use(w.Org, SkillWorld.Agent, w.PrivateB, w.MemberB);
        (await f.SkillIndexAsync(own)).ShouldBe([new SkillIndexLine("deploy-checks", "The viewer's own")]);
        (await f.ViewSkillAsync(own, "deploy-checks"))!.Body.ShouldBe("own body");

        // Control: where neither is the room's own, the earlier one wins.
        var third = Use(w.Org, SkillWorld.Agent, w.PrivateAdmin, w.Admin);
        (await f.ViewSkillAsync(third, "deploy-checks"))!.Body.ShouldBe("housemate body");
    }
}
