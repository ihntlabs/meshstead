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

    [Fact]
    public async Task a_room_recalls_what_its_people_shared_in_another_room()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var bob = (await f.AddPersonAsync(fam.Jeff, "Bob")).PersonId;
        var b = await f.CreateSharedRoomAsync(fam.Jeff, "B", [fam.Jeff], ["jules"]);
        var c = await f.CreateSharedRoomAsync(fam.Jeff, "C", [fam.Jeff, bob], ["jules"]);
        var bThread = await f.StartThreadAsync(fam.Jeff, b);
        var cThread = await f.StartThreadAsync(fam.Jeff, c);
        var gMsg = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "We ship on Fridays.");
        var bMsg = await f.SeedMessageAsync(bThread, fam.Jeff, "I water the plants.");
        var now = f.Clock.GetUtcNow();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = orgId, Agent = "jules", Home = $"room:{fam.G}", ThreadId = fam.GThread,
                Text = "The team ships on Fridays.", Sources = [gMsg], At = now.AddMinutes(-3) });
            s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = orgId, Agent = "jules", Home = $"room:{b}", ThreadId = bThread,
                Text = "Jeff waters the plants.", Sources = [bMsg], At = now.AddMinutes(-3) });
            s.Insert(new Memory { Id = Guid.NewGuid(), OrgId = orgId, Scope = $"room:{fam.G}", Agent = "jules", SavedBy = fam.Jeff,
                Text = "Standup is at 9.", At = now.AddMinutes(-2) });
            s.Insert(new Memory { Id = Guid.NewGuid(), OrgId = orgId, Scope = $"room:{fam.G}", Agent = "scout", SavedBy = fam.Jeff,
                Text = "Scout note ZQX.", At = now.AddMinutes(-2) });
            await s.SaveChangesAsync();
        }

        // B's only person is Jeff, who is in G: B is given G's fact and jules's G note, not scout's, and is not narrowed.
        await f.PostAndWaitAsync(fam.Jeff, bThread, "@jules what do you know about the team and the plants?");
        var bCall = f.Model.Calls[^1];
        bCall.ShouldContain(m => m.Text.Contains("The team ships on Fridays."));
        bCall.ShouldContain(m => m.Text.Contains("Standup is at 9."));
        bCall.ShouldNotContain(m => m.Text.Contains("Scout note ZQX."));
        (await f.ThreadEventsAsync(bThread)).OfType<TurnStepDecided>().Last().ReadPrivate.ShouldBeFalse();
        (await f.AgentMessagesAsync(bThread)).Last().Scope.ShouldBe($"room:{b}", "another room's memory does not narrow the reply");

        // C has Bob, who is not in G: nothing of G's. G has Amanda and Gus, who are not in B: nothing of B's.
        await f.PostAndWaitAsync(fam.Jeff, cThread, "@jules what do you know about the team?");
        f.Model.Calls[^1].ShouldNotContain(m => m.Text.Contains("The team ships on Fridays.") || m.Text.Contains("Standup is at 9."));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules who waters the plants?");
        f.Model.Calls[^1].ShouldNotContain(m => m.Text.Contains("Jeff waters the plants."));

        // Jeff's private fact reaches B, where he is the only person, and narrows what B is given back.
        var pjMsg = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "I am planning a surprise party.");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = orgId, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
                Text = "Jeff is planning a surprise party.", Sources = [pjMsg], About = fam.Jeff, At = now.AddMinutes(-1) });
            await s.SaveChangesAsync();
        }
        await f.PostAndWaitAsync(fam.Jeff, bThread, "@jules any plans?");
        f.Model.Calls[^1].ShouldContain(m => m.Text.Contains("Jeff is planning a surprise party."));
        (await f.ThreadEventsAsync(bThread)).OfType<TurnStepDecided>().Last().ReadPrivate.ShouldBeTrue();
        (await f.AgentMessagesAsync(bThread)).Last().Scope.ShouldBe($"person:{fam.Jeff}", "a person's own memory narrows the reply to them");
        var found = await f.ExecutedListAsync(new Where(orgId, b, fam.Jeff, [fam.Jeff]).ListCall(MemoryTools.Search, JsonSerializer.Serialize(new { query = "party" })));
        found.Content.ShouldContain("surprise party");
        found.Scope.ShouldBe($"person:{fam.Jeff}", "a search that finds a private fact is narrowed to its person");
    }

    [Fact]
    public async Task a_basic_memory_follows_its_person_into_their_rooms()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search, MemoryTools.Forget]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var finnMsg = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "Finn turns 4 in December.");
        var bossMsg = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "I am tired of my boss.");
        var now = f.Clock.GetUtcNow();
        var note = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = orgId, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
                Text = "Finn turns 4 in December.", Sources = [finnMsg], About = fam.Jeff, Basic = true, At = now.AddMinutes(-2) });
            s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = orgId, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
                Text = "Jeff is tired of his boss.", Sources = [bossMsg], About = fam.Jeff, At = now.AddMinutes(-1) });
            s.Insert(new Memory { Id = note, OrgId = orgId, Scope = $"person:{fam.Jeff}", Agent = "jules", SavedBy = fam.Jeff,
                Text = "Jeff's dog is Biscuit.", Basic = true, ThreadId = fam.PJThread, At = now });
            await s.SaveChangesAsync();
        }

        // In G, with Jeff listening: the basic fact on his card and the basic note, never the private fact, and the reply stays the room's.
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what do you know about me?");
        var call = f.Model.Calls[^1];
        call.ShouldContain(m => m.Text.Contains("Jeff: Finn turns 4 in December."));
        call.ShouldContain(m => m.Text.Contains("Jeff's dog is Biscuit."));
        call.ShouldNotContain(m => m.Text.Contains("tired of his boss"));
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStepDecided>().Last().ReadPrivate.ShouldBeFalse();

        var inG = new Where(orgId, fam.G, fam.Amanda, [fam.Jeff, fam.Amanda]);
        async Task<string> SearchAsync(Where where) =>
            (await f.ExecutedListAsync(where.ListCall(MemoryTools.Search, JsonSerializer.Serialize(new { query = "" })))).Content;
        var found = await SearchAsync(inG);
        found.ShouldContain("Finn turns 4");
        found.ShouldContain("Biscuit");

        // Usable in G is not Amanda's to forget: only Jeff forgets his own.
        var forget = await f.ExecutedListAsync(inG.ListCall(MemoryTools.Forget, JsonSerializer.Serialize(new { id = note })));
        forget.Content.ShouldBe("There is no memory with that id here.");
        await using (var q = f.Query())
            (await q.LoadAsync<Memory>(note)).ShouldNotBeNull();

        // Never in someone else's private chat, even were Jeff counted in it: by its id with Amanda alone listening, and by the
        // org's private rooms with both pinned.
        var amandasId = Room.PrivateRoomId(new PersonId(fam.Amanda), new AgentId("jules"));
        OrgSnapshot Members(IReadOnlySet<RoomId>? privateRooms) => new(new OrgId(orgId), new Dictionary<PersonId, OrgRole>(),
            new Dictionary<RoomId, IReadOnlySet<PersonId>> { [new RoomId(amandasId)] = new HashSet<PersonId> { new(fam.Amanda), new(fam.Jeff) } },
            [], PrivateRooms: privateRooms);
        TurnContext InAmandas(params Guid[] audience) => new(new OrgId(orgId), new RoomId(amandasId), new ThreadId(Guid.NewGuid()), new PersonId(fam.Amanda),
            audience.Select(p => new PersonId(p)).ToHashSet(), new AgentId("jules"), null, [], new TurnId(Guid.NewGuid()));
        LearnedStore.BasicPeople(InAmandas(fam.Amanda), Members(null)).ShouldBeEmpty();
        LearnedStore.BasicPeople(InAmandas(fam.Amanda, fam.Jeff), Members(new HashSet<RoomId> { new(amandasId) })).ShouldBeEmpty();

        // Jeff leaves G; the audience is still pinned to both, and the room as the step reads it decides.
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new { personId = fam.Amanda }).ToUrl($"/api/rooms/{fam.G}/owner"); s.StatusCodeShouldBe(204); });
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Amanda }).ToUrl($"/api/rooms/{fam.G}/people"); s.StatusCodeShouldBe(204); });
        var gone = await SearchAsync(inG);
        gone.ShouldNotContain("Finn");
        gone.ShouldNotContain("Biscuit");
        gone.ShouldNotContain("boss");
    }

    [Fact]
    public async Task a_note_saved_after_reading_something_tagged_is_never_basic()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        await f.TagRuleAsync(fam.Jeff, "jeff-mail", fam.Jeff);
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new Memory { Id = Guid.NewGuid(), OrgId = orgId, Scope = $"person:{fam.Jeff}", Agent = "jules", SavedBy = fam.Jeff,
                Text = "Jeff flies to Denver on Friday.", Basic = true, Tags = ["jeff-mail"], ThreadId = fam.PJThread, At = f.Clock.GetUtcNow() });
            await s.SaveChangesAsync();
        }

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules any plans this week?");
        f.Model.Calls[^1].ShouldNotContain(m => m.Text.Contains("Denver"));
    }

    [Fact]
    public async Task a_basic_fact_replaced_by_a_private_one_stops_following_its_person()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var elm = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "We live on Elm Street.");
        var oak = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "We moved to Oak Avenue, keep that between us.");
        Guid old = Guid.NewGuid(), replacer = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new LearnedMemory { Id = old, OrgId = orgId, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
                Text = "Jeff lives on Elm Street.", Sources = [elm], About = fam.Jeff, Basic = true, ReplacedBy = replacer, At = f.Clock.GetUtcNow().AddMinutes(-1) });
            s.Insert(new LearnedMemory { Id = replacer, OrgId = orgId, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
                Text = "Jeff moved to Oak Avenue.", Sources = [oak], About = fam.Jeff, At = f.Clock.GetUtcNow() });
            await s.SaveChangesAsync();
        }

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules where does Jeff live?");
        f.Model.Calls[^1].ShouldNotContain(m => m.Text.Contains("Elm Street") || m.Text.Contains("Oak Avenue"));
    }

    [Fact]
    public async Task what_was_said_in_a_room_stays_for_someone_added_later()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var gMsg = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "The cabin key is under the blue pot.");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = orgId, Agent = "jules", Home = $"room:{fam.G}", ThreadId = fam.GThread,
                Text = "The cabin key is under the blue pot.", Sources = [gMsg], At = f.Clock.GetUtcNow() });
            await s.SaveChangesAsync();
        }

        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff, fam.Amanda, fam.Gus }).ToUrl($"/api/rooms/{fam.G}/people"); s.StatusCodeShouldBe(204); });
        await f.PostAndWaitAsync(fam.Gus, fam.GThread, "@jules where is the cabin key?");
        f.Model.Calls[^1].ShouldContain(m => m.Text.Contains("The cabin key is under the blue pot."));
    }

    [Fact]
    public void a_room_whose_people_changed_since_the_turn_began_uses_who_is_there_now()
    {
        // The audience was pinned when the turn began ({Jeff}); Bob has joined B since. The snapshot read for the step decides.
        Guid jeff = Guid.NewGuid(), bob = Guid.NewGuid(), amanda = Guid.NewGuid(), g = Guid.NewGuid(), b = Guid.NewGuid();
        var ctx = new TurnContext(new OrgId(Guid.NewGuid()), new RoomId(b), new ThreadId(Guid.NewGuid()), new PersonId(jeff),
            new HashSet<PersonId> { new(jeff) }, new AgentId("jules"), null, [new Initiator(InitiatorKind.Person, jeff.ToString())], new TurnId(Guid.NewGuid()));
        OrgSnapshot Snapshot(params Guid[] inB) => new(ctx.Org, new Dictionary<PersonId, OrgRole>(),
            new Dictionary<RoomId, IReadOnlySet<PersonId>>
            {
                [new RoomId(g)] = new HashSet<PersonId> { new(jeff), new(amanda) },
                [new RoomId(b)] = inB.Select(p => new PersonId(p)).ToHashSet(),
            }, [], PrivateRooms: new HashSet<RoomId>());

        LearnedStore.HomesFor(ctx, Snapshot(jeff)).ShouldBe([$"room:{b}", $"room:{g}", $"person:{jeff}"], ignoreOrder: true);
        LearnedStore.HomesFor(ctx, Snapshot(jeff, bob)).ShouldBe([$"room:{b}"]);
    }
}
