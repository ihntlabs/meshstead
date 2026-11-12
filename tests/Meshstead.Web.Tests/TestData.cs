using System.Net.Http.Json;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Meshstead.Orgs;

namespace Meshstead.Web.Tests;

public sealed record SetupResult(Guid PersonId, string InviteCode);
public sealed record PersonCreated(Guid PersonId, string InviteCode);

/// <summary>Builds orgs and people through the public API, the same way a user would.</summary>
public static class TestData
{
    public static async Task<SetupResult> SetupOrgAsync(this MeshsteadFixture f, string admin = "Jeff", string org = "Johnsons")
    {
        var result = await f.Host.Scenario(s =>
        {
            s.Post.Json(new { token = MeshsteadFixture.SetupToken, orgName = org, adminDisplayName = admin }).ToUrl("/api/setup");
            s.StatusCodeShouldBe(201);
        });
        return (await result.ReadAsJsonAsync<SetupResult>())!;
    }

    public static async Task<PersonCreated> AddPersonAsync(this MeshsteadFixture f, Guid adminId, string displayName, OrgRole role = OrgRole.Member)
    {
        var result = await f.Host.Scenario(s =>
        {
            s.AsPerson(adminId);
            s.Post.Json(new { displayName, role = role.ToString() }).ToUrl("/api/people");
            s.StatusCodeShouldBe(201);
        });
        return (await result.ReadAsJsonAsync<PersonCreated>())!;
    }

    public static IQuerySession Query(this MeshsteadFixture f) =>
        f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession();
}
