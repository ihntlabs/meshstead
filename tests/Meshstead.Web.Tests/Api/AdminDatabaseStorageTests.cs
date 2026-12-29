using System.Text.Json;
using Meshstead.Web.Admin;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public sealed class AdminDatabaseStorageTests(MeshsteadFixture f) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public ValueTask InitializeAsync() => new(f.ResetAsync());
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task admin_receives_database_storage_metrics_sorted_descending()
    {
        var fam = await f.FamilyAsync();

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/storage");
            s.StatusCodeShouldBe(200);
        });

        var view = JsonSerializer.Deserialize<DatabaseStorageView>(await res.ReadAsTextAsync(), Web).ShouldNotBeNull();
        view.DatabaseTotalBytes.ShouldBeGreaterThan(0);
        view.TableCount.ShouldBeGreaterThan(0);
        view.MeasuredTablesBytes.ShouldBeGreaterThan(0);
        view.Tables.ShouldNotBeEmpty();
        view.Tables.Count.ShouldBeLessThanOrEqualTo(AdminDatabaseStorageEndpoint.TopTableLimit);

        for (var i = 1; i < view.Tables.Count; i++)
            view.Tables[i - 1].TotalBytes.ShouldBeGreaterThanOrEqualTo(view.Tables[i].TotalBytes);
    }

    [Fact]
    public async Task member_is_refused()
    {
        var fam = await f.FamilyAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/admin/storage");
            s.StatusCodeShouldBe(403);
        });
    }
}
