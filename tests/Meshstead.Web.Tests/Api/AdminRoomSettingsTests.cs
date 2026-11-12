using System.Text.Json;

namespace Meshstead.Web.Tests.Api;

/// <summary>The org's shared-room settings: off until an admin turns them on, and only an admin reads or changes them.</summary>
[Collection("meshstead")]
public class AdminRoomSettingsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Url = "/api/admin/room-settings";

    private async Task<bool> GuestsSeeEarlierFilesAsync(Guid admin)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(admin); s.Get.Url(Url); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.GetProperty("guestsSeeEarlierFiles").GetBoolean();
    }

    [Fact]
    public async Task guests_seeing_earlier_files_is_off_until_an_admin_turns_it_on()
    {
        var fam = await f.FamilyAsync();
        var owner = fam.Jeff;
        (await GuestsSeeEarlierFilesAsync(owner)).ShouldBeFalse();

        await f.SetGuestsSeeEarlierFilesAsync(owner, true);
        (await GuestsSeeEarlierFilesAsync(owner)).ShouldBeTrue();

        await f.SetGuestsSeeEarlierFilesAsync(owner, false);
        (await GuestsSeeEarlierFilesAsync(owner)).ShouldBeFalse();
    }

    [Fact]
    public async Task a_member_can_neither_read_nor_change_it()
    {
        var fam = await f.FamilyAsync();
        var (owner, member) = (fam.Jeff, fam.Amanda);

        await f.Host.Scenario(s => { s.AsPerson(member); s.Get.Url(Url); s.StatusCodeShouldBe(403); });
        await f.Host.Scenario(s => { s.AsPerson(member); s.Put.Json(new { guestsSeeEarlierFiles = true }).ToUrl(Url); s.StatusCodeShouldBe(403); });

        (await GuestsSeeEarlierFilesAsync(owner)).ShouldBeFalse(); // control: the admin reads it, unchanged
    }
}
