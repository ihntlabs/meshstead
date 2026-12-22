using Marten;
using Meshstead.Orgs;
using Meshstead.Web.Auth;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class MyProfileTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task member_can_read_and_update_their_own_profile_without_affecting_others()
    {
        var admin = (await f.SetupOrgAsync("Jeff")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Amanda")).PersonId;

        var initialRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Get.Url("/api/me/profile");
            s.StatusCodeShouldBe(200);
        });
        var initial = (await initialRes.ReadAsJsonAsync<MyProfileResponse>()).ShouldNotBeNull();
        initial.DisplayName.ShouldBe("Amanda");
        initial.TimeZone.ShouldBe("America/New_York");
        initial.Location.ShouldBeNull();
        initial.Units.ShouldBe(UnitPreference.Auto);
        initial.About.ShouldBeNull();

        var putRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Put.Json(new
            {
                displayName = "  Amanda J.  ",
                timeZone = "America/Chicago",
                location = "  Oneida, TN 37766  ",
                units = "Imperial",
                about = "  Prefer °F and concise replies.\r\nUse bullets.  ",
            }).ToUrl("/api/me/profile");
            s.StatusCodeShouldBe(200);
        });
        var saved = (await putRes.ReadAsJsonAsync<MyProfileResponse>()).ShouldNotBeNull();
        saved.DisplayName.ShouldBe("Amanda J.");
        saved.TimeZone.ShouldBe("America/Chicago");
        saved.Location.ShouldBe("Oneida, TN 37766");
        saved.Units.ShouldBe(UnitPreference.Imperial);
        saved.About.ShouldBe("Prefer °F and concise replies.\nUse bullets.");

        // /api/me reflects the updated display name too.
        var meRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Get.Url("/api/me");
            s.StatusCodeShouldBe(200);
        });
        var me = (await meRes.ReadAsJsonAsync<MeResponse>()).ShouldNotBeNull();
        me.DisplayName.ShouldBe("Amanda J.");
        me.AppVersion.ShouldNotBeNullOrWhiteSpace();

        // Admin's profile is untouched, and blank optional fields normalize to null.
        var adminProfileRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/me/profile");
            s.StatusCodeShouldBe(200);
        });
        var adminProfile = (await adminProfileRes.ReadAsJsonAsync<MyProfileResponse>()).ShouldNotBeNull();
        adminProfile.DisplayName.ShouldBe("Jeff");
        adminProfile.Location.ShouldBeNull();
        adminProfile.Units.ShouldBe(UnitPreference.Auto);
        adminProfile.About.ShouldBeNull();

        var clearedRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Put.Json(new
            {
                displayName = "Amanda",
                timeZone = "America/New_York",
                location = "   ",
                units = "Auto",
                about = "  \n ",
            }).ToUrl("/api/me/profile");
            s.StatusCodeShouldBe(200);
        });
        var cleared = (await clearedRes.ReadAsJsonAsync<MyProfileResponse>()).ShouldNotBeNull();
        cleared.Location.ShouldBeNull();
        cleared.About.ShouldBeNull();
        cleared.Units.ShouldBe(UnitPreference.Auto);
    }

    [Theory]
    [InlineData("", "America/New_York", null, null)]
    [InlineData("Jeff", "Mars/Olympus", null, null)]
    [InlineData("Jeff", "America/New_York", "overlong-location", null)]
    [InlineData("Jeff", "America/New_York", null, "overlong-about")]
    public async Task invalid_profile_inputs_return_400(string displayName, string timeZone, string? locationTag, string? aboutTag)
    {
        var admin = (await f.SetupOrgAsync("Jeff")).PersonId;
        var location = locationTag is null ? null : new string('x', Person.MaxLocationLength + 1);
        var about = aboutTag is null ? null : new string('a', Person.MaxAboutLength + 1);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                displayName,
                timeZone,
                location,
                units = "Auto",
                about,
            }).ToUrl("/api/me/profile");
            s.StatusCodeShouldBe(400);
        });
    }
}
