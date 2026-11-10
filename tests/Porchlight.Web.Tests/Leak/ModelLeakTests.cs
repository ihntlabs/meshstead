namespace Porchlight.Web.Tests.Leak;

/// <summary>Leak suite, model layer: what the model sees obeys the visibility rule for the whole audience.</summary>
[Collection("porchlight")]
public class ModelLeakTests(PorchlightFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task employer_message_never_reaches_model_when_amanda_present()
    {
        var fam = await f.FamilyAsync(groupDefaultAgent: "jules", provider: "fake");
        await f.EmployerWallAsync(fam.Jeff);
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "bonus is 9000", tags: ["employer"]);

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "hi");

        var call = f.Model.Calls.ShouldHaveSingleItem();
        call.AllText().ShouldNotContain(t => t.Contains("9000"));
        call.AllText().ShouldContain("[Jeff] hi");
    }

    [Fact]
    public async Task employer_message_reaches_model_in_jeffs_private_room()
    {
        var fam = await f.FamilyAsync(groupDefaultAgent: "jules", provider: "fake");
        await f.EmployerWallAsync(fam.Jeff);
        await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "bonus is 9000", tags: ["employer"]);

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        f.Model.Calls.ShouldHaveSingleItem().AllText().ShouldContain(t => t.Contains("9000"));
    }

    [Fact]
    public async Task person_scoped_message_filtered_by_audience()
    {
        var fam = await f.FamilyAsync(groupDefaultAgent: "jules", provider: "fake");
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "my secret 4242", scope: $"person:{fam.Jeff}");

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "hi");

        f.Model.Calls.ShouldHaveSingleItem().AllText().ShouldNotContain(t => t.Contains("4242"));
    }

    [Fact]
    public async Task removed_member_shrinks_the_audience_immediately()
    {
        var fam = await f.FamilyAsync(groupDefaultAgent: "jules", provider: "fake");
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "my secret 4242", scope: $"person:{fam.Jeff}");
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff }).ToUrl($"/api/rooms/{fam.G}/people"); s.StatusCodeShouldBe(204); });

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "hi");

        var call = f.Model.Calls.ShouldHaveSingleItem();
        call.AllText().ShouldContain(t => t.Contains("4242"));
        call.SystemText().ShouldEndWith("People in this conversation: Jeff.");
    }
}
