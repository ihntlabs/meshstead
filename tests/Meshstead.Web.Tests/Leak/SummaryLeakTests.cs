using Marten;
using Meshstead.Circles;
using Meshstead.Rooms;
using Meshstead.Turns;
using Meshstead.Web.Tests.Api;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// Leak suite, summaries: a summary is built from what its whole audience may see, and is used only by an
/// audience inside that one, allowed by every tag its sources carried, and never for a guest unless it was
/// built with one. Asserted with <see cref="TurnTestData.Everything"/>.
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
        await f.EmployerWallAsync(fam.Jeff);
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "bonus is 9000", tags: ["employer"]);
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "secret 4242", scope: $"person:{fam.Jeff}");
        var seeded = await f.SeedLongAsync(fam.GThread, fam.Jeff);
        // Room to read everything, so the secrets would be there if the audience rule let them in.
        f.UseBigSummarizer();
        f.Model.Script(new FakeStep("SUMMARY"), new FakeStep("answer"));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");

        var summarizer = f.Model.Calls[0];
        summarizer.IsSummarizer().ShouldBeTrue();
        summarizer.Everything().ShouldContain(t => t.Contains(seeded[0]), "the summarizer read the old history");
        summarizer.Everything().ShouldNotContain(t => t.Contains("9000"));
        summarizer.Everything().ShouldNotContain(t => t.Contains("4242"));
        var summary = (await f.ThreadEventsAsync(fam.GThread)).OfType<ThreadCompacted>().ShouldHaveSingleItem();
        summary.SourceTags.ShouldNotContain("employer");
    }

    [Fact]
    public async Task a_summary_made_for_jeff_alone_is_not_used_when_amanda_is_present()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        var room = await f.CreateGroupRoomAsync(fam.Jeff, "Jeff's corner", [fam.Jeff], ["jules"]);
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
    public async Task a_tag_rule_added_later_hides_an_older_summary()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "the quarterly numbers", tags: ["employer"]);
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.Model.Script(new FakeStep("SUMMARY-OLD"), new FakeStep("answer"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ThreadCompacted>().ShouldHaveSingleItem().SourceTags.ShouldContain("employer");

        await f.EmployerWallAsync(fam.Jeff);
        f.Model.Script(new FakeStep("SUMMARY-NEW"), new FakeStep("answer 2"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules and then?");

        f.Model.Calls.Count.ShouldBeGreaterThan(2);
        CallsFrom(2).ShouldNotContain(t => t.Contains("SUMMARY-OLD"));
        CallsFrom(2).ShouldNotContain(t => t.Contains("quarterly"));
    }

    [Fact]
    public async Task a_member_later_made_a_guest_does_not_get_the_members_summary()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.Model.Script(new FakeStep("SUMMARY-MEMBERS"), new FakeStep("answer"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ThreadCompacted>().ShouldHaveSingleItem().BuiltWithGuest.ShouldBeFalse();

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var amanda = (await session.LoadAsync<Person>(fam.Amanda)).ShouldNotBeNull();
            amanda.Role = CircleRole.Guest;
            session.Store(amanda);
            await session.SaveChangesAsync();
        }
        f.Model.Script(new FakeStep("SUMMARY-GUEST"), new FakeStep("answer 2"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules and then?");

        f.Model.Calls.Count.ShouldBeGreaterThan(2);
        CallsFrom(2).ShouldNotContain(t => t.Contains("SUMMARY-MEMBERS"));
        var summaries = (await f.ThreadEventsAsync(fam.GThread)).OfType<ThreadCompacted>().ToList();
        summaries.Count.ShouldBe(2);
        summaries[1].BuiltWithGuest.ShouldBeTrue();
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

    [Fact]
    public async Task an_older_summary_is_used_when_the_newest_is_not_allowed()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        var room = await f.CreateGroupRoomAsync(fam.Jeff, "Jeff's corner", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        await f.SeedLongAsync(thread, fam.Jeff);
        f.Model.Script(new FakeStep("SUMMARY-JEFF"), new FakeStep("answer"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules what now?");

        // Amanda joins; something tagged "kids" is said, and summarised for both of them.
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff, fam.Amanda }).ToUrl($"/api/rooms/{room}/people"); s.StatusCodeShouldBe(204); });
        await f.SeedMessageAsync(thread, fam.Amanda, "the surprise party", tags: ["kids"]);
        await f.SeedLongAsync(thread, fam.Amanda, count: 40, from: 100);
        f.Model.Script(new FakeStep("SUMMARY-BOTH"), new FakeStep("answer 2"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules and then?");
        (await f.ThreadEventsAsync(thread)).OfType<ThreadCompacted>().Last().SourceTags.ShouldContain("kids");

        // "kids" is now Amanda's alone, and she leaves: Jeff may not use the newest summary, but he may use his own.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new[] { new { tag = "kids", visibleOnlyTo = new[] { fam.Amanda } } }).ToUrl("/api/circle/tag-rules");
            s.StatusCodeShouldBe(204);
        });
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff }).ToUrl($"/api/rooms/{room}/people"); s.StatusCodeShouldBe(204); });
        var before = f.Model.Calls.Count;
        f.Model.Script(new FakeStep("SUMMARY-3"), new FakeStep("answer 3"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules and now?");

        var third = CallsFrom(before);
        third.ShouldNotContain(t => t.Contains("SUMMARY-BOTH"));
        third.ShouldNotContain(t => t.Contains("surprise"));
        third.ShouldContain(t => t.Contains("SUMMARY-JEFF"), "Jeff's own older summary is the one his turn may use");
    }
}
