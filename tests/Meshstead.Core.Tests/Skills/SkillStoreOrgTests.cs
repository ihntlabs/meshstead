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
    public void share_room_to_library_creates_library_skill_and_checks_expected_target_version()
    {
        var source = InRoom(Shared);
        source.Version = 2;
        source.CurrentVersion = Guid.NewGuid();
        source.Description = "Deploy checks";
        var sourceCurrent = VersionOf(source, "run checks");
        var agents = new[] { AgentDef(Helper.Value), AgentDef(OtherAgent.Value) };
        var target = new SkillActTarget(source, null, SharedRoom(Shared, Member.Value, Member, Admin), Snapshot(), agents);

        // Non-null expectedTargetVersion when no library holder exists -> 409 Conflict.
        var (badExpectedAnswer, _) = SkillStore.Share(
            target,
            new SkillActReads(sourceCurrent, null, null, null, 0),
            shownVersion: 2,
            AdminPerson,
            Now,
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
            expectedTargetVersion: null,
            allAgents: false,
            sharedAgents: ["non-existent"]);
        badAgentAnswer.Result.ShouldBe(SkillActResult.Invalid);

        // Non-admin trying to share to allAgents or another agent -> Forbidden.
        var (memberAllAgentsAnswer, _) = SkillStore.Share(
            target,
            new SkillActReads(sourceCurrent, null, null, null, 0),
            shownVersion: 2,
            PersonOf(Member, OrgRole.Member),
            Now,
            expectedTargetVersion: null,
            allAgents: true);
        memberAllAgentsAnswer.Result.ShouldBe(SkillActResult.Forbidden);

        var (memberOtherAgentAnswer, _) = SkillStore.Share(
            target,
            new SkillActReads(sourceCurrent, null, null, null, 0),
            shownVersion: 2,
            PersonOf(Member, OrgRole.Member),
            Now,
            expectedTargetVersion: null,
            allAgents: false,
            sharedAgents: [OtherAgent.Value]);
        memberOtherAgentAnswer.Result.ShouldBe(SkillActResult.Forbidden);

        // Valid new library share: creates library skill with Agent == "", keeps source intact.
        var (okAnswer, okWrite) = SkillStore.Share(
            target,
            new SkillActReads(sourceCurrent, null, null, null, 0),
            shownVersion: 2,
            AdminPerson,
            Now,
            expectedTargetVersion: null,
            allAgents: false,
            sharedAgents: [Helper.Value, OtherAgent.Value, Helper.Value]);

        okAnswer.Result.ShouldBe(SkillActResult.Done);
        okWrite.ShouldNotBeNull();
        okWrite.IsNew.ShouldBeTrue();
        okWrite.Head.ShouldNotBeNull();
        okWrite.Head.Agent.ShouldBe("");
        okWrite.Head.Reach.ShouldBe("library");
        okWrite.Head.AllAgents.ShouldBeFalse();
        okWrite.Head.SharedAgents.ShouldBe([Helper.Value, OtherAgent.Value]);
        okWrite.Source.ShouldBeSameAs(source);
        okWrite.Source!.SharedVersion.ShouldBe(2);
        okWrite.Source.DeletedAt.ShouldBeNull("share is non-destructive");

        // Replacing an existing multi-agent library skill as non-admin -> Forbidden.
        var holder = okWrite.Head;
        var holderCurrent = okWrite.Version!;
        var (memberOverwriteAnswer, _) = SkillStore.Share(
            target,
            new SkillActReads(sourceCurrent, null, holder, holderCurrent, 0),
            shownVersion: 2,
            PersonOf(Member, OrgRole.Member),
            Now,
            expectedTargetVersion: holder.Version);
        memberOverwriteAnswer.Result.ShouldBe(SkillActResult.Forbidden);

        // Replacing an existing library skill with stale expectedTargetVersion -> 409 Conflict.
        var (staleTargetAnswer, _) = SkillStore.Share(
            target,
            new SkillActReads(sourceCurrent, null, holder, holderCurrent, 0),
            shownVersion: 2,
            AdminPerson,
            Now,
            expectedTargetVersion: 99,
            allAgents: true);
        staleTargetAnswer.Result.ShouldBe(SkillActResult.Conflict);

        // Matching expectedTargetVersion updates assignment & increments SharingRevision.
        var (replaceAnswer, replaceWrite) = SkillStore.Share(
            target,
            new SkillActReads(sourceCurrent, null, holder, holderCurrent, 0),
            shownVersion: 2,
            AdminPerson,
            Now,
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
        var libSkill = LibrarySkill(allAgents: false, Helper.Value);
        libSkill.SharingRevision = 3;
        var agents = new[] { AgentDef(Helper.Value), AgentDef(OtherAgent.Value) };
        var target = new SkillActTarget(libSkill, null, null, Snapshot(), agents);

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
    public void import_library_scope_creates_library_skill_with_empty_agent_sentinel()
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
            explicitAssignment: true,
            allAgents: false,
            sharedAgents: [Helper.Value]);

        answer.Result.ShouldBe(SkillActResult.Done);
        write.ShouldNotBeNull();
        write.IsNew.ShouldBeTrue();
        write.Head!.Agent.ShouldBe("");
        write.Head.Reach.ShouldBe("library");
        write.Head.AllAgents.ShouldBeFalse();
        write.Head.SharedAgents.ShouldBe([Helper.Value]);
        write.Version!.Agent.ShouldBe("");
        write.Version.Reach.ShouldBe("library");
    }
}
