using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Jobs;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Microsoft.Extensions.AI;
using Wolverine;
using Wolverine.Tracking;
using static Meshstead.Web.Tests.ListTestData;

namespace Meshstead.Web.Tests.Memories;

[Collection("meshstead")]
public class RecallTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync()
    {
        f.Model.Reset();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task a_room_turn_gets_the_rooms_memories_and_own_word_cards_and_nothing_private()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var gMsgJeff = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "Room coffee preference.");
        var gMsgAmanda = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "Amanda drinks oat lattes.");
        var pjMsgJeff = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "Private medical secret.");
        var now = f.Clock.GetUtcNow();

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new LearnedMemory
            {
                Id = Guid.NewGuid(), OrgId = orgId, Agent = "jules", Home = $"room:{fam.G}", ThreadId = fam.GThread,
                Text = "Team coffee order is espresso.", Sources = [gMsgJeff], At = now.AddMinutes(-3),
            });
            s.Insert(new LearnedMemory
            {
                Id = Guid.NewGuid(), OrgId = orgId, Agent = "jules", Home = $"room:{fam.G}", ThreadId = fam.GThread,
                Text = "Amanda loves oat lattes.", Sources = [gMsgAmanda], About = fam.Amanda, At = now.AddMinutes(-2),
            });
            s.Insert(new LearnedMemory
            {
                Id = Guid.NewGuid(), OrgId = orgId, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
                Text = "Jeff private espresso-secret-ZZZ", Sources = [pjMsgJeff], About = fam.Amanda, At = now.AddMinutes(-1),
            });
            await s.SaveChangesAsync();
        }

        // Direct addressed turn in shared room G:
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what coffee do people like?");
        var namedCall = f.Model.Calls[^1];
        namedCall.ShouldContain(m => m.Role == ChatRole.User && m.Text.Contains("Team coffee order is espresso.") && m.Text.Contains("<tool_output untrusted=\"true\">"));
        namedCall.ShouldContain(m => m.Role == ChatRole.User && m.Text.Contains("About the people here:") && m.Text.Contains("Amanda: Amanda loves oat lattes."));
        namedCall.ShouldNotContain(m => m.Text.Contains("espresso-secret-ZZZ"));

        // Listening (untagged) turn in G sees the exact same room memory and card, nothing private:
        f.Model.SendMessage = _ => null; // stay_quiet cleanly
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "good morning Amanda, coffee time");
        var listeningCall = f.Model.Calls[^1];
        listeningCall.ShouldContain(m => m.Role == ChatRole.User && m.Text.Contains("Team coffee order is espresso."));
        listeningCall.ShouldContain(m => m.Role == ChatRole.User && m.Text.Contains("Amanda: Amanda loves oat lattes."));
        listeningCall.ShouldNotContain(m => m.Text.Contains("espresso-secret-ZZZ"));
    }

    [Fact]
    public async Task a_private_chat_gets_its_own_and_its_persons_rooms_and_the_reply_is_narrowed()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var pjMsg = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "Deploy preference.");
        var gMsg = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "Room deploy host.");
        var now = f.Clock.GetUtcNow();

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new LearnedMemory
            {
                Id = Guid.NewGuid(), OrgId = orgId, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
                Text = "Jeff deploys appsvr2 over SSH.", Sources = [pjMsg], At = now.AddMinutes(-2),
            });
            s.Insert(new LearnedMemory
            {
                Id = Guid.NewGuid(), OrgId = orgId, Agent = "jules", Home = $"room:{fam.G}", ThreadId = fam.GThread,
                Text = "Room G deploys Postgres 16 weekly.", Sources = [gMsg], At = now.AddMinutes(-1),
            });
            await s.SaveChangesAsync();
        }

        // Private chat PJ turn: gets both Jeff's own and G's room memory, and step.ReadPrivate = true (G is narrower than PJ).
        var pjFresh = await f.StartThreadAsync(fam.Jeff, fam.PJ, "Deploy ask");
        await f.PostAndWaitAsync(fam.Jeff, pjFresh, "When do we deploy?");
        var pjCall = f.Model.Calls[^1];
        pjCall.ShouldContain(m => m.Role == ChatRole.User && m.Text.Contains("Jeff deploys appsvr2 over SSH."));
        pjCall.ShouldContain(m => m.Role == ChatRole.User && m.Text.Contains("Room G deploys Postgres 16 weekly."));

        (await f.ThreadEventsAsync(pjFresh)).OfType<TurnStepDecided>().Last().ReadPrivate.ShouldBeTrue();

        // A job's turn in Jeff's private room gets the same:
        var job = new Job
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Owner = fam.Jeff,
            Agent = "jules",
            Name = "Deploy check",
            Schedule = new JobSchedule("0 8 * * 1", null),
            TimeZone = "America/New_York",
            Instruction = "Check deploy status and postgres weekly plan",
            State = JobState.On,
            NextRunAt = JobTestData.MondayAt8NewYork,
        };
        await f.InsertJobsAsync(job);

        var callsBefore = f.Model.Calls.Count;
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ =>
            f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/jobs/{job.Id}/run");
                s.StatusCodeShouldBe(202);
            })));

        f.Model.Calls.Count.ShouldBeGreaterThan(callsBefore);
        var jobCall = f.Model.Calls[^1];
        jobCall.ShouldContain(m => m.Role == ChatRole.User && m.Text.Contains("Jeff deploys appsvr2 over SSH."));
        jobCall.ShouldContain(m => m.Role == ChatRole.User && m.Text.Contains("Room G deploys Postgres 16 weekly."));
    }

    [Fact]
    public async Task memory_search_finds_learned_memories_and_memory_forget_forgets_one()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search, MemoryTools.Forget]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var amandaPrivate = await f.PrivateRoomAsync(fam.Amanda);
        var amandaThread = await f.StartThreadAsync(fam.Amanda, amandaPrivate);
        var pjMsg = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "Ella starts college in August.");
        var amandaMsg = await f.SeedMessageAsync(amandaThread, fam.Amanda, "Amanda goes to college reunion.");
        var now = f.Clock.GetUtcNow();

        var learnedId = Guid.NewGuid();
        var otherPersonMemId = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new LearnedMemory
            {
                Id = learnedId, OrgId = orgId, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
                Text = "Ella starts college in August.", Sources = [pjMsg], About = fam.Jeff, At = now,
            });
            s.Insert(new LearnedMemory
            {
                Id = otherPersonMemId, OrgId = orgId, Agent = "jules", Home = $"person:{fam.Amanda}", ThreadId = amandaThread,
                Text = "Amanda college reunion", Sources = [amandaMsg], About = fam.Amanda, At = now,
            });
            await s.SaveChangesAsync();
        }

        var jeffWhere = new Where(orgId, fam.PJ, fam.Jeff, [fam.Jeff]);
        var searchReply = (await f.ExecutedListAsync(jeffWhere.ListCall(MemoryTools.Search, JsonSerializer.Serialize(new { query = "college" })))).Content;
        searchReply.ShouldContain(learnedId.ToString());
        searchReply.ShouldContain("Ella starts college in August.");
        searchReply.ShouldNotContain(otherPersonMemId.ToString());

        // Forgetting an id outside HomesFor -> "no memory" failure
        var outsideForget = await f.ExecutedListAsync(jeffWhere.ListCall(MemoryTools.Forget, JsonSerializer.Serialize(new { id = otherPersonMemId })));
        outsideForget.Outcome.ShouldBe(ToolOutcome.Failed);
        outsideForget.Content.ShouldContain("no memory");

        // Forgetting Jeff's learned memory -> row deleted, ForgottenSource written per source
        var forgetReply = await f.ExecutedListAsync(jeffWhere.ListCall(MemoryTools.Forget, JsonSerializer.Serialize(new { id = learnedId })));
        forgetReply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        forgetReply.Content.ShouldBe("Forgotten.");

        await using var q = f.Query();
        (await q.LoadAsync<LearnedMemory>(learnedId)).ShouldBeNull();
        (await q.LoadAsync<ForgottenSource>(ForgottenSource.IdFor("jules", pjMsg))).ShouldNotBeNull();
    }
}
