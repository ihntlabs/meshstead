using Meshstead.Jobs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Authority;

/// <summary>
/// A job's turn acts for its owner (scheduling design §4 step 3): a card it raises is the owner's, in the owner's private room, and is
/// answered under the owner's standing rules as a card from the owner's own turn would be. Full runs, with the fake model and
/// <c>account_tool</c>, which asks on every call (an address the agent writes itself no longer asks in a job's run: it is the owner's own).
/// </summary>
[Collection("meshstead")]
public class JobTurnCardTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static FakeCall Act(string id) => new(id, "account_tool", "{}");

    private int Runs => f.Tools.Account.Runs;

    [Fact]
    public async Task a_card_raised_by_a_job_turn_is_its_owners_and_the_owners_standing_rule_covers_it()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: ["account_tool"]);
        var job = JobTestData.Weekly(w, "Collection check", "Check the collection page and tell me what it says.");
        await f.InsertJobsAsync(job);
        f.Model.Reply = _ => "all done";

        // The first run asks: the card is the owner's.
        f.Model.Script(new FakeStep(Calls: [Act("c1")]));
        await f.TickJobsAsync(JobTestData.MondayAt8NewYork.AddSeconds(5));
        var briefs = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        var asked = (await f.ThreadEventsAsync(briefs)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        (asked.Owner, asked.Target).ShouldBe((w.MemberA, $"person:{w.MemberA}"));
        asked.Audience.ShouldBe([w.MemberA]);
        Runs.ShouldBe(0);

        // The owner answers it with "always allow".
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s =>
            {
                s.AsPerson(w.MemberA);
                s.Post.Url($"/api/threads/{briefs}/approvals/{asked.TurnId}/{asked.CallId}/grant?mode=always");
                s.StatusCodeShouldBe(204);
            })));
        var first = (await f.ThreadEventsAsync(briefs)).OfType<ApprovalDecided>().ShouldHaveSingleItem();
        (first.Granted, first.By, first.Mode).ShouldBe((true, (Guid?)w.MemberA, ApprovalModes.Always));
        var rule = first.Rule.ShouldNotBeNull();
        Runs.ShouldBe(1);
        (await f.JobAsync(job.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("posted");

        // The next week's run makes a call the owner's rule covers: it runs without a card, under that rule.
        f.Model.Script(new FakeStep(Calls: [Act("c1")]));
        await f.TickJobsAsync(JobTestData.NextMondayAt8NewYork.AddSeconds(5));

        var events = await f.ThreadEventsAsync(briefs);
        var turn = events.OfType<TurnStarted>().Last().TurnId;
        var decided = events.OfType<ApprovalDecided>().Where(d => d.TurnId == turn).ShouldHaveSingleItem();
        (decided.Granted, decided.By, decided.Mode, decided.Rule).ShouldBe((true, (Guid?)w.MemberA, ApprovalModes.StandingRule, (Guid?)rule));
        events.OfType<TurnParked>().Where(p => p.TurnId == turn).ShouldBeEmpty();
        Runs.ShouldBe(2);
        var after = await f.JobAsync(job.Id);
        (after.Last.ShouldNotBeNull().DueAt, after.Last.Outcome).ShouldBe((JobTestData.NextMondayAt8NewYork, "posted"));
    }

    private async Task<Room> RoomAsync(Guid id)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<Room>(id)).ShouldNotBeNull();
    }
}
