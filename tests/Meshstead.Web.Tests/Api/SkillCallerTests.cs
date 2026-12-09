using System.Text.Json;
using Meshstead.Skills;
using static Meshstead.Web.Tests.SkillTestData;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The caller arrives on the Skills routes Task 1.3 converted (Share, Undo, Delete), through the registration in <c>Program.cs</c>
/// (the caller middleware): the endpoints take a <c>[NotBody] Person caller</c> and read no principal. Without the registration a chain
/// that takes one builds it blank (<c>new Person()</c>, empty ids), and a blank caller is in no org: every skill reads to it as not
/// there, so the member who may see the skill being told 403, and the one who may act passing, are what show the middleware ran. The
/// store's gate still decides, in the endpoint's <c>LoadAsync</c>: a skill the caller may not see is the fixed RFC 404 body and one they
/// may see and not act on the fixed RFC 403 body (owner's default 1), and a refusal changes nothing. That holds for another org's skill
/// (even for this org's admin) and for a member's private-room skill (for the admin and another member), on all three routes.
/// </summary>
[Collection("meshstead")]
public class SkillCallerTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public enum Act { Share, Undo, Delete }

    private async Task<(int Status, string Body, string? ContentType)> SendAsync(Act act, Guid person, Skill skill, Guid change)
    {
        var result = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            switch (act)
            {
                case Act.Share: s.Post.Json(new { version = skill.Version }).ToUrl($"/api/skills/{skill.Id}/share"); break;
                case Act.Undo: s.Post.Url($"/api/skill-changes/{change}/undo"); break;
                default: s.Delete.Url($"/api/skills/{skill.Id}"); break;
            }
            s.IgnoreStatusCode();
        });
        return (result.Context.Response.StatusCode, await result.ReadAsTextAsync(), result.Context.Response.ContentType);
    }

    private async Task<string> WorldAsync() =>
        JsonSerializer.Serialize(new { skills = (await f.AllSkillsAsync()).OrderBy(x => x.Id), versions = (await f.AllSkillVersionsAsync()).OrderBy(x => x.Id) });

    /// <summary>
    /// For each act: a member outside the shared room asks about the room's skill (hidden from them: 404); member A, in the room, asks
    /// about the skill they may see and may not act on (the room's skill for a Share, which is its owner's; the agent's own for an Undo
    /// or a Delete, which are an admin's or its sharer's: 403); the admin, the room's owner, asks about the same skill and passes.
    /// </summary>
    [Theory]
    [InlineData(Act.Share, 200)]
    [InlineData(Act.Undo, 204)]
    [InlineData(Act.Delete, 204)]
    public async Task an_outsider_is_refused_404_a_member_who_may_see_the_skill_403_and_the_one_who_may_act_passes(Act act, int allowed)
    {
        var w = await f.SkillWorldAsync();
        var roomsSkill = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.Shared), "room-steps", "1. Build.");
        var librarySkill = await f.SeedLibrarySkillAsync(w.Org, "shared-steps", "1. Ship.", sharedAgents: [SkillWorld.Agent]);
        var target = act == Act.Share ? roomsSkill : librarySkill;
        var roomsChange = (await f.AllSkillVersionsAsync(roomsSkill.Id)).Single().Id;
        var targetChange = (await f.AllSkillVersionsAsync(target.Id)).Single().Id;
        var before = await WorldAsync();

        var outsider = await SendAsync(act, w.Guest, roomsSkill, roomsChange);
        (outsider.Status, outsider.Body).ShouldBe((404, ProblemBodies.NotFound), "a member not in the shared room: its skill is not there for them");
        outsider.ContentType.ShouldStartWith(ProblemBodies.ContentType);

        var member = await SendAsync(act, w.MemberA, target, targetChange);
        (member.Status, member.Body).ShouldBe((403, ProblemBodies.Forbidden), "member A may see the skill and may not do this to it");
        member.ContentType.ShouldStartWith(ProblemBodies.ContentType);
        (await WorldAsync()).ShouldBe(before, "a refusal changes nothing");

        // Control: the admin (the shared room's owner, and an admin for the agent's own) passes, as themselves.
        var admin = await SendAsync(act, w.Admin, target, targetChange);
        admin.Status.ShouldBe(allowed, admin.Body);
        var skills = await f.AllSkillsAsync();
        switch (act)
        {
            case Act.Share:
                skills.Count(s => s.Reach == "library").ShouldBe(2, "the share made the library skill of the room's skill's name");
                skills.Single(s => s.Id == roomsSkill.Id).SharedVersion.ShouldBe(1);
                break;
            case Act.Undo:
                skills.Single(s => s.Id == librarySkill.Id).DeletedAt.ShouldNotBeNull("undoing the first version of the library skill removes it");
                break;
            default:
                skills.ShouldNotContain(s => s.Id == librarySkill.Id, "erased for good");
                break;
        }
    }

    /// <summary>
    /// A skill of another org (of an agent with the same name as this org's, the agent's own and a room's) is not there for this org's
    /// admin, who may share, undo and erase the agent's own skills here: the fixed 404 on every act, never a 403 that would say the id
    /// exists; nor is a change id that does not exist. Two checks refuse another org's skill (the gate's own org clause, and
    /// <see cref="SkillReach"/>'s basics underneath it); this is the route-level pin that holds when both are gone. Control: this org's
    /// skill of the same name is the admin's to act on.
    /// </summary>
    [Theory]
    [InlineData(Act.Share)]
    [InlineData(Act.Undo)]
    [InlineData(Act.Delete)]
    public async Task a_skill_of_another_org_is_not_there_for_this_orgs_admin(Act act)
    {
        var w = await f.SkillWorldAsync();
        var foreign = await f.SeedLibrarySkillAsync(Guid.NewGuid(), "foreign-steps", "1. Elsewhere.", sharedAgents: [SkillWorld.Agent]);
        var foreignRoom = await f.SeedSkillAsync(Guid.NewGuid(), SkillWorld.Agent, ReachOf(w.Shared), "foreign-room-steps", "1. Elsewhere.");
        var before = await WorldAsync();

        foreach (var skill in new[] { foreign, foreignRoom })
        {
            var change = (await f.AllSkillVersionsAsync(skill.Id)).Single().Id;
            var reply = await SendAsync(act, w.Admin, skill, change);
            (reply.Status, reply.Body).ShouldBe((404, ProblemBodies.NotFound), $"{skill.Name}: another org's skill is not there");
        }
        if (act == Act.Undo)
        {
            var unknown = await SendAsync(act, w.Admin, foreign, Guid.NewGuid());
            (unknown.Status, unknown.Body).ShouldBe((404, ProblemBodies.NotFound), "a change that does not exist");
        }
        (await WorldAsync()).ShouldBe(before, "a refusal changes nothing");

        // Control: this org's skill of the same name (the shared room's for a Share, which the admin owns; the library skill otherwise).
        var own = act == Act.Share
            ? await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.Shared), "foreign-steps", "1. Here.")
            : await f.SeedLibrarySkillAsync(w.Org, "foreign-steps", "1. Here.", sharedAgents: [SkillWorld.Agent]);
        var ownChange = (await f.AllSkillVersionsAsync(own.Id)).Single().Id;
        (await SendAsync(act, w.Admin, own, ownChange)).Status.ShouldBe(act == Act.Share ? 200 : 204);
    }

    /// <summary>
    /// Member A's private-room skill is not there for the org's admin, who is not in A's private room, nor for member B: the fixed 404
    /// on every act, never a 403. Being an admin does not show anyone a room they are not in. Control: A may act on it.
    /// </summary>
    [Theory]
    [InlineData(Act.Share)]
    [InlineData(Act.Undo)]
    [InlineData(Act.Delete)]
    public async Task a_private_rooms_skill_is_not_there_for_the_admin_or_another_member(Act act)
    {
        var w = await f.SkillWorldAsync();
        var mine = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.PrivateA), "my-steps", "1. Mine.", privateTo: w.MemberA);
        var change = (await f.AllSkillVersionsAsync(mine.Id)).Single().Id;
        var before = await WorldAsync();

        var admin = await SendAsync(act, w.Admin, mine, change);
        (admin.Status, admin.Body).ShouldBe((404, ProblemBodies.NotFound), "the admin is not in A's private room");
        var other = await SendAsync(act, w.MemberB, mine, change);
        (other.Status, other.Body).ShouldBe((404, ProblemBodies.NotFound), "B is not in A's private room");
        (await WorldAsync()).ShouldBe(before, "a refusal changes nothing");

        (await SendAsync(act, w.MemberA, mine, change)).Status.ShouldBe(act == Act.Share ? 200 : 204, "control: A may");
    }
}
