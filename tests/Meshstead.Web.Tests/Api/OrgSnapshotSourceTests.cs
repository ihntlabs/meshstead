using Marten;
using Meshstead.Orgs;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Api;

/// <summary>The org snapshot a rule reads is built from the stored Organization, including the household skills setting.</summary>
[Collection("meshstead")]
public class OrgSnapshotSourceTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task the_snapshot_carries_the_household_skills_setting_off_until_it_is_turned_on()
    {
        await f.SetupOrgAsync();
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        Guid orgId;
        await using (var q = store.QuerySession())
        {
            orgId = (await q.Query<Organization>().SingleAsync()).Id;
        }

        (await SnapshotAsync(store, orgId)).ShareMemberSkills.ShouldBeFalse("a new org shares no member skills");

        await using (var session = store.LightweightSession())
        {
            var org = (await session.LoadAsync<Organization>(orgId))!;
            org.ShareMemberSkills = true;
            session.Store(org);
            await session.SaveChangesAsync();
        }

        (await SnapshotAsync(store, orgId)).ShareMemberSkills.ShouldBeTrue("an admin turned it on");
    }

    private static async Task<OrgSnapshot> SnapshotAsync(IDocumentStore store, Guid orgId)
    {
        await using var q = store.QuerySession();
        return await new MartenOrgSnapshotSource(q).GetAsync(new OrgId(orgId), CancellationToken.None);
    }
}
