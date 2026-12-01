using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Meshstead.Web.Tests.Api;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// Leak suite, summaries: a summary is built from what its whole audience may see, and is used only by an
/// audience inside that one. Asserted with <see cref="TurnTestData.Everything"/>.
/// </summary>
[Collection("meshstead")]
public class SummaryLeakTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>Every model call from the <paramref name="from"/>-th on, as text.</summary>
    private List<string> CallsFrom(int from) => f.Model.Calls.Skip(from).SelectMany(c => c.Everything()).ToList();

    [Fact]
    public async Task a_summary_holds_only_what_its_whole_audience_may_see()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "secret 4242", scope: $"person:{fam.Jeff}");
        var seeded = await f.SeedLongAsync(fam.GThread, fam.Jeff);
        // Room to read everything, so the secrets would be there if the audience rule let them in.
        f.UseBigSummarizer();
        f.Model.Script(new FakeStep("SUMMARY"), new FakeStep("answer"));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");

        var summarizer = f.Model.Calls[0];
        summarizer.IsSummarizer().ShouldBeTrue();
        summarizer.Everything().ShouldContain(t => t.Contains(seeded[0]), "the summarizer read the old history");
        summarizer.Everything().ShouldNotContain(t => t.Contains("4242"));
    }

    [Fact]
    public async Task a_summary_made_for_jeff_alone_is_not_used_when_amanda_is_present()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Jeff's corner", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        await f.SeedLongAsync(thread, fam.Jeff);
        // The answer reports a small input: true of what Jeff's prompt held, not of what Amanda's will.
        f.Model.Script(new FakeStep("SUMMARY-JEFF"), new FakeStep("answer", InputTokens: 300));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules what now?");
        (await f.ThreadEventsAsync(thread)).OfType<ThreadCompacted>().ShouldHaveSingleItem().Audience.ShouldBe([fam.Jeff]);

        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff, fam.Amanda }).ToUrl($"/api/rooms/{room}/people"); s.StatusCodeShouldBe(204); });
        f.Model.Script(new FakeStep("SUMMARY-BOTH"), new FakeStep("answer 2"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules and then?");

        // Jeff's summary does not apply, so the whole history would go out: it is summarised before any call.
        f.Model.Calls.Count.ShouldBe(4);
        f.Model.Calls[2].IsSummarizer().ShouldBeTrue("the second turn summarises before its first model call");
        CallsFrom(2).ShouldNotContain(t => t.Contains("SUMMARY-JEFF"));
        f.Model.Calls[3].Everything().ShouldContain(t => t.Contains("SUMMARY-BOTH"));
        var summaries = (await f.ThreadEventsAsync(thread)).OfType<ThreadCompacted>().ToList();
        summaries.Count.ShouldBe(2);
        summaries[1].Audience.ShouldBe(new[] { fam.Jeff, fam.Amanda }.Order().ToList());
    }

    [Fact]
    public async Task removing_someone_keeps_the_summary_for_those_who_remain()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.Model.Script(new FakeStep("SUMMARY-BOTH"), new FakeStep("answer"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");

        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff }).ToUrl($"/api/rooms/{fam.G}/people"); s.StatusCodeShouldBe(204); });
        f.Model.Script(new FakeStep("answer 2"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules and then?");

        f.Model.Calls.Count.ShouldBe(3, "no new summary is needed");
        f.Model.Calls[2][1].Text.ShouldContain("SUMMARY-BOTH");
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ThreadCompacted>().ShouldHaveSingleItem();
    }

}
