using System.Text;
using Meshstead.Apps;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Shouldly;

namespace Meshstead.Core.Tests.Apps;

public class AppAccessTests
{
    private static readonly OrgId OrgA = new(Guid.NewGuid());
    private static readonly OrgId OrgB = new(Guid.NewGuid());
    private static readonly PersonId Admin = new(Guid.NewGuid());
    private static readonly PersonId Owner = new(Guid.NewGuid());
    private static readonly PersonId GroupMember = new(Guid.NewGuid());
    private static readonly PersonId GroupManager = new(Guid.NewGuid());
    private static readonly PersonId Outsider = new(Guid.NewGuid());
    private static readonly PersonId Unknown = new(Guid.NewGuid());
    private static readonly Guid GroupA = Guid.NewGuid();
    private static readonly Guid GroupB = Guid.NewGuid();

    private static OrgSnapshot BuildOrg() => new(
        OrgA,
        new Dictionary<PersonId, OrgRole>
        {
            [Admin] = OrgRole.Admin,
            [Owner] = OrgRole.Member,
            [GroupMember] = OrgRole.Member,
            [GroupManager] = OrgRole.Member,
            [Outsider] = OrgRole.Member,
        },
        new Dictionary<RoomId, IReadOnlySet<PersonId>>(),
        GroupMembers: new Dictionary<Guid, IReadOnlySet<PersonId>>
        {
            [GroupA] = new HashSet<PersonId> { GroupMember, Owner },
            [GroupB] = new HashSet<PersonId> { Outsider },
        },
        GroupManagers: new Dictionary<Guid, IReadOnlySet<PersonId>>
        {
            [GroupA] = new HashSet<PersonId> { GroupManager },
            [GroupB] = new HashSet<PersonId>(),
        });

    private static MeshsteadApp MakeApp(AppScopeKind scope, OrgId? org = null, PersonId? owner = null, List<Guid>? groups = null) => new()
    {
        Id = Guid.NewGuid(),
        OrgId = (org ?? OrgA).Value,
        Slug = "garden-tracker",
        Name = "Garden Tracker",
        ScopeKind = scope,
        OwnerPersonId = (owner ?? Owner).Value,
        GroupIds = groups ?? [],
    };

