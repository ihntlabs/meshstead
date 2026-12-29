using Meshstead.Orgs;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class SetupTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task setup_creates_org_admin_and_invite()
    {
        await f.Host.Scenario(s => { s.Get.Url("/api/setup/status"); s.ContentShouldContain("\"needsSetup\":true"); });

        var setup = await f.SetupOrgAsync("Jeff", "Johnsons");

        await using var q = f.Query();
        var org = (await q.Query<Organization>().ToListAsync()).ShouldHaveSingleItem();
        org.Name.ShouldBe("Johnsons");

        var admin = await q.LoadAsync<Person>(setup.PersonId);
        admin.ShouldNotBeNull();
        admin.DisplayName.ShouldBe("Jeff");
        admin.Role.ShouldBe(OrgRole.Admin);
        admin.OrgId.ShouldBe(org.Id);
        admin.HasLogin.ShouldBeFalse();

        (await q.LoadAsync<Invite>(setup.InviteCode)).ShouldBeNull();
        var invite = await q.LoadAsync<Invite>(Invite.HashCode(setup.InviteCode));
        invite.ShouldNotBeNull();
        invite.PersonId.ShouldBe(setup.PersonId);
        invite.UsedAt.ShouldBeNull();

        await f.Host.Scenario(s => { s.Get.Url("/api/setup/status"); s.ContentShouldContain("\"needsSetup\":false"); });
    }

    [Fact]
    public async Task setup_rejects_wrong_token()
    {
        await f.Host.Scenario(s =>
        {
            s.Post.Json(new { token = "not-the-token", orgName = "X", adminDisplayName = "Mallory" }).ToUrl("/api/setup");
            s.StatusCodeShouldBe(403);
        });
        await using var q = f.Query();
        (await q.Query<Organization>().AnyAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task setup_is_one_time()
    {
        await f.SetupOrgAsync();
        await f.Host.Scenario(s =>
        {
            s.Post.Json(new { token = MeshsteadFixture.SetupToken, orgName = "Second", adminDisplayName = "Mallory" }).ToUrl("/api/setup");
            s.StatusCodeShouldBe(409);
        });
        await using var q = f.Query();
        (await q.Query<Organization>().CountAsync()).ShouldBe(1);
    }
}
