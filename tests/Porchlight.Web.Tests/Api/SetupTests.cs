using Porchlight.Circles;

namespace Porchlight.Web.Tests.Api;

[Collection("porchlight")]
public class SetupTests(PorchlightFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task setup_creates_circle_admin_and_invite()
    {
        await f.Host.Scenario(s => { s.Get.Url("/api/setup/status"); s.ContentShouldContain("\"needsSetup\":true"); });

        var setup = await f.SetupCircleAsync("Jeff", "Johnsons");

        await using var q = f.Query();
        var circle = (await q.Query<Circle>().ToListAsync()).ShouldHaveSingleItem();
        circle.Name.ShouldBe("Johnsons");
        circle.Preset.ShouldBe(VisibilityPreset.Open);

        var admin = await q.LoadAsync<Person>(setup.PersonId);
        admin.ShouldNotBeNull();
        admin.DisplayName.ShouldBe("Jeff");
        admin.Role.ShouldBe(CircleRole.Admin);
        admin.CircleId.ShouldBe(circle.Id);
        admin.HasLogin.ShouldBeFalse();

        var invite = await q.LoadAsync<Invite>(setup.InviteCode);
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
            s.Post.Json(new { token = "not-the-token", circleName = "X", adminDisplayName = "Mallory" }).ToUrl("/api/setup");
            s.StatusCodeShouldBe(403);
        });
        await using var q = f.Query();
        (await q.Query<Circle>().AnyAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task setup_is_one_time()
    {
        await f.SetupCircleAsync();
        await f.Host.Scenario(s =>
        {
            s.Post.Json(new { token = PorchlightFixture.SetupToken, circleName = "Second", adminDisplayName = "Mallory" }).ToUrl("/api/setup");
            s.StatusCodeShouldBe(409);
        });
        await using var q = f.Query();
        (await q.Query<Circle>().CountAsync()).ShouldBe(1);
    }
}
