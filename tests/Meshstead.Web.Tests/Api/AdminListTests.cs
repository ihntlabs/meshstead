using System.Text.Json;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class AdminListTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task admin_lists_every_shared_room_including_ones_they_are_not_in()
    {
        var fam = await f.FamilyAsync();
        var kidsRoom = await f.CreateSharedRoomAsync(fam.Amanda, "Kids", [], ["jules"]); // a member's room; the admin is not in it

        var r = await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/rooms"); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        var ids = json.RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetGuid()).ToList();
        ids.ShouldBe([fam.G, kidsRoom], ignoreOrder: true); // shared rooms only; private rooms are never listed
    }

    [Fact]
    public async Task admin_room_list_is_admin_only()
    {
        var fam = await f.FamilyAsync();
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url("/api/admin/rooms"); s.StatusCodeShouldBe(403); });
    }

    [Fact]
    public async Task admin_lists_provider_names_without_secrets()
    {
        var fam = await f.FamilyAsync();
        var r = await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/providers"); });
        var body = await r.ReadAsTextAsync();
        body.ShouldContain("\"echo\"");
        body.ShouldNotContain("apiKey", Case.Insensitive);
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url("/api/admin/providers"); s.StatusCodeShouldBe(403); });
    }

    [Fact]
    public async Task admin_lists_a_providers_models()
    {
        var fam = await f.FamilyAsync();
        f.Model.Models = ["fake-a", "fake-b"];

        var r = await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/providers/fake/models"); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        json.RootElement.GetProperty("models").EnumerateArray().Select(e => e.GetString()).ShouldBe(["fake-a", "fake-b"]);

        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url("/api/admin/providers/fake/models"); s.StatusCodeShouldBe(403); });
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/providers/nope/models"); s.StatusCodeShouldBe(404); });
    }
}
