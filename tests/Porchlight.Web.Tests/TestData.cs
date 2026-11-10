using System.Net.Http.Json;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Porchlight.Circles;

namespace Porchlight.Web.Tests;

public sealed record SetupResult(Guid PersonId, string InviteCode);
public sealed record PersonCreated(Guid PersonId, string InviteCode);

/// <summary>Builds circles and people through the public API, the same way a user would.</summary>
public static class TestData
{
    public static async Task<SetupResult> SetupCircleAsync(this PorchlightFixture f, string admin = "Jeff", string circle = "Johnsons")
    {
        var result = await f.Host.Scenario(s =>
        {
            s.Post.Json(new { token = PorchlightFixture.SetupToken, circleName = circle, adminDisplayName = admin }).ToUrl("/api/setup");
            s.StatusCodeShouldBe(201);
        });
        return (await result.ReadAsJsonAsync<SetupResult>())!;
    }

    public static async Task<PersonCreated> AddPersonAsync(this PorchlightFixture f, Guid adminId, string displayName, CircleRole role = CircleRole.Member)
    {
        var result = await f.Host.Scenario(s =>
        {
            s.AsPerson(adminId);
            s.Post.Json(new { displayName, role = role.ToString() }).ToUrl("/api/people");
            s.StatusCodeShouldBe(201);
        });
        return (await result.ReadAsJsonAsync<PersonCreated>())!;
    }

    public static IQuerySession Query(this PorchlightFixture f) =>
        f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession();
}
