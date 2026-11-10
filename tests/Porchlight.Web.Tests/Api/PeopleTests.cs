using Porchlight.Circles;

namespace Porchlight.Web.Tests.Api;

[Collection("porchlight")]
public class PeopleTests(PorchlightFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task non_admin_cannot_create_people()
    {
        var setup = await f.SetupCircleAsync();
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
        await f.SetupCircleAsync();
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
        var setup = await f.SetupCircleAsync();
        var before = DateTimeOffset.UtcNow;
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");

        await using var q = f.Query();
        var person = await q.LoadAsync<Person>(amanda.PersonId);
        person.ShouldNotBeNull();
        person.DisplayName.ShouldBe("Amanda");
        person.Role.ShouldBe(CircleRole.Member);

        var invite = await q.LoadAsync<Invite>(amanda.InviteCode);
        invite.ShouldNotBeNull();
        invite.PersonId.ShouldBe(amanda.PersonId);
        invite.ExpiresAt.ShouldBeInRange(before.AddHours(72).AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(72).AddMinutes(1));
        Convert.FromBase64String(invite.Id.Replace('-', '+').Replace('_', '/') + "=").Length.ShouldBe(32);
    }

    [Fact]
    public async Task reissued_invite_replaces_the_old_one()
    {
        var setup = await f.SetupCircleAsync();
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
        await f.SetupCircleAsync();
        await f.Host.Scenario(s => { s.Get.Url("/api/people"); s.StatusCodeShouldBe(401); });
    }

    [Fact]
    public async Task unknown_person_cannot_list_people()
    {
        await f.SetupCircleAsync();
        await f.Host.Scenario(s => { s.AsPerson(Guid.NewGuid()); s.Get.Url("/api/people"); s.StatusCodeShouldBe(403); });
    }

    [Fact]
    public async Task member_lists_people()
    {
        var setup = await f.SetupCircleAsync();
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
        var setup = await f.SetupCircleAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        var rules = new[] { new { tag = "employer", visibleOnlyTo = new[] { setup.PersonId } } };

        await f.Host.Scenario(s =>
        {
            s.AsPerson(amanda.PersonId);
            s.Put.Json(rules).ToUrl("/api/circle/tag-rules");
            s.StatusCodeShouldBe(403);
        });
        await using (var q = f.Query())
            (await q.Query<Circle>().SingleAsync()).TagRules.ShouldBeEmpty();

        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(rules).ToUrl("/api/circle/tag-rules");
            s.StatusCodeShouldBe(204);
        });
        await using (var q = f.Query())
        {
            var rule = (await q.Query<Circle>().SingleAsync()).TagRules.ShouldHaveSingleItem();
            rule.Tag.ShouldBe("employer");
            rule.VisibleOnlyTo.ShouldBe([setup.PersonId]);
        }
    }

    [Fact]
    public async Task snapshot_reflects_people_and_tag_rules()
    {
        var setup = await f.SetupCircleAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        var gus = await f.AddPersonAsync(setup.PersonId, "Gus", CircleRole.Guest);
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new[] { new { tag = "employer", visibleOnlyTo = new[] { setup.PersonId } } }).ToUrl("/api/circle/tag-rules");
            s.StatusCodeShouldBe(204);
        });

        await using var q = f.Query();
        var circleId = (await q.Query<Circle>().SingleAsync()).Id;
        using var scope = f.Host.Services.CreateScope();
        var source = scope.ServiceProvider.GetRequiredService<ICircleSnapshotSource>();
        var snap = await source.GetAsync(new CircleId(circleId), CancellationToken.None);

        snap.Id.ShouldBe(new CircleId(circleId));
        snap.People[new PersonId(setup.PersonId)].ShouldBe(CircleRole.Admin);
        snap.People[new PersonId(amanda.PersonId)].ShouldBe(CircleRole.Member);
        snap.People[new PersonId(gus.PersonId)].ShouldBe(CircleRole.Guest);
        var rule = snap.TagRules.ShouldHaveSingleItem();
        rule.VisibleOnlyTo.ShouldBe(new HashSet<PersonId> { new(setup.PersonId) });
    }
}
