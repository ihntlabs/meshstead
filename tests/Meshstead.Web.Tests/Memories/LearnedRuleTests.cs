using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Memories;

[Collection("meshstead")]
public class LearnedRuleTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<OrgSnapshot> OrgAsync(Guid orgId)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>().GetAsync(new OrgId(orgId), CancellationToken.None);
    }

    private async Task<Recalled> RecallAsync(TurnContext ctx, OrgSnapshot org, string query = "", float[]? vector = null, string? key = null, bool cards = true)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<LearnedStore>();
        return await store.RecallAsync(ctx, org, query, vector, key, CancellationToken.None, cards);
    }

    private async Task<Guid> StoreLearnedAsync(LearnedMemory memory)
    {
        if (memory.Id == Guid.Empty) memory.Id = Guid.NewGuid();
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Insert(memory);
        await session.SaveChangesAsync();
        return memory.Id;
    }

    private static TurnContext Turn(Guid org, Guid room, Guid thread, Guid speaker, Guid[] audience, string agent = "jules") =>
        new(new OrgId(org), new RoomId(room), new ThreadId(thread), new PersonId(speaker),
            audience.Select(p => new PersonId(p)).ToHashSet(), new AgentId(agent), null, [], new TurnId(Guid.NewGuid()));

    [Fact]
    public async Task where_a_memory_may_be_used()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        await f.CreateAgentAsync(fam.Jeff, id: "scout", displayName: "Scout");
        var amandaPrivate = await f.PrivateRoomAsync(fam.Amanda);
        var amandaPrivateThread = await f.StartThreadAsync(fam.Amanda, amandaPrivate);

        var pjMsg = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "My dog is named Rex.");
        var gMsg = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "We deploy on Tuesdays.");
        var now = f.Clock.GetUtcNow();

        // Private M1 (Jeff / jules)
        var m1 = await StoreLearnedAsync(new LearnedMemory
        {
            OrgId = orgId,
            Agent = "jules",
            Home = $"person:{fam.Jeff}",
            ThreadId = fam.PJThread,
            Text = "Jeff's dog is named Rex.",
            Sources = [pjMsg],
            About = fam.Jeff,
            At = now.AddMinutes(-2),
        });

        // Room M2 (G / jules) and a separate copy for agent scout
        var m2 = await StoreLearnedAsync(new LearnedMemory
        {
            OrgId = orgId,
            Agent = "jules",
            Home = $"room:{fam.G}",
            ThreadId = fam.GThread,
            Text = "The team deploys on Tuesdays.",
            Sources = [gMsg],
            At = now.AddMinutes(-1),
        });
        await StoreLearnedAsync(new LearnedMemory
        {
            OrgId = orgId,
            Agent = "scout",
            Home = $"room:{fam.G}",
            ThreadId = fam.GThread,
            Text = "Scout copy: team deploys on Tuesdays.",
            Sources = [gMsg],
            At = now,
        });

        var org = await OrgAsync(orgId);

        // Private M1 -> used in PJ, not in G. Room M2 -> used in PJ and G {Jeff, Amanda}.
        (await RecallAsync(Turn(orgId, fam.PJ, fam.PJThread, fam.Jeff, [fam.Jeff]), org)).Memories.Select(m => m.Id)
            .ShouldBe([m2, m1]);
        (await RecallAsync(Turn(orgId, fam.G, fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda]), org)).Memories.Select(m => m.Id)
            .ShouldBe([m2]);

        // Gus joins G -> G has {Jeff, Amanda, Gus}; M2 still used in G for jules, never scout's copy.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new[] { fam.Jeff, fam.Amanda, fam.Gus }).ToUrl($"/api/rooms/{fam.G}/people");
            s.StatusCodeShouldBe(204);
        });
        org = await OrgAsync(orgId);
        (await RecallAsync(Turn(orgId, fam.G, fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda, fam.Gus]), org)).Memories.Select(m => m.Id)
            .ShouldBe([m2]);

        // Amanda leaves G -> M2 must no longer be usable in Amanda's private chat.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Url($"/api/rooms/{fam.G}/leave");
            s.StatusCodeShouldBe(204);
        });
        org = await OrgAsync(orgId);
        (await RecallAsync(Turn(orgId, amandaPrivate, amandaPrivateThread, fam.Amanda, [fam.Amanda]), org)).Memories
            .ShouldBeEmpty();
    }

    [Fact]
    public async Task a_hidden_memory_changes_nothing_a_listener_is_given()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new[] { "jules" }).ToUrl($"/api/rooms/{fam.G}/agents");
            s.StatusCodeShouldBe(204);
        });

        var otherRoom = await f.CreateSharedRoomAsync(fam.Jeff, "Other", [fam.Jeff], ["jules"]);
        var otherThread = await f.StartThreadAsync(fam.Jeff, otherRoom);
        var closedThread = await f.StartThreadAsync(fam.Jeff, fam.G);

        var baseTime = f.Clock.GetUtcNow().AddDays(-20);
        var visibleMsg = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "Deploy notes in G");
        var visibleIds = new List<Guid>();
        for (var i = 0; i < 15; i++)
        {
            visibleIds.Add(await StoreLearnedAsync(new LearnedMemory
            {
                OrgId = orgId,
                Agent = "jules",
                Home = $"room:{fam.G}",
                ThreadId = fam.GThread,
                Text = $"We deploy service {i} on Postgres 16.",
                Sources = [visibleMsg],
                About = fam.Jeff,
                At = baseTime.AddHours(i),
            }));
        }

        var org = await OrgAsync(orgId);
        var turn = Turn(orgId, fam.G, fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda]);
        var baseline = await RecallAsync(turn, org, query: "deploy");
        baseline.Memories.Count.ShouldBe(LearnedStore.MaxRecall);
        var baselineIds = baseline.Memories.Select(m => m.Id).ToList();
        var baselineCardIds = baseline.Cards.ToDictionary(kv => kv.Key, kv => kv.Value.Select(m => m.Id).ToList());

        async Task AssertMatchesBaselineAsync(string label)
        {
            var currentOrg = await OrgAsync(orgId);
            var actual = await RecallAsync(turn, currentOrg, query: "deploy");
            actual.Memories.Select(m => m.Id).ToList().ShouldBe(baselineIds, label);
            actual.Cards.Keys.ShouldBe(baselineCardIds.Keys, label);
            foreach (var person in baselineCardIds.Keys)
                actual.Cards[person].Select(m => m.Id).ToList().ShouldBe(baselineCardIds[person], label);
        }

        // Case 1: another room's memory (would score highest by text+recency)
        var otherMsg = await f.SeedMessageAsync(otherThread, fam.Jeff, "Deploy everything");
        await StoreLearnedAsync(new LearnedMemory
        {
            OrgId = orgId,
            Agent = "jules",
            Home = $"room:{otherRoom}",
            ThreadId = otherThread,
            Text = "Deploy deploy deploy immediately",
            Sources = [otherMsg],
            About = fam.Jeff,
            At = baseTime.AddDays(10),
        });
        await AssertMatchesBaselineAsync("another room's memory");

        // Case 2: Jeff's private memory (would score highest)
        var privMsg = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "Deploy private key");
        await StoreLearnedAsync(new LearnedMemory
        {
            OrgId = orgId,
            Agent = "jules",
            Home = $"person:{fam.Jeff}",
            ThreadId = fam.PJThread,
            Text = "Deploy deploy private target",
            Sources = [privMsg],
            About = fam.Jeff,
            At = baseTime.AddDays(11),
        });
        await AssertMatchesBaselineAsync("Jeff's private memory");

        // Case 3: memory whose thread is closed (marked deleted), even stored under room G
        var closedMsg = await f.SeedMessageAsync(closedThread, fam.Jeff, "Deploy closed thread");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Events.Append(closedThread, new ThreadClosed(fam.Jeff, DateTimeOffset.UtcNow));
            await s.SaveChangesAsync();
        }
        await StoreLearnedAsync(new LearnedMemory
        {
            OrgId = orgId,
            Agent = "jules",
            Home = $"room:{fam.G}",
            ThreadId = closedThread,
            Text = "Deploy deploy closed chat secret",
            Sources = [closedMsg],
            About = fam.Jeff,
            At = baseTime.AddDays(12),
        });
        await AssertMatchesBaselineAsync("closed chat's memory");

        // Case 4: memory with no sources
        await StoreLearnedAsync(new LearnedMemory
        {
            OrgId = orgId,
            Agent = "jules",
            Home = $"room:{fam.G}",
            ThreadId = fam.GThread,
            Text = "Deploy deploy unsourced row",
            Sources = [],
            About = fam.Jeff,
            At = baseTime.AddDays(13),
        });
        await AssertMatchesBaselineAsync("unsourced memory");

        // Case 5: a hidden memory (tagged private for Jeff only) replacing the top visible one -> visible one MUST remain visible.
        var taggedMsg = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "Deploy confidential update", tags: ["work"]);
        await f.WorkTagRuleAsync(fam.Jeff);
        var hiddenReplacer = await StoreLearnedAsync(new LearnedMemory
        {
            OrgId = orgId,
            Agent = "jules",
            Home = $"room:{fam.G}",
            ThreadId = fam.GThread,
            Text = "Deploy on Postgres 17",
            Sources = [taggedMsg],
            About = fam.Jeff,
            At = baseTime.AddDays(14),
        });
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var target = (await s.LoadAsync<LearnedMemory>(baselineIds[0]))!;
            target.ReplacedBy = hiddenReplacer;
            s.Update(target);
            await s.SaveChangesAsync();
        }
        await AssertMatchesBaselineAsync("hidden replacer on visible memory");

        // Case 6: a basic fact of Jeff's kept from his deleted private chat is for him alone, never a room's, even with him listening.
        await StoreLearnedAsync(new LearnedMemory
        {
            OrgId = orgId,
            Agent = "jules",
            Home = $"person:{fam.Jeff}",
            ThreadId = Guid.NewGuid(),
            Text = "Deploy deploy kept basic fact",
            Sources = [privMsg],
            About = fam.Jeff,
            Basic = true,
            KnownTo = [fam.Jeff],
            At = baseTime.AddDays(15),
        });
        await AssertMatchesBaselineAsync("a kept basic fact");
    }

    [Fact]
    public async Task deleting_a_chat_or_room_deletes_what_was_learned_from_it()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var pjMsg = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "Remember private X.");
        var gMsg = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "Remember room Y.");

        var pjMem = await StoreLearnedAsync(new LearnedMemory
        {
            OrgId = orgId,
            Agent = "jules",
            Home = $"person:{fam.Jeff}",
            ThreadId = fam.PJThread,
            Text = "Jeff likes espresso.",
            Sources = [pjMsg],
            At = f.Clock.GetUtcNow(),
        });
        var gMem = await StoreLearnedAsync(new LearnedMemory
        {
            OrgId = orgId,
            Agent = "jules",
            Home = $"room:{fam.G}",
            ThreadId = fam.GThread,
            Text = "Room uses Vitest.",
            Sources = [gMsg],
            At = f.Clock.GetUtcNow(),
        });

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new ForgottenSource
            {
                Id = ForgottenSource.IdFor("jules", pjMsg),
                OrgId = orgId,
                Agent = "jules",
                MessageId = pjMsg,
                ThreadId = fam.PJThread,
                At = f.Clock.GetUtcNow(),
            });
            s.Insert(new MemoryLearning
            {
                Id = MemoryLearning.IdFor(fam.PJThread, "jules"),
                ThreadId = fam.PJThread,
                Agent = "jules",
                Outcome = MemoryLearning.Done,
                UpToVersion = 1,
            });
            await s.SaveChangesAsync();
        }

        // Delete PJThread via HTTP endpoint -> erases PJThread's LearnedMemory, ForgottenSource, and MemoryLearning claim
        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ =>
            f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Delete.Url($"/api/threads/{fam.PJThread}?forgetLearned=true");
                s.StatusCodeShouldBe(202);
            })));

        await using (var q = f.Query())
        {
            (await q.LoadAsync<LearnedMemory>(pjMem)).ShouldBeNull();
            (await q.LoadAsync<ForgottenSource>(ForgottenSource.IdFor("jules", pjMsg))).ShouldBeNull();
            (await q.LoadAsync<MemoryLearning>(MemoryLearning.IdFor(fam.PJThread, "jules"))).ShouldBeNull();
            (await q.LoadAsync<LearnedMemory>(gMem)).ShouldNotBeNull();
        }

        // Delete room G -> erases remaining learned memories with Home = room:{G}
        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ =>
            f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Delete.Url($"/api/rooms/{fam.G}?forgetLearned=true");
                s.StatusCodeShouldBe(202);
            })));

        await using (var q = f.Query())
        {
            (await q.LoadAsync<LearnedMemory>(gMem)).ShouldBeNull();
        }
    }

    [Fact]
    public async Task a_deleted_chat_keeps_what_was_learned_for_those_who_could_read_it()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var bob = (await f.AddPersonAsync(fam.Jeff, "Bob")).PersonId;
        var r = await f.CreateSharedRoomAsync(fam.Jeff, "R", [fam.Jeff, fam.Amanda], ["jules"]);
        var c = await f.CreateSharedRoomAsync(fam.Jeff, "C", [fam.Jeff, bob], ["jules"]);
        var r2 = await f.CreateSharedRoomAsync(fam.Jeff, "R2", [fam.Jeff, fam.Amanda], ["jules"]);
        var rThread = await f.StartThreadAsync(fam.Jeff, r);
        var r2Thread = await f.StartThreadAsync(fam.Jeff, r2);
        var rMsg = await f.SeedMessageAsync(rThread, fam.Amanda, "We ship on Fridays.");
        var r2Msg = await f.SeedMessageAsync(r2Thread, fam.Amanda, "Retros are on Mondays.");
        var kept = await StoreLearnedAsync(new LearnedMemory { OrgId = orgId, Agent = "jules", Home = $"room:{r}", ThreadId = rThread,
            Text = "The team ships on Fridays.", Sources = [rMsg], At = f.Clock.GetUtcNow() });
        var keptRoom = await StoreLearnedAsync(new LearnedMemory { OrgId = orgId, Agent = "jules", Home = $"room:{r2}", ThreadId = r2Thread,
            Text = "Retros are on Mondays.", Sources = [r2Msg], At = f.Clock.GetUtcNow() });

        async Task DeleteAsync(string url) =>
            await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ =>
                f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Delete.Url(url); s.StatusCodeShouldBe(202); })));
        async Task<bool> GivenAsync(Guid person, Guid thread, string text)
        {
            await f.PostAndWaitAsync(person, thread, "@jules what do you know about shipping and retros?");
            return f.Model.Calls[^1].Any(m => m.Text.Contains(text));
        }

        await DeleteAsync($"/api/threads/{rThread}");
        await using (var q = f.Query())
            (await q.LoadAsync<LearnedMemory>(kept)).ShouldNotBeNull().KnownTo.ShouldBe([fam.Jeff, fam.Amanda], ignoreOrder: true);

        (await GivenAsync(fam.Jeff, fam.PJThread, "The team ships on Fridays.")).ShouldBeTrue("Jeff could read it");
        (await GivenAsync(fam.Jeff, await f.StartThreadAsync(fam.Jeff, c), "The team ships on Fridays.")).ShouldBeFalse("Bob could not");
        // Bob joins R itself: the chat it came from is gone, and he never could read it.
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff, fam.Amanda, bob }).ToUrl($"/api/rooms/{r}/people"); s.StatusCodeShouldBe(204); });
        (await GivenAsync(fam.Jeff, await f.StartThreadAsync(fam.Jeff, r), "The team ships on Fridays.")).ShouldBeFalse("a later member never gets it");

        // Settings: Amanda sees it, from a deleted chat, and can forget it.
        var list = await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url("/api/me/learned"); s.StatusCodeShouldBe(200); });
        var row = JsonDocument.Parse(await list.ReadAsTextAsync()).RootElement.EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == kept);
        row.GetProperty("from").GetProperty("kind").GetString().ShouldBe("deleted");
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Delete.Url($"/api/me/learned/{kept}"); s.StatusCodeShouldBe(204); });
        await using (var q = f.Query())
            (await q.LoadAsync<LearnedMemory>(kept)).ShouldBeNull();

        // A whole room deleted with the default keeps its facts too, for its people then.
        await DeleteAsync($"/api/rooms/{r2}");
        await using (var q = f.Query())
            (await q.LoadAsync<LearnedMemory>(keptRoom)).ShouldNotBeNull().KnownTo.ShouldBe([fam.Jeff, fam.Amanda], ignoreOrder: true);
    }

    [Fact]
    public async Task a_deleted_private_chats_fact_still_narrows_under_everyone_here()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var b = await f.CreateSharedRoomAsync(fam.Jeff, "B", [fam.Jeff], ["jules"]);
        var bThread = await f.StartThreadAsync(fam.Jeff, b);
        var pjMsg = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "I am planning a surprise party.");
        await StoreLearnedAsync(new LearnedMemory { OrgId = orgId, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
            Text = "Jeff is planning a surprise party.", Sources = [pjMsg], About = fam.Jeff, At = f.Clock.GetUtcNow() });
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new { everyone = true }).ToUrl("/api/admin/memory-reach"); s.StatusCodeShouldBe(204); });
        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ =>
            f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Delete.Url($"/api/threads/{fam.PJThread}"); s.StatusCodeShouldBe(202); })));

        await f.PostAndWaitAsync(fam.Jeff, bThread, "@jules any plans?");
        f.Model.Calls[^1].ShouldContain(m => m.Text.Contains("Jeff is planning a surprise party."));
        (await f.AgentMessagesAsync(bThread)).Last().Scope.ShouldBe($"person:{fam.Jeff}", "its audience is still Jeff alone");
    }

    [Fact]
    public async Task forgetting_a_head_or_middle_replacement_relinks_predecessors()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var msg1 = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "Postgres 15");
        var msg2 = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "Postgres 16");
        var msg3 = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "Postgres 17");
        var now = f.Clock.GetUtcNow();

        var m3 = await StoreLearnedAsync(new LearnedMemory
        {
            OrgId = orgId, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
            Text = "Uses Postgres 17", Sources = [msg3], At = now,
        });
        var m2 = await StoreLearnedAsync(new LearnedMemory
        {
            OrgId = orgId, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
            Text = "Uses Postgres 16", Sources = [msg2], ReplacedBy = m3, At = now.AddMinutes(-1),
        });
        var m1 = await StoreLearnedAsync(new LearnedMemory
        {
            OrgId = orgId, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
            Text = "Uses Postgres 15", Sources = [msg1], ReplacedBy = m2, At = now.AddMinutes(-2),
        });

        // Forget middle node m2 -> m1 must re-link to m3 (so m1 stays suppressed behind active head m3!)
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var stream = await s.Events.FetchForExclusiveWriting<ConversationThread>(fam.PJThread);
            stream.Aggregate.ShouldNotBeNull();
            var loaded = (await s.LoadAsync<LearnedMemory>(m2))!;
            await LearnedStore.ForgetAsync(s, loaded, now, CancellationToken.None);
            await s.SaveChangesAsync();
        }

        await using (var q = f.Query())
        {
            (await q.LoadAsync<LearnedMemory>(m2)).ShouldBeNull();
            (await q.LoadAsync<LearnedMemory>(m1))!.ReplacedBy.ShouldBe(m3);
            (await q.LoadAsync<ForgottenSource>(ForgottenSource.IdFor("jules", msg2))).ShouldNotBeNull();
        }

        var org = await OrgAsync(orgId);
        var turn = Turn(orgId, fam.PJ, fam.PJThread, fam.Jeff, [fam.Jeff]);
        (await RecallAsync(turn, org)).Memories.Select(m => m.Id).ShouldBe([m3]);

        // Forget head node m3 -> m1.ReplacedBy becomes null (resurfaced for learner / recall)
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            await s.Events.FetchForExclusiveWriting<ConversationThread>(fam.PJThread);
            var loaded = (await s.LoadAsync<LearnedMemory>(m3))!;
            await LearnedStore.ForgetAsync(s, loaded, now, CancellationToken.None);
            await s.SaveChangesAsync();
        }

        await using (var q = f.Query())
            (await q.LoadAsync<LearnedMemory>(m1))!.ReplacedBy.ShouldBeNull();

        (await RecallAsync(turn, org)).Memories.Select(m => m.Id).ShouldBe([m1]);
    }

    [Fact]
    public async Task a_memory_with_multiple_sources_requires_all_of_them_to_be_readable()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var gMsg = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "Shared note");
        var pjMsg = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "Private note");

        var combined = await StoreLearnedAsync(new LearnedMemory
        {
            OrgId = orgId,
            Agent = "jules",
            Home = $"room:{fam.G}",
            ThreadId = fam.GThread,
            Text = "Fact combining shared and private sources.",
            Sources = [gMsg, pjMsg],
            At = f.Clock.GetUtcNow(),
        });

        var org = await OrgAsync(orgId);
        // Shared room {Jeff, Amanda}: Amanda cannot read pjMsg -> must not be usable.
        (await RecallAsync(Turn(orgId, fam.G, fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda]), org)).Memories
            .ShouldBeEmpty();
        // Private PJ {Jeff}: Jeff can read both gMsg and pjMsg -> usable.
        (await RecallAsync(Turn(orgId, fam.PJ, fam.PJThread, fam.Jeff, [fam.Jeff]), org)).Memories
            .Select(m => m.Id).ShouldBe([combined]);
    }
}
