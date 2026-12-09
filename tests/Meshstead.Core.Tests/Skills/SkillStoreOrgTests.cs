using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Skills;
using static Meshstead.Core.Tests.Skills.SkillTestWorld;

namespace Meshstead.Core.Tests.Skills;

public class SkillStoreOrgTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    private static Person AdminPerson => PersonOf(Admin, OrgRole.Admin);

    private static SkillVersion VersionOf(Skill skill, string body = "step 1") => new()
    {
        Id = skill.CurrentVersion,
        SkillId = skill.Id,
        OrgId = skill.OrgId,
        Agent = skill.Agent,
        Reach = skill.Reach,
        Number = skill.Version,
        Kind = SkillChangeKind.Created,
        By = SkillAuthor.Person,
        Person = Admin.Value,
        At = Now,
        Name = skill.Name,
        Description = skill.Description,
        Body = body,
        Files = [],
    };

    [Fact]
    public void share_agent_to_org_creates_org_skill_and_checks_expected_target_version()
    {
        var source = Own();
        source.Version = 2;
        source.CurrentVersion = Guid.NewGuid();
        source.Description = "Deploy checks";
        var sourceCurrent = VersionOf(source, "run checks");
        var agents = new[] { AgentDef(Helper.Value), AgentDef(OtherAgent.Value) };
        var target = new SkillActTarget(source, null, null, Snapshot(), agents);

        // Non-null expectedTargetVersion when no org holder exists -> 409 Conflict.
        var (badExpectedAnswer, _) = SkillStore.Share(
            target,
            new SkillActReads(sourceCurrent, null, null, null, 0),
            shownVersion: 2,
            AdminPerson,
            Now,
            targetReach: SkillReachKind.Org,
            expectedTargetVersion: 1,
            allAgents: false,
            sharedAgents: [Helper.Value]);
        badExpectedAnswer.Result.ShouldBe(SkillActResult.Conflict);

        // Unknown agent -> Invalid.
        var (badAgentAnswer, _) = SkillStore.Share(
            target,
            new SkillActReads(sourceCurrent, null, null, null, 0),
            shownVersion: 2,
            AdminPerson,
            Now,
            targetReach: SkillReachKind.Org,
            expectedTargetVersion: null,
            allAgents: false,
            sharedAgents: ["non-existent"]);
        badAgentAnswer.Result.ShouldBe(SkillActResult.Invalid);

        // Valid new org share: creates org skill with Agent == "", keeps source intact.
        var (okAnswer, okWrite) = SkillStore.Share(
            target,
            new SkillActReads(sourceCurrent, null, null, null, 0),
            shownVersion: 2,
            AdminPerson,
            Now,
            targetReach: SkillReachKind.Org,
            expectedTargetVersion: null,
            allAgents: false,
            sharedAgents: [Helper.Value, OtherAgent.Value, Helper.Value]);

        okAnswer.Result.ShouldBe(SkillActResult.Done);
        okWrite.ShouldNotBeNull();
        okWrite.IsNew.ShouldBeTrue();
        okWrite.Head.ShouldNotBeNull();
        okWrite.Head.Agent.ShouldBe("");
        okWrite.Head.Reach.ShouldBe("org");
        okWrite.Head.AllAgents.ShouldBeFalse();
        okWrite.Head.SharedAgents.ShouldBe([Helper.Value, OtherAgent.Value]);
        okWrite.Source.ShouldBeSameAs(source);
        okWrite.Source!.SharedVersion.ShouldBe(2);
        okWrite.Source.DeletedAt.ShouldBeNull("share is non-destructive");

        // Replacing an existing org skill requires matching expectedTargetVersion.
        var holder = okWrite.Head;
        var holderCurrent = okWrite.Version!;
        var (staleTargetAnswer, _) = SkillStore.Share(
            target,
            new SkillActReads(sourceCurrent, null, holder, holderCurrent, 0),
            shownVersion: 2,
            AdminPerson,
            Now,
            targetReach: SkillReachKind.Org,
            expectedTargetVersion: null,
            allAgents: true);
        staleTargetAnswer.Result.ShouldBe(SkillActResult.Conflict);

        // Matching expectedTargetVersion updates assignment & increments SharingRevision.
        var (replaceAnswer, replaceWrite) = SkillStore.Share(
            target,
            new SkillActReads(sourceCurrent, null, holder, holderCurrent, 0),
            shownVersion: 2,
            AdminPerson,
            Now,
            targetReach: SkillReachKind.Org,
            expectedTargetVersion: holder.Version,
            allAgents: true);
        replaceAnswer.Result.ShouldBe(SkillActResult.Done);
        replaceWrite!.Head!.AllAgents.ShouldBeTrue();
        replaceWrite.Head.SharedAgents.ShouldBeEmpty();
        replaceWrite.Head.SharingRevision.ShouldBe(1);
    }

    [Fact]
    public void update_sharing_checks_revision_and_validates_org_agents()
    {
        var orgSkill = OrgSkill(allAgents: false, Helper.Value);
        orgSkill.SharingRevision = 3;
        var agents = new[] { AgentDef(Helper.Value), AgentDef(OtherAgent.Value) };
        var target = new SkillActTarget(orgSkill, null, null, Snapshot(), agents);

        // Stale revision -> Conflict.
        var (conflict, _) = SkillStore.UpdateSharing(target, expectedSharingRevision: 2, allAgents: true, [], Now);
        conflict.Result.ShouldBe(SkillActResult.Conflict);

        // Unknown agent -> Invalid.
        var (invalid, _) = SkillStore.UpdateSharing(target, expectedSharingRevision: 3, allAgents: false, ["stranger-agent"], Now);
        invalid.Result.ShouldBe(SkillActResult.Invalid);

        // Valid update increments SharingRevision.
        var (done, write) = SkillStore.UpdateSharing(target, expectedSharingRevision: 3, allAgents: false, [OtherAgent.Value], Now);
        done.Result.ShouldBe(SkillActResult.Done);
        write!.Head!.AllAgents.ShouldBeFalse();
        write.Head.SharedAgents.ShouldBe([OtherAgent.Value]);
        write.Head.SharingRevision.ShouldBe(4);
    }

    [Fact]
    public void import_org_scope_creates_org_skill_with_empty_agent_sentinel()
    {
        var agents = new[] { AgentDef(Helper.Value), AgentDef(OtherAgent.Value) };
        var target = new SkillActTarget(null, null, null, Snapshot(), agents);
        var pack = new SkillPack("org-playbook", "Shared playbook", "# Steps\nDo the thing.", [], []);

        var (answer, write) = SkillStore.Import(
            new AgentId("ignored"),
            target,
            SkillActReads.None,
            pack,
            AdminPerson,
            Now,
            isOrgScope: true,
            allAgents: false,
            sharedAgents: [Helper.Value]);

        answer.Result.ShouldBe(SkillActResult.Done);
        write.ShouldNotBeNull();
        write.IsNew.ShouldBeTrue();
        write.Head!.Agent.ShouldBe("");
        write.Head.Reach.ShouldBe("org");
        write.Head.AllAgents.ShouldBeFalse();
        write.Head.SharedAgents.ShouldBe([Helper.Value]);
        write.Version!.Agent.ShouldBe("");
        write.Version.Reach.ShouldBe("org");
    }
}
