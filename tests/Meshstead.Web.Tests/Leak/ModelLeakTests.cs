using static Meshstead.Web.Tests.SkillTestData;

namespace Meshstead.Web.Tests.Leak;

/// <summary>Leak suite, model layer: what the model sees obeys the visibility rule for the whole audience.</summary>
[Collection("meshstead")]
public class ModelLeakTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task work_message_never_reaches_model_when_amanda_present()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.WorkTagRuleAsync(fam.Jeff);
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "bonus is 9000", tags: ["work"]);

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        var call = f.Model.Calls.ShouldHaveSingleItem();
        call.AllText().ShouldNotContain(t => t.Contains("9000"));
        call.AllText().ShouldContain("[Jeff] @jules hi");
    }

    [Fact]
    public async Task work_message_reaches_model_in_jeffs_private_room()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.WorkTagRuleAsync(fam.Jeff);
        await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "bonus is 9000", tags: ["work"]);

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        f.Model.Calls.ShouldHaveSingleItem().AllText().ShouldContain(t => t.Contains("9000"));
    }

    [Fact]
    public async Task person_scoped_message_filtered_by_audience()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "my secret 4242", scope: $"person:{fam.Jeff}");

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        f.Model.Calls.ShouldHaveSingleItem().AllText().ShouldNotContain(t => t.Contains("4242"));
    }

    [Fact]
    public async Task removed_member_shrinks_the_audience_immediately()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "my secret 4242", scope: $"person:{fam.Jeff}");
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff }).ToUrl($"/api/rooms/{fam.G}/people"); s.StatusCodeShouldBe(204); });

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        var call = f.Model.Calls.ShouldHaveSingleItem();
        call.AllText().ShouldContain(t => t.Contains("4242"));
        call.TailText().ShouldContain("You are talking with Jeff. Also here: nobody else.");
        call.TailText().ShouldContain("in America/New_York, Jeff's time zone.");
    }

    /// <summary>
    /// A job acts for its owner alone, so it runs only in the owner's private chat with the agent, where nobody else speaks. A
    /// trigger in a shared room starts no turn there: another member's words never reach a job's model.
    /// </summary>
    [Fact]
    public async Task a_job_turn_never_shows_another_members_message()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var owner = fam.Jeff;
        var job = Guid.NewGuid();
        await f.SeedMessageAsync(fam.GThread, fam.Amanda, "a member's words 4242");

        await f.PostJobTriggerAsync(fam.GThread, owner, job, "Summarise the shared room.");
        await f.PostJobTriggerAsync(fam.PJThread, owner, job, "Summarise the week.");

        // One model call, the private chat's: the shared room's trigger started nothing.
        var call = f.Model.Calls.ShouldHaveSingleItem();
        call.Everything().ShouldContain(t => t.Contains("Summarise the week."));
        call.Everything().ShouldNotContain(t => t.Contains("4242"));
        call.Everything().ShouldNotContain(t => t.Contains("Summarise the shared room."));
        (await f.ThreadEventsAsync(fam.GThread)).OfType<Meshstead.Rooms.TurnStarted>().ShouldBeEmpty();
    }

    /// <summary>
    /// A job runs in its owner's private room, so it uses that room's skills and the agent's own, never a skill of a room it is not in
    /// (skills design §4; moved here from skills Task 10). Its owner is a member of the shared room whose skill it must not see.
    /// </summary>
    [Fact]
    public async Task a_room_skill_is_unseen_by_a_background_job_of_another_room()
    {
        // skill_view ticked, so the turn's head lists the skills it may use.
        var w = await f.SkillWorldAsync(provider: "fake", tools: ["skill_view"]);
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.Shared), "shared-room-steps", "the shared room's steps", description: "Marker: heron");
        // Controls: the agent's own skill, and one of the owner's private room.
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "agent-steps", "the agent's steps", description: "Marker: otter");
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.PrivateA), "own-room-steps", "the owner's steps", description: "Marker: badger",
            privateTo: w.MemberA);
        await f.InsertJobsAsync(JobTestData.Weekly(w));

        await f.TickJobsAsync(JobTestData.MondayAt8NewYork.AddSeconds(5));

        var call = f.Model.Calls.ShouldHaveSingleItem();
        call.Everything().ShouldContain(t => t.Contains("agent-steps") && t.Contains("Marker: otter"));
        call.Everything().ShouldContain(t => t.Contains("own-room-steps") && t.Contains("Marker: badger"));
        call.Everything().ShouldNotContain(t => t.Contains("shared-room-steps") || t.Contains("Marker: heron"));
    }
}
