using System.Text.Json;
using Meshstead.Orgs;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class PeopleTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task non_admin_cannot_create_people()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(amanda.PersonId);
            s.Post.Json(new { displayName = "Gus", role = "Member" }).ToUrl("/api/people");
            s.StatusCodeShouldBe(403);
        });
    }

    [Fact]
    public async Task unknown_person_cannot_create_people()
    {
        await f.SetupOrgAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(Guid.NewGuid());
            s.Post.Json(new { displayName = "Gus", role = "Admin" }).ToUrl("/api/people");
            s.StatusCodeShouldBe(403);
        });
    }

    [Fact]
    public async Task admin_creates_person_with_invite()
    {
        var setup = await f.SetupOrgAsync();
        var before = DateTimeOffset.UtcNow;
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");

        await using var q = f.Query();
        var person = await q.LoadAsync<Person>(amanda.PersonId);
        person.ShouldNotBeNull();
        person.DisplayName.ShouldBe("Amanda");
        person.Role.ShouldBe(OrgRole.Member);

        var invite = await q.LoadAsync<Invite>(amanda.InviteCode);
        invite.ShouldNotBeNull();
        invite.PersonId.ShouldBe(amanda.PersonId);
        invite.ExpiresAt.ShouldBeInRange(before.AddHours(72).AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(72).AddMinutes(1));
        Convert.FromBase64String(invite.Id.Replace('-', '+').Replace('_', '/') + "=").Length.ShouldBe(32);
    }

    /// <summary>
    /// The guest role is being removed (remove-guests Task 1): "Guest" by name, in any case, or by its stored number is refused like
    /// any unknown role, with one problem and no person written. The controls are the 201s of the other tests here ("Member").
    /// </summary>
    [Theory]
    [InlineData("Guest")]
    [InlineData("guest")]
    [InlineData(2)]
    public async Task a_guest_can_no_longer_be_added(object role)
    {
        var setup = await f.SetupOrgAsync();
        int before;
        await using (var q = f.Query())
            before = await q.Query<Person>().CountAsync();

        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new { displayName = "Gus", role }).ToUrl("/api/people");
            s.IgnoreStatusCode();
        });

        var body = await r.ReadAsTextAsync();
        r.Context.Response.StatusCode.ShouldBe(400, body);
        r.Context.Response.ContentType.ShouldNotBeNull().ShouldStartWith("application/problem+json");
        // The title is pinned on the number alone. Once the guest member leaves the enum (remove-guests Task 4) the name no longer parses,
        // and Wolverine answers its own 400 for an unreadable body ("Invalid JSON format"); the number still parses and stays "Unknown role.".
        if (role is int)
        {
            using var json = JsonDocument.Parse(body);
            json.RootElement.GetProperty("title").GetString().ShouldBe("Unknown role.");
        }
        await using (var q = f.Query())
            (await q.Query<Person>().CountAsync()).ShouldBe(before, "no person is written");
    }

    /// <summary>
    /// A person is added only with a role named in the body. With none (the key left out, or null) the request is refused with the same
    /// one problem as an unknown role and no person is written; it never falls back to the enum's zero, which is Admin.
    /// The controls are the 201s of the other tests here, which name "Member".
    /// </summary>
    [Theory]
    [InlineData("left out")]
    [InlineData("null")]
    public async Task a_person_with_no_role_is_not_added(string how)
    {
        var setup = await f.SetupOrgAsync();
        int before;
        await using (var q = f.Query())
            before = await q.Query<Person>().CountAsync();
        var request = new Dictionary<string, object?> { ["displayName"] = "Gus" };
        if (how == "null") request["role"] = null;

        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(request).ToUrl("/api/people");
            s.IgnoreStatusCode();
        });

        var body = await r.ReadAsTextAsync();
        r.Context.Response.StatusCode.ShouldBe(400, body);
        r.Context.Response.ContentType.ShouldNotBeNull().ShouldStartWith("application/problem+json");
        using (var json = JsonDocument.Parse(body))
            json.RootElement.GetProperty("title").GetString().ShouldBe("Unknown role.");
        await using (var q = f.Query())
        {
            (await q.Query<Person>().CountAsync()).ShouldBe(before, "no person is written");
            (await q.Query<Person>().CountAsync(p => p.Role == OrgRole.Admin)).ShouldBe(1, "the only admin is the one setup made");
        }
    }

    [Fact]
    public async Task reissued_invite_replaces_the_old_one()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");

        var result = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Url($"/api/people/{amanda.PersonId}/invite");
            s.StatusCodeShouldBe(200);
        });
        var fresh = (await result.ReadAsJsonAsync<PersonCreated>())!;
        fresh.InviteCode.ShouldNotBe(amanda.InviteCode);

        await using var q = f.Query();
        (await q.LoadAsync<Invite>(fresh.InviteCode)).ShouldNotBeNull();
        (await q.LoadAsync<Invite>(amanda.InviteCode)).ShouldBeNull();
    }

    [Fact]
    public async Task unauthenticated_cannot_list_people()
    {
        await f.SetupOrgAsync();
        await f.Host.Scenario(s => { s.Get.Url("/api/people"); s.StatusCodeShouldBe(401); });
    }

    [Fact]
    public async Task unknown_person_cannot_list_people()
    {
        await f.SetupOrgAsync();
        await f.Host.Scenario(s => { s.AsPerson(Guid.NewGuid()); s.Get.Url("/api/people"); s.StatusCodeShouldBe(403); });
    }

    [Fact]
    public async Task member_lists_people()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");

        var result = await f.Host.Scenario(s => { s.AsPerson(amanda.PersonId); s.Get.Url("/api/people"); });
        var body = await result.ReadAsTextAsync();
        body.ShouldContain("\"displayName\":\"Jeff\"");
        body.ShouldContain("\"displayName\":\"Amanda\"");
        body.ShouldContain("\"role\":\"Admin\"");
    }

    [Fact]
    public async Task tag_rules_admin_only()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        var rules = new[] { new { tag = "work", visibleOnlyTo = new[] { setup.PersonId } } };

        await f.Host.Scenario(s =>
        {
            s.AsPerson(amanda.PersonId);
            s.Put.Json(rules).ToUrl("/api/org/tag-rules");
            s.StatusCodeShouldBe(403);
        });
        await using (var q = f.Query())
            (await q.Query<Organization>().SingleAsync()).TagRules.ShouldBeEmpty();

        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(rules).ToUrl("/api/org/tag-rules");
            s.StatusCodeShouldBe(204);
        });
        await using (var q = f.Query())
        {
            var rule = (await q.Query<Organization>().SingleAsync()).TagRules.ShouldHaveSingleItem();
            rule.Tag.ShouldBe("work");
            rule.VisibleOnlyTo.ShouldBe([setup.PersonId]);
        }
    }

    [Fact]
    public async Task snapshot_reflects_people_and_tag_rules()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        var gus = await f.AddPersonAsync(setup.PersonId, "Gus", OrgRole.Guest);
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new[] { new { tag = "work", visibleOnlyTo = new[] { setup.PersonId } } }).ToUrl("/api/org/tag-rules");
            s.StatusCodeShouldBe(204);
        });

        await using var q = f.Query();
        var orgId = (await q.Query<Organization>().SingleAsync()).Id;
        using var scope = f.Host.Services.CreateScope();
        var source = scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>();
        var snap = await source.GetAsync(new OrgId(orgId), CancellationToken.None);

        snap.Id.ShouldBe(new OrgId(orgId));
        snap.People[new PersonId(setup.PersonId)].ShouldBe(OrgRole.Admin);
        snap.People[new PersonId(amanda.PersonId)].ShouldBe(OrgRole.Member);
        snap.People[new PersonId(gus.PersonId)].ShouldBe(OrgRole.Guest);
        var rule = snap.TagRules.ShouldHaveSingleItem();
        rule.VisibleOnlyTo.ShouldBe(new HashSet<PersonId> { new(setup.PersonId) });
    }
}
