using Meshstead.Skills;
using static Meshstead.Web.Tests.SkillTestData;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// Leak suite, skills: a skill reaches a conversation (its index and its view) only where <see cref="SkillReach.Usable"/> says
/// so for everyone who hears it, and what is not usable reads as not found.
/// </summary>
[Collection("meshstead")]
public class SkillLeakTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static IEnumerable<string> Names(IEnumerable<SkillIndexLine> index) => index.Select(l => l.Name);

    [Fact]
    public async Task the_index_lists_only_skills_usable_in_this_conversation()
    {
        var w = await f.SkillWorldAsync();
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.PrivateA), "private-notes", "body", privateTo: w.MemberA);
        // Another agent's skill in a room this agent is in too.
        await f.SeedSkillAsync(w.Org, SkillWorld.OtherAgent, ReachOf(w.Shared), "other-agents", "body");

        // Control: in its own room, it is listed.
        Names(await f.SkillIndexAsync(Use(w.Org, SkillWorld.Agent, w.PrivateA, w.MemberA))).ShouldBe(["private-notes"]);

        // Not in another member's private room, nor in a shared room, nor in another agent's index.
        Names(await f.SkillIndexAsync(Use(w.Org, SkillWorld.Agent, w.PrivateB, w.MemberB))).ShouldBeEmpty();
        Names(await f.SkillIndexAsync(Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA, w.MemberB))).ShouldBeEmpty();
        Names(await f.SkillIndexAsync(Use(w.Org, SkillWorld.OtherAgent, w.PrivateA, w.MemberA))).ShouldBeEmpty("another agent's index, in the same room");
        // Control: the other agent's own skill is in its own index, and not in this agent's (shared room above).
        Names(await f.SkillIndexAsync(Use(w.Org, SkillWorld.OtherAgent, w.Shared, w.MemberA, w.MemberB))).ShouldBe(["other-agents"]);
    }

    [Fact]
    public async Task skill_view_of_an_unusable_skill_reads_as_not_found()
    {
        var w = await f.SkillWorldAsync();
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.OtherShared), "other-room", "room body");
        await f.SeedSkillAsync(w.Org, SkillWorld.OtherAgent, ReachOf(w.Shared), "other-agent", "agent body");
        var deleted = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.Shared), "removed", "removed body");
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.Shared), "tagged", "tagged body", tags: ["work"]);
        await f.TagRuleAsync(w.Admin, "work", w.MemberA);
        var here = Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA);

        // Controls: each is found where it is usable.
        (await f.ViewSkillAsync(Use(w.Org, SkillWorld.Agent, w.OtherShared, w.MemberA), "other-room"))!.Body.ShouldBe("room body");
        (await f.ViewSkillAsync(Use(w.Org, SkillWorld.OtherAgent, w.Shared, w.MemberA), "other-agent"))!.Body.ShouldBe("agent body");
        (await f.ViewSkillAsync(here, "removed"))!.Body.ShouldBe("removed body");
        (await f.ViewSkillAsync(here, "tagged"))!.Body.ShouldBe("tagged body", "the one person on the tag's rule may use it");

        await f.DeleteSkillAsync(deleted);

        (await f.ViewSkillAsync(here, "other-room")).ShouldBeNull("another room's");
        (await f.ViewSkillAsync(here, "other-agent")).ShouldBeNull("another agent's");
        (await f.ViewSkillAsync(here, "removed")).ShouldBeNull("a deleted one");
        (await f.ViewSkillAsync(Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA, w.MemberB), "tagged")).ShouldBeNull("a tag rule the audience fails");
        (await f.ViewSkillAsync(here, "never-existed")).ShouldBeNull("a name that never existed");
        // A name the database cannot hold, or none could have been saved under, is just as unknown: it never reaches a query.
        (await f.ViewSkillAsync(here, "a\0b")).ShouldBeNull("a name with a NUL character");
        (await f.ViewSkillAsync(here, new string('a', 10_000))).ShouldBeNull("a name of 10,000 characters");
        (await f.ResolveSkillAsync(here, "a\0b")).ShouldBeNull("resolving the NUL name");
    }

    [Fact]
    public async Task a_note_is_shown_only_in_its_own_room()
    {
        var w = await f.SkillWorldAsync();
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.PrivateA), "deploy-checks", "the steps", note: "the specifics", privateTo: w.MemberA);
        // An agent's own skill is usable in every room, but a note has no room to be shown in there (one stored on it, as a
        // lowered rule or another path could leave it, is never shown).
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "shared-checks", "the shared steps", note: "the shared specifics");

        // Control: in its own room, the note is shown.
        var own = await f.ViewSkillAsync(Use(w.Org, SkillWorld.Agent, w.PrivateA, w.MemberA), "deploy-checks");
        own!.Note.ShouldBe("the specifics");

        var shared = await f.ViewSkillAsync(Use(w.Org, SkillWorld.Agent, w.PrivateB, w.MemberB), "shared-checks");
        shared!.Body.ShouldBe("the shared steps");
        shared.Note.ShouldBeEmpty();
    }

    [Fact]
    public async Task nothing_is_used_with_nobody_listening()
    {
        var w = await f.SkillWorldAsync();
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "stored-one", "stored body");
        var bundled = new TestBundledSkills(new BundledSkill("bundled-one", "A bundled skill", "bundled body", []));
        var somebody = Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA);
        var nobody = Use(w.Org, SkillWorld.Agent, w.Shared);

        // Control: with someone listening, both are there.
        Names(await f.SkillIndexAsync(somebody, bundled)).ShouldBe(["bundled-one", "stored-one"]);
        (await f.ViewSkillAsync(somebody, "stored-one", bundled)).ShouldNotBeNull();
        (await f.ViewSkillAsync(somebody, "bundled-one", bundled)).ShouldNotBeNull();

        Names(await f.SkillIndexAsync(nobody, bundled)).ShouldBeEmpty();
        (await f.ViewSkillAsync(nobody, "stored-one", bundled)).ShouldBeNull();
        (await f.ViewSkillAsync(nobody, "bundled-one", bundled)).ShouldBeNull();
        (await f.ResolveSkillAsync(nobody, "bundled-one", bundled)).ShouldBeNull();
    }

    [Fact]
    public async Task a_stranger_to_the_org_uses_no_bundled_skill()
    {
        var w = await f.SkillWorldAsync();
        var bundled = new TestBundledSkills(new BundledSkill("bundled-one", "A bundled skill", "bundled body", []));

        // Control: a member of the org gets it.
        Names(await f.SkillIndexAsync(Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA), bundled)).ShouldBe(["bundled-one"]);

        var stranger = Use(w.Org, SkillWorld.Agent, w.Shared, Guid.NewGuid());
        Names(await f.SkillIndexAsync(stranger, bundled)).ShouldBeEmpty();
        (await f.ViewSkillAsync(stranger, "bundled-one", bundled)).ShouldBeNull();
    }
}
