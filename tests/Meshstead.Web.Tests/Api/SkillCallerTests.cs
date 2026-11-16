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
/// may see and not act on the fixed RFC 403 body (owner's default 1), and a refusal changes nothing.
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
    /// For each act: a guest outside the shared room asks about the room's skill (hidden from them: 404); member A, in the room, asks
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
        var agentsOwn = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "shared-steps", "1. Ship.");
        var target = act == Act.Share ? roomsSkill : agentsOwn;
        var roomsChange = (await f.AllSkillVersionsAsync(roomsSkill.Id)).Single().Id;
        var targetChange = (await f.AllSkillVersionsAsync(target.Id)).Single().Id;
        var before = await WorldAsync();

        var outsider = await SendAsync(act, w.Guest, roomsSkill, roomsChange);
        (outsider.Status, outsider.Body).ShouldBe((404, ProblemBodies.NotFound), "the guest is not in the shared room: its skill is not there for them");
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
                skills.Count(s => s.Reach == "agent").ShouldBe(2, "the share made the agent's own skill of the room's skill's name");
                skills.Single(s => s.Id == roomsSkill.Id).SharedVersion.ShouldBe(1);
                break;
            case Act.Undo:
                skills.Single(s => s.Id == agentsOwn.Id).DeletedAt.ShouldNotBeNull("undoing the first version of the agent's own skill removes it");
                break;
            default:
                skills.ShouldNotContain(s => s.Id == agentsOwn.Id, "erased for good");
                break;
        }
    }
}
