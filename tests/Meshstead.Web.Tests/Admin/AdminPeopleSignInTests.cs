using System.Text.Json;
using Marten;
using Meshstead.Identity;
using Meshstead.Orgs;
using Meshstead.Web.Admin;
using Meshstead.Web.Tests.Api;
using Microsoft.AspNetCore.Identity;

namespace Meshstead.Web.Tests.Admin;

/// <summary>
/// <c>GET /api/admin/people/sign-in</c>: an admin sees, for each person in their org, the sign-in name they chose and whether they have
/// a passkey and a password. No one else does, and nothing of it reaches <c>GET /api/people</c>.
/// </summary>
[Collection("meshstead")]
public class AdminPeopleSignInTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task PasskeyLoginAsync(Guid person)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
        var user = new MeshsteadUser { Id = person, PersonId = person, UserName = person.ToString("N") };
        (await users.CreateAsync(user)).Succeeded.ShouldBeTrue();
        (await users.AddOrUpdatePasskeyAsync(user, AuthCallerTests.FakePasskey())).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public async Task admins_see_each_persons_name_and_ways()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff J");
        var nan = await f.AddPersonAsync(setup.PersonId, "Nan");
        await PasskeyLoginAsync(amanda.PersonId);
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", "correct horse battery");

        // Someone in another org, with a login: not for this admin to see.
        var stranger = Guid.NewGuid();
        var otherOrg = Guid.NewGuid();
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(new Organization { Id = otherOrg, Name = "Other" });
            session.Store(new Person { Id = stranger, OrgId = otherOrg, DisplayName = "Stranger", Role = OrgRole.Member });
            await session.SaveChangesAsync();
        }
        await PasswordLogins.CreateAsync(f, stranger, "stranger", "correct horse battery");

        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Get.Url("/api/admin/people/sign-in");
            s.StatusCodeShouldBe(200);
        });
        var seen = (await r.ReadAsJsonAsync<PersonSignIn[]>()).ShouldNotBeNull().ToDictionary(p => p.PersonId);

        seen.ShouldNotContainKey(stranger);
        seen[amanda.PersonId].ShouldBe(new PersonSignIn(amanda.PersonId, null, Passkey: true, Password: false), "a passkey-only login has no chosen name");
        seen[jeff.PersonId].ShouldBe(new PersonSignIn(jeff.PersonId, "jeff.j", Passkey: false, Password: true));
        seen[nan.PersonId].ShouldBe(new PersonSignIn(nan.PersonId, null, Passkey: false, Password: false), "no login at all");
    }

    /// <summary>A member is refused, and what a member reads about the others (the people list) is exactly what it was: no sign-in fields.</summary>
    [Fact]
    public async Task members_are_refused_and_the_people_list_carries_no_sign_in_fields()
    {
        var setup = await f.SetupOrgAsync();
        var member = await f.AddPersonAsync(setup.PersonId, "Amanda");
        await PasswordLogins.CreateAsync(f, setup.PersonId, "jeff.j", "correct horse battery");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(member.PersonId);
            s.Get.Url("/api/admin/people/sign-in");
            s.StatusCodeShouldBe(403);
        });

        var people = await f.Host.Scenario(s =>
        {
            s.AsPerson(member.PersonId);
            s.Get.Url("/api/people");
            s.StatusCodeShouldBe(200);
        });
        using var json = JsonDocument.Parse(await people.ReadAsTextAsync());
        var expected = typeof(PersonSummary).GetProperties().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).Order().ToArray();
        json.RootElement.GetArrayLength().ShouldBeGreaterThan(1);
        foreach (var item in json.RootElement.EnumerateArray())
            item.EnumerateObject().Select(p => p.Name).Order().ToArray().ShouldBe(expected);
    }
}