    private sealed class FakeKnownSecrets(IReadOnlyList<string> values, bool fail = false) : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) =>
            fail ? Task.FromException<IReadOnlyList<string>>(new InvalidOperationException("boom")) : Task.FromResult(values);
    }

    [Fact]
    public void slug_and_icon_and_key_helpers_validate_and_normalize()
    {
        MeshsteadApp.IsValidSlug("garden-tracker").ShouldBeTrue();
        MeshsteadApp.IsValidSlug("a1").ShouldBeTrue();
        MeshsteadApp.IsValidSlug("a").ShouldBeFalse();
        MeshsteadApp.IsValidSlug("-bad").ShouldBeFalse();
        MeshsteadApp.IsValidSlug("BadSlug").ShouldBeFalse();
        MeshsteadApp.IsValidSlug(new string('a', 49)).ShouldBeFalse();

        MeshsteadApp.NormalizeSlug("  My Cool App!! ").ShouldBe("my-cool-app");
        MeshsteadApp.NormalizeSlug(new string('x', 60)).Length.ShouldBe(48);

        MeshsteadApp.NormalizeIcon("sprout").ShouldBe("sprout");
        MeshsteadApp.NormalizeIcon("  CALENDAR ").ShouldBe("calendar");
        MeshsteadApp.NormalizeIcon("nonexistent").ShouldBe("layout-grid");
        MeshsteadApp.NormalizeIcon(null).ShouldBe("layout-grid");

        AppStateDocument.IsValidKey("beds.row_1:count-a").ShouldBeTrue();
        AppStateDocument.IsValidKey("").ShouldBeFalse();
        AppStateDocument.IsValidKey("bad key").ShouldBeFalse();
        AppStateDocument.IsValidKey("bad/key").ShouldBeFalse();
        AppStateDocument.IsValidKey(new string('k', 65)).ShouldBeFalse();
    }

    [Fact]
    public void personal_app_is_strictly_owner_only()
    {
        var org = BuildOrg();
        var app = MakeApp(AppScopeKind.Personal);

        AppAccess.CanRead(app, Owner, org).ShouldBeTrue();
        AppAccess.CanWriteData(app, Owner, org).ShouldBeTrue();
        AppAccess.CanManage(app, Owner, org).ShouldBeTrue();

        AppAccess.CanRead(app, Admin, org).ShouldBeFalse();
        AppAccess.CanManage(app, Admin, org).ShouldBeFalse();
        AppAccess.CanRead(app, GroupMember, org).ShouldBeFalse();
        AppAccess.CanRead(app, Outsider, org).ShouldBeFalse();
        AppAccess.CanRead(app, Unknown, org).ShouldBeFalse();
    }

    [Fact]
    public void group_app_allows_members_managers_and_admins_and_fails_closed()
    {
        var org = BuildOrg();
        var app = MakeApp(AppScopeKind.Group, groups: [GroupA]);

        AppAccess.CanRead(app, Owner, org).ShouldBeTrue();
        AppAccess.CanRead(app, GroupMember, org).ShouldBeTrue();
        AppAccess.CanRead(app, GroupManager, org).ShouldBeTrue();
        AppAccess.CanRead(app, Admin, org).ShouldBeTrue();
        AppAccess.CanRead(app, Outsider, org).ShouldBeFalse();
        AppAccess.CanRead(app, Unknown, org).ShouldBeFalse();

        AppAccess.CanWriteData(app, Owner, org).ShouldBeTrue();
        AppAccess.CanWriteData(app, GroupManager, org).ShouldBeTrue();
        AppAccess.CanWriteData(app, Admin, org).ShouldBeTrue();
        AppAccess.CanWriteData(app, GroupMember, org).ShouldBeFalse();
        AppAccess.CanWriteData(app, Outsider, org).ShouldBeFalse();

        AppAccess.CanManage(app, Owner, org).ShouldBeTrue();
        AppAccess.CanManage(app, GroupManager, org).ShouldBeTrue();
        AppAccess.CanManage(app, Admin, org).ShouldBeTrue();
        AppAccess.CanManage(app, GroupMember, org).ShouldBeFalse();
        AppAccess.CanManage(app, Outsider, org).ShouldBeFalse();
    }

    [Fact]
    public void org_app_is_readable_by_all_members_and_managed_by_owner_or_admin()
    {
        var org = BuildOrg();
        var app = MakeApp(AppScopeKind.Org);

        AppAccess.CanRead(app, Outsider, org).ShouldBeTrue();
        AppAccess.CanWriteData(app, Outsider, org).ShouldBeFalse();
        AppAccess.CanWriteData(app, Owner, org).ShouldBeTrue();
        AppAccess.CanWriteData(app, Admin, org).ShouldBeTrue();
        AppAccess.CanRead(app, Unknown, org).ShouldBeFalse();

        AppAccess.CanManage(app, Owner, org).ShouldBeTrue();
        AppAccess.CanManage(app, Admin, org).ShouldBeTrue();
        AppAccess.CanManage(app, Outsider, org).ShouldBeFalse();

        // Cross-org always denied
        var otherOrgApp = MakeApp(AppScopeKind.Org, org: OrgB);
        AppAccess.CanRead(otherOrgApp, Admin, org).ShouldBeFalse();
        AppAccess.CanManage(otherOrgApp, Admin, org).ShouldBeFalse();
    }

    [Fact]
    public void can_set_scope_enforces_group_membership_and_existence()
    {
        var org = BuildOrg();
        var fakeGroup = Guid.NewGuid();

        AppAccess.CanSetScope(AppScopeKind.Personal, [], Outsider, org).ShouldBeTrue();
        AppAccess.CanSetScope(AppScopeKind.Org, [], Outsider, org).ShouldBeTrue();
        AppAccess.CanSetScope(AppScopeKind.Org, [], Unknown, org).ShouldBeFalse();

        AppAccess.CanSetScope(AppScopeKind.Group, [], Admin, org).ShouldBeFalse();
        AppAccess.CanSetScope(AppScopeKind.Group, [fakeGroup], Admin, org).ShouldBeFalse();
        AppAccess.CanSetScope(AppScopeKind.Group, [GroupA], Owner, org).ShouldBeTrue();
        AppAccess.CanSetScope(AppScopeKind.Group, [GroupA], GroupManager, org).ShouldBeTrue();
        AppAccess.CanSetScope(AppScopeKind.Group, [GroupA], Admin, org).ShouldBeTrue();
        AppAccess.CanSetScope(AppScopeKind.Group, [GroupA], Outsider, org).ShouldBeFalse();
        AppAccess.CanSetScope(AppScopeKind.Group, [GroupA, GroupB], Owner, org).ShouldBeFalse();
        AppAccess.CanSetScope(AppScopeKind.Group, [GroupA, GroupB], Admin, org).ShouldBeTrue();
    }

    [Fact]
    public void usable_in_turn_requires_every_audience_member_to_have_read_access()
    {
        var org = BuildOrg();
        var orgApp = MakeApp(AppScopeKind.Org);
        var groupApp = MakeApp(AppScopeKind.Group, groups: [GroupA]);
        var turnShared = new TurnContext(
            OrgA,
            new RoomId(Guid.NewGuid()),
            new ThreadId(Guid.NewGuid()),
            Owner,
            new HashSet<PersonId> { Owner, GroupMember },
            new AgentId("jules"),
            null,
            [],
            new TurnId(Guid.NewGuid()));
        var turnMixed = turnShared with { Audience = new HashSet<PersonId> { Owner, Outsider } };
        var turnEmpty = turnShared with { Audience = new HashSet<PersonId>() };

        AppAccess.UsableInTurn(orgApp, turnMixed, org).ShouldBeTrue();
        AppAccess.UsableInTurn(groupApp, turnShared, org).ShouldBeTrue();
        AppAccess.UsableInTurn(groupApp, turnMixed, org).ShouldBeFalse();
        AppAccess.UsableInTurn(orgApp, turnEmpty, org).ShouldBeFalse();
    }

    [Fact]
    public async Task html_validator_enforces_limits_utf8_nul_and_secret_scrubbing()
    {
        AppHtmlValidator.Validate("").IsValid.ShouldBeFalse();
        AppHtmlValidator.Validate("   ").IsValid.ShouldBeFalse();
        AppHtmlValidator.Validate("<h1>hi\0</h1>").IsValid.ShouldBeFalse();
        AppHtmlValidator.Validate(new byte[] { 0xFF, 0xFE }).IsValid.ShouldBeFalse();
        AppHtmlValidator.Validate(new byte[AppBundleLimits.MaxBundleBytes + 1]).IsValid.ShouldBeFalse();

        var ok = AppHtmlValidator.Validate("<!doctype html><html><body>Hi</body></html>");
        ok.IsValid.ShouldBeTrue();
        ok.Sha256!.Length.ShouldBe(64);
        ok.Bytes!.Length.ShouldBe(Encoding.UTF8.GetByteCount(ok.Html!));

        const string secret = "super-secret-token-123456";
        var scrubbed = await AppHtmlValidator.ValidateAndScrubAsync(
            $"<script>const k = '{secret}';</script>",
            [new FakeKnownSecrets([secret])],
            CancellationToken.None);
        scrubbed.IsValid.ShouldBeTrue();
        scrubbed.SecretsScrubbed.ShouldBeGreaterThan(0);
        scrubbed.Html!.ShouldNotContain(secret);
        scrubbed.Html!.ShouldContain(SecretForms.Removed);

        var failed = await AppHtmlValidator.ValidateAndScrubAsync(
            "<h1>Hello</h1>",
            [new FakeKnownSecrets([], fail: true)],
            CancellationToken.None);
        failed.IsValid.ShouldBeFalse();
    }

    [Fact]
    public void trim_versions_keeps_last_ten_newest_versions()
    {
        var versions = Enumerable.Range(1, 13)
            .Select(v => new AppVersionRecord { Version = v, ArtifactId = "0123456789abcdef0123456789abcdef" })
            .ToList();

        MeshsteadApp.TrimVersions(versions);

        versions.Count.ShouldBe(AppBundleLimits.MaxVersionsKept);
        versions.Select(v => v.Version).ShouldBe([4, 5, 6, 7, 8, 9, 10, 11, 12, 13]);
    }

    [Fact]
    public void viewers_can_edit_data_defaults_false_and_grants_writes_only_to_readers_when_enabled()
    {
        var org = BuildOrg();
        var groupApp = MakeApp(AppScopeKind.Group, groups: [GroupA]);
        var orgApp = MakeApp(AppScopeKind.Org);

        groupApp.ViewersCanEditData.ShouldBeFalse();
        orgApp.ViewersCanEditData.ShouldBeFalse();

        // Fail-closed default: managers can write, plain viewers cannot.
        AppAccess.CanWriteData(groupApp, Owner, org).ShouldBeTrue();
        AppAccess.CanWriteData(groupApp, Admin, org).ShouldBeTrue();
        AppAccess.CanWriteData(groupApp, GroupManager, org).ShouldBeTrue();
        AppAccess.CanWriteData(groupApp, GroupMember, org).ShouldBeFalse();
        AppAccess.CanWriteData(groupApp, Outsider, org).ShouldBeFalse();
        AppAccess.CanWriteData(orgApp, Outsider, org).ShouldBeFalse();

        // Opt-in enables writes for readers without granting access to non-readers or unknown callers.
        groupApp.ViewersCanEditData = true;
        orgApp.ViewersCanEditData = true;

        AppAccess.CanWriteData(groupApp, GroupMember, org).ShouldBeTrue();
        AppAccess.CanWriteData(groupApp, Outsider, org).ShouldBeFalse();
        AppAccess.CanWriteData(groupApp, Unknown, org).ShouldBeFalse();

        AppAccess.CanWriteData(orgApp, Outsider, org).ShouldBeTrue();
        AppAccess.CanWriteData(orgApp, Unknown, org).ShouldBeFalse();

        // Cross-org remains denied even when ViewersCanEditData is true.
        var otherOrgApp = MakeApp(AppScopeKind.Org, org: OrgB);
        otherOrgApp.ViewersCanEditData = true;
        AppAccess.CanWriteData(otherOrgApp, Admin, org).ShouldBeFalse();
    }

    [Fact]
    public void owner_can_read_group_app_even_if_removed_from_group()
    {
        var org = BuildOrg();
        var missingGroupId = Guid.NewGuid();
        var app = MakeApp(AppScopeKind.Group, groups: [missingGroupId]);

        AppAccess.CanRead(app, Owner, org).ShouldBeTrue();
        AppAccess.CanWriteData(app, Owner, org).ShouldBeTrue();
        AppAccess.CanRead(app, Outsider, org).ShouldBeFalse();
    }
}
