namespace Porchlight.Web.Tests.Leak;

/// <summary>Leak suite, HTTP layer: every history read goes through the visibility rule.</summary>
[Collection("porchlight")]
public class ApiLeakTests(PorchlightFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task EmployerWallAsync(Guid jeff) =>
        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new[] { new { tag = "employer", visibleOnlyTo = new[] { jeff } } }).ToUrl("/api/circle/tag-rules");
            s.StatusCodeShouldBe(204);
        });

    [Fact]
    public async Task employer_tagged_message_hidden_from_amanda()
    {
        var fam = await f.FamilyAsync();
        await EmployerWallAsync(fam.Jeff);
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "bonus is 9000", tags: ["employer"]);
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "dinner at 6");

        (await f.MessagesAsync(fam.Jeff, fam.GThread)).Texts().ShouldBe(["bonus is 9000", "dinner at 6"]);
        (await f.MessagesAsync(fam.Amanda, fam.GThread)).Texts().ShouldBe(["dinner at 6"]);
    }

    [Fact]
    public async Task removed_member_cannot_read_thread()
    {
        var fam = await f.FamilyAsync();
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "dinner at 6");
        (await f.MessagesAsync(fam.Amanda, fam.GThread)).Count.ShouldBe(1);

        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff }).ToUrl($"/api/rooms/{fam.G}/people"); s.StatusCodeShouldBe(204); });

        await f.MessagesAsync(fam.Amanda, fam.GThread, expect: 404);
        (await f.MessagesAsync(fam.Jeff, fam.GThread)).Texts().ShouldBe(["dinner at 6"]); // only Amanda was removed
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url($"/api/rooms/{fam.G}/threads"); s.StatusCodeShouldBe(404); });
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Post.Json(new { text = "still here?" }).ToUrl($"/api/threads/{fam.GThread}/messages"); s.StatusCodeShouldBe(404); });
    }

    [Fact]
    public async Task history_endpoint_uses_reader()
    {
        var fam = await f.FamilyAsync();
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "note to self", scope: $"person:{fam.Jeff}");
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "for everyone");

        (await f.MessagesAsync(fam.Amanda, fam.GThread)).Texts().ShouldBe(["for everyone"]);
        (await f.MessagesAsync(fam.Jeff, fam.GThread)).Texts().ShouldBe(["note to self", "for everyone"]);
    }

    [Fact]
    public async Task shared_person_scoped_message_visible_to_share_target_only()
    {
        var fam = await f.FamilyAsync();
        var third = (await f.AddPersonAsync(fam.Jeff, "Ruth")).PersonId;
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff, fam.Amanda, third }).ToUrl($"/api/rooms/{fam.G}/people"); s.StatusCodeShouldBe(204); });
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "for amanda", scope: $"person:{fam.Jeff}", sharedWith: [fam.Amanda]);

        (await f.MessagesAsync(fam.Amanda, fam.GThread)).Texts().ShouldBe(["for amanda"]);
        (await f.MessagesAsync(third, fam.GThread)).ShouldBeEmpty();
    }

    [Fact]
    public async Task unparseable_scope_is_visible_to_nobody()
    {
        var fam = await f.FamilyAsync();
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "garbage scope", scope: "room:not-a-guid", sharedWith: [fam.Jeff]);

        (await f.MessagesAsync(fam.Jeff, fam.GThread)).ShouldBeEmpty();
    }

    [Fact]
    public async Task message_scoped_to_another_room_does_not_leak_into_this_thread()
    {
        var fam = await f.FamilyAsync();
        var amandaPrivate = await f.PrivateRoomAsync(fam.Amanda);
        await f.SeedMessageAsync(fam.GThread, fam.Amanda, "amanda private", scope: $"room:{amandaPrivate}");

        (await f.MessagesAsync(fam.Jeff, fam.GThread)).ShouldBeEmpty();
        (await f.MessagesAsync(fam.Amanda, fam.GThread)).Texts().ShouldBe(["amanda private"]);
    }
}
