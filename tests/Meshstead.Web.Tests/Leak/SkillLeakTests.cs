using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Skills;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;
using static Meshstead.Web.Tests.SkillTestData;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// Leak suite, skills: a skill reaches a conversation (its index and its view) only where <see cref="SkillReach.Usable"/> says
/// so for everyone who hears it, and what is not usable reads as not found.
/// </summary>
[Collection("meshstead")]
public class SkillLeakTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static IEnumerable<string> Names(IEnumerable<SkillIndexLine> index) => index.Select(l => l.Name);

    [Fact]
    public async Task the_index_lists_only_skills_usable_in_this_conversation()
    {
        var w = await f.SkillWorldAsync();
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.PrivateA), "private-notes", "body", privateTo: w.MemberA);
        // Another agent's skill in a room this agent is in too.
        await f.SeedSkillAsync(w.Org, SkillWorld.OtherAgent, ReachOf(w.Shared), "other-agents", "body");

        // Control: in its own room, it is listed.
        Names(await f.SkillIndexAsync(Use(w.Org, SkillWorld.Agent, w.PrivateA, w.MemberA))).ShouldBe(["private-notes"]);

        // Not in another member's private room, nor in a shared room, nor in another agent's index.
        Names(await f.SkillIndexAsync(Use(w.Org, SkillWorld.Agent, w.PrivateB, w.MemberB))).ShouldBeEmpty();
        Names(await f.SkillIndexAsync(Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA, w.MemberB))).ShouldBeEmpty();
        Names(await f.SkillIndexAsync(Use(w.Org, SkillWorld.OtherAgent, w.PrivateA, w.MemberA))).ShouldBeEmpty("another agent's index, in the same room");
        // Control: the other agent's own skill is in its own index, and not in this agent's (shared room above).
        Names(await f.SkillIndexAsync(Use(w.Org, SkillWorld.OtherAgent, w.Shared, w.MemberA, w.MemberB))).ShouldBe(["other-agents"]);
    }

    // Markers a skill saved in member A's private chat holds in its name, its description and its body.
    private const string NameMarker = "quokka-ledger";
    private const string DescriptionMarker = "Marker description: tangerine lighthouse";
    private const string BodyMarker = "Marker body: 1. Open the walnut vault.";

    private static readonly string[] SkillToolNames = [SkillTools.View, SkillTools.Manage];

    private static FakeCall SaveMarkers(string id) => new(id, SkillTools.Manage,
        JsonSerializer.Serialize(new { action = "create", name = NameMarker, description = DescriptionMarker, body = BodyMarker }));

    private static FakeCall ViewMarkers(string id) => new(id, SkillTools.View, JsonSerializer.Serialize(new { name = NameMarker }));

    /// <summary>Member A's private chat saves the marked skill through skill_manage, as the agent would.</summary>
    private async Task SaveFromPrivateChatAsync(SkillWorld w)
    {
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA);
        f.Model.Script(new FakeStep(Calls: [SaveMarkers("c1")]), new FakeStep("Saved."));
        await f.PostAndWaitAsync(w.MemberA, thread, "Remember how to open the vault.");
        (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem().Outcome.ShouldBe(ToolOutcome.Succeeded);
    }

    /// <summary>
    /// A turn by <paramref name="person"/> in <paramref name="room"/> that asks to view the marked skill. Returns its view's result and
    /// every model call the turn made.
    /// </summary>
    private async Task<(ToolCallCompleted View, List<IList<Microsoft.Extensions.AI.ChatMessage>> Calls)> ViewFromAsync(Guid person, Guid room,
        string text = "@helper how do I open the vault?")
    {
        var thread = await f.StartThreadAsync(person, room);
        var first = f.Model.Calls.Count;
        f.Model.Script(new FakeStep(Calls: [ViewMarkers("c1")]), new FakeStep("Done."));
        await f.PostAndWaitAsync(person, thread, text);
        var view = (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        return (view, [.. f.Model.Calls.Skip(first)]);
    }

    /// <summary>
    /// The first call of a turn holds none of the three markers, and no call of it holds the description's or the body's. (The name
    /// comes back only in the turn's own call, which asked for it by name, and in the not-found sentence that repeats it.)
    /// </summary>
    private static void HoldsNoMarker(List<IList<Microsoft.Extensions.AI.ChatMessage>> calls)
    {
        calls.Count.ShouldBe(2, "the view's step and the answer's");
        calls[0].Everything().ShouldNotContain(t => t.Contains(NameMarker) || t.Contains(DescriptionMarker) || t.Contains(BodyMarker));
        foreach (var call in calls)
        {
            call.Everything().ShouldNotContain(t => t.Contains(DescriptionMarker));
            call.Everything().ShouldNotContain(t => t.Contains(BodyMarker));
        }
    }

    [Fact]
    public async Task a_skill_built_from_a_private_chat_never_reaches_another_persons_turn()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: SkillToolNames);
        await SaveFromPrivateChatAsync(w);

        var (view, calls) = await ViewFromAsync(w.MemberB, w.PrivateB);

        view.Outcome.ShouldBe(ToolOutcome.Failed);
        view.Content.ShouldBe(SkillCopy.NotFound(NameMarker));
        HoldsNoMarker(calls);

        // Control: member A's next chat has it in its head's skills block, and reads it.
        var (own, ownCalls) = await ViewFromAsync(w.MemberA, w.PrivateA);
        ownCalls[0][0].Text.ShouldContain($"\n{NameMarker} — {DescriptionMarker}", Case.Sensitive);
        own.Outcome.ShouldBe(ToolOutcome.Succeeded);
        own.Content.ShouldContain(BodyMarker);
        own.Content.ShouldContain(DescriptionMarker);
    }

    [Fact]
    public async Task a_shared_room_turn_never_sees_a_members_private_skill()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: SkillToolNames);
        // A shared room member A is alone in (its creator is joined to it): everyone listening could have read A's private chat, and
        // still the room may not use it.
        var alone = await f.CreateSharedRoomAsync(w.MemberA, "A's corner", [w.MemberA], [SkillWorld.Agent]);
        await SaveFromPrivateChatAsync(w);

        var (view, calls) = await ViewFromAsync(w.MemberA, alone);
        view.Outcome.ShouldBe(ToolOutcome.Failed);
        view.Content.ShouldBe(SkillCopy.NotFound(NameMarker));
        HoldsNoMarker(calls);

        var (shared, sharedCalls) = await ViewFromAsync(w.MemberA, w.Shared, "@helper how do I open the vault?");
        shared.Outcome.ShouldBe(ToolOutcome.Failed);
        HoldsNoMarker(sharedCalls);

        // Control: A's private chat lists it in its head and reads it.
        var (own, ownCalls) = await ViewFromAsync(w.MemberA, w.PrivateA);
        ownCalls[0][0].Text.ShouldContain($"\n{NameMarker} — {DescriptionMarker}", Case.Sensitive);
        own.Content.ShouldContain(BodyMarker);
    }

    /// <summary>A one-step turn by <paramref name="person"/> in <paramref name="room"/>; returns its head.</summary>
    private async Task<string> TurnHeadAsync(Guid person, Guid room)
    {
        var thread = await f.StartThreadAsync(person, room);
        var first = f.Model.Calls.Count;
        f.Model.Script(new FakeStep("ok"));
        await f.PostAndWaitAsync(person, thread, "@helper hello");
        f.Model.Calls.Count.ShouldBe(first + 1, "one model call");
        return f.Model.Calls[first][0].Text;
    }

    [Fact]
    public async Task skill_view_of_an_unusable_skill_reads_as_not_found()
    {
        var w = await f.SkillWorldAsync();
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.OtherShared), "other-room", "room body");
        Guid[] here = [w.MemberA, w.MemberB];

        var unusable = await f.ExecutedListAsync(w.SkillCall(SkillTools.View, new { name = "other-room" }, w.Shared, here, callId: "c1"));
        var never = await f.ExecutedListAsync(w.SkillCall(SkillTools.View, new { name = "never-existed" }, w.Shared, here, callId: "c2"));

        unusable.Outcome.ShouldBe(ToolOutcome.Failed);
        never.Outcome.ShouldBe(ToolOutcome.Failed);
        unusable.Content.Replace("other-room", "never-existed").ShouldBe(never.Content);
        (unusable.Scope, unusable.Truncated).ShouldBe((never.Scope, never.Truncated));
        // Control: where it is usable, it is read.
        var there = await f.ExecutedListAsync(w.SkillCall(SkillTools.View, new { name = "other-room" }, w.OtherShared, here, callId: "c3"));
        there.Outcome.ShouldBe(ToolOutcome.Succeeded);
        there.Content.ShouldContain("room body");
    }

    [Fact]
    public async Task the_store_reads_an_unusable_skill_as_not_found()
    {
        var w = await f.SkillWorldAsync();
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.OtherShared), "other-room", "room body");
        await f.SeedSkillAsync(w.Org, SkillWorld.OtherAgent, ReachOf(w.Shared), "other-agent", "agent body");
        var deleted = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.Shared), "removed", "removed body");
        var here = Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA);

        // Controls: each is found where it is usable.
        (await f.ViewSkillAsync(Use(w.Org, SkillWorld.Agent, w.OtherShared, w.MemberA), "other-room"))!.Body.ShouldBe("room body");
        (await f.ViewSkillAsync(Use(w.Org, SkillWorld.OtherAgent, w.Shared, w.MemberA), "other-agent"))!.Body.ShouldBe("agent body");
        (await f.ViewSkillAsync(here, "removed"))!.Body.ShouldBe("removed body");

        await f.DeleteSkillAsync(deleted);

        (await f.ViewSkillAsync(here, "other-room")).ShouldBeNull("another room's");
        (await f.ViewSkillAsync(here, "other-agent")).ShouldBeNull("another agent's");
        (await f.ViewSkillAsync(here, "removed")).ShouldBeNull("a deleted one");
        (await f.ViewSkillAsync(Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA, w.MemberB), "tagged")).ShouldBeNull("a tag rule the audience fails");
        (await f.ViewSkillAsync(here, "never-existed")).ShouldBeNull("a name that never existed");
        // A name the database cannot hold, or none could have been saved under, is just as unknown: it never reaches a query.
        (await f.ViewSkillAsync(here, "a\0b")).ShouldBeNull("a name with a NUL character");
        (await f.ViewSkillAsync(here, new string('a', 10_000))).ShouldBeNull("a name of 10,000 characters");
        (await f.ResolveSkillAsync(here, "a\0b")).ShouldBeNull("resolving the NUL name");
    }

    [Fact]
    public async Task nothing_is_used_with_nobody_listening()
    {
        var w = await f.SkillWorldAsync();
        await f.SeedLibrarySkillAsync(w.Org, "stored-one", "stored body", sharedAgents: [SkillWorld.Agent]);
        var bundled = new TestBundledSkills(new BundledSkill("bundled-one", "A bundled skill", "bundled body", []));
        var somebody = Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA);
        var nobody = Use(w.Org, SkillWorld.Agent, w.Shared);

        // Control: with someone listening, both are there.
        Names(await f.SkillIndexAsync(somebody, bundled)).ShouldBe(["bundled-one", "stored-one"]);
        (await f.ViewSkillAsync(somebody, "stored-one", bundled)).ShouldNotBeNull();
        (await f.ViewSkillAsync(somebody, "bundled-one", bundled)).ShouldNotBeNull();

        Names(await f.SkillIndexAsync(nobody, bundled)).ShouldBeEmpty();
        (await f.ViewSkillAsync(nobody, "stored-one", bundled)).ShouldBeNull();
        (await f.ViewSkillAsync(nobody, "bundled-one", bundled)).ShouldBeNull();
        (await f.ResolveSkillAsync(nobody, "bundled-one", bundled)).ShouldBeNull();
    }

    [Fact]
    public async Task a_stranger_to_the_org_uses_no_bundled_skill()
    {
        var w = await f.SkillWorldAsync();
        var bundled = new TestBundledSkills(new BundledSkill("bundled-one", "A bundled skill", "bundled body", []));

        // Control: a member of the org gets it.
        Names(await f.SkillIndexAsync(Use(w.Org, SkillWorld.Agent, w.Shared, w.MemberA), bundled)).ShouldBe(["bundled-one"]);

        var stranger = Use(w.Org, SkillWorld.Agent, w.Shared, Guid.NewGuid());
        Names(await f.SkillIndexAsync(stranger, bundled)).ShouldBeEmpty();
        (await f.ViewSkillAsync(stranger, "bundled-one", bundled)).ShouldBeNull();
    }

    /// <summary>
    /// Every route that takes a skill's, a change's, a chat's or an agent's id answers a real one the caller may not see exactly as it
    /// answers an id of nothing: the same status, content type and bytes. The room/chat is another room's; the agent another org's.
    /// </summary>
    [Theory]
    [InlineData("page")]
    [InlineData("version")]
    [InlineData("undo")]
    [InlineData("share")]
    [InlineData("delete")]
    [InlineData("chat notices")]
    [InlineData("agent's skills")]
    [InlineData("agent's changes")]
    public async Task no_skill_route_tells_a_hidden_skill_from_a_missing_one(string route)
    {
        var w = await f.SkillWorldAsync();
        // Member B's room, which member A is not in.
        var bRoom = await f.CreateSharedRoomAsync(w.Admin, "B's room", [w.MemberB], [SkillWorld.Agent]);
        var hidden = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(bRoom), "secret-steps", "1. Hidden.");
        var change = (await f.AllSkillVersionsAsync(hidden.Id)).Single().Id;
        var bThread = await f.StartThreadAsync(w.MemberB, bRoom);
        // A person of another org (a second org cannot be set up through the API), for the agent's routes.
        var stranger = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new Meshstead.Orgs.Person { Id = stranger, OrgId = Guid.NewGuid(), Role = Meshstead.Orgs.OrgRole.Admin, DisplayName = "Stranger" });
            await s.SaveChangesAsync();
        }
        var agentRoute = route.StartsWith("agent", StringComparison.Ordinal);
        var caller = agentRoute ? stranger : w.MemberA;

        async Task<(int Status, string? ContentType, string Body)> AskAsync(Guid person, string id)
        {
            var result = await f.Host.Scenario(s =>
            {
                s.AsPerson(person);
                switch (route)
                {
                    case "page": s.Get.Url($"/api/skills/{id}"); break;
                    case "version": s.Get.Url($"/api/skills/{id}/versions/1"); break;
                    case "undo": s.Post.Url($"/api/skill-changes/{id}/undo"); break;
                    case "share": s.Post.Json(new { version = 1 }).ToUrl($"/api/skills/{id}/share"); break;
                    case "delete": s.Delete.Url($"/api/skills/{id}"); break;
                    case "chat notices": s.Get.Url($"/api/threads/{id}/skill-changes"); break;
                    case "agent's skills": s.Get.Url($"/api/agents/{id}/skills"); break;
                    default: s.Get.Url($"/api/agents/{id}/skills/changes"); break;
                }
                s.IgnoreStatusCode();
            });
            return (result.Context.Response.StatusCode, result.Context.Response.ContentType, await result.ReadAsTextAsync());
        }
        var real = route switch
        {
            "undo" => change.ToString(),
            "chat notices" => bThread.ToString(),
            _ when agentRoute => SkillWorld.Agent,
            _ => hidden.Id.ToString(),
        };
        var nothing = agentRoute ? "no-such-agent" : Guid.NewGuid().ToString();

        var toHidden = await AskAsync(caller, real);
        var toNothing = await AskAsync(caller, nothing);

        toHidden.ShouldBe(toNothing, "a real id the caller may not see answers as an id of nothing");
        (toHidden.Status, toHidden.Body).ShouldBe((404, ProblemBodies.NotFound));
        // Control: the id is real, and someone who may see it is answered otherwise (whatever they may then do with it).
        var insider = agentRoute ? w.MemberA : w.MemberB;
        (await AskAsync(insider, real)).Status.ShouldNotBe(404, "control: the id names something real");
    }

    /// <summary>
    /// The by-id message read (the cited line's) reads what the chat would show: a message of a room the whole audience is in now. One
    /// scoped to a person is not read once they have left its room, though the policy alone would allow it.
    /// </summary>
    [Fact]
    public async Task the_by_id_message_read_keeps_only_messages_of_a_room_the_whole_audience_is_in_now()
    {
        var w = await f.SkillWorldAsync();
        var room = await f.CreateSharedRoomAsync(w.Admin, "Left room", [w.MemberA, w.MemberB], [SkillWorld.Agent]);
        var thread = await f.StartThreadAsync(w.MemberA, room);
        var toA = await f.SeedMessageAsync(thread, w.MemberA, "For A alone", scope: $"person:{w.MemberA}");
        var toB = await f.SeedMessageAsync(thread, w.MemberB, "For B alone", scope: $"person:{w.MemberB}");
        var roomWide = await f.SeedMessageAsync(thread, w.MemberB, "For the room");
        async Task<Guid[]> ReadAsync(params Guid[] audience)
        {
            await using var q = f.Query();
            var org = await new Meshstead.Orgs.MartenOrgSnapshotSource(q).GetAsync(new OrgId(w.Org), CancellationToken.None);
            var read = await new MartenConversationReader(q).ReadByIdsAsync([toA, toB, roomWide], audience.Select(p => new PersonId(p)).ToHashSet(), org,
                CancellationToken.None);
            return [.. read.Select(m => m.Id).Order()];
        }

        (await ReadAsync(w.MemberA)).ShouldBe([.. new[] { toA, roomWide }.Order()], "control: in the room, A reads A's and the room's");
        var both = await ReadAsync(w.MemberA, w.MemberB);
        both.ShouldContain(roomWide);
        both.ShouldNotContain(toA, "control: an audience reads only what all of it may");

        await f.Host.Scenario(s => { s.AsPerson(w.Admin); s.Put.Json(new[] { w.Admin, w.MemberB }).ToUrl($"/api/rooms/{room}/people"); s.StatusCodeShouldBe(204); });

        (await ReadAsync(w.MemberA)).ShouldBeEmpty("A has left the room: neither the message to A, nor the room's");
        (await ReadAsync(w.MemberA, w.MemberB)).ShouldBeEmpty("the whole audience must be in the room: B is, A no longer is");
        (await ReadAsync(w.MemberB)).ShouldBe([.. new[] { toB, roomWide }.Order()], "control: B, still in it, reads B's and the room's");
    }

    [Fact]
    public async Task nothing_but_share_writes_the_agent_reach()
    {
        var w = await f.SkillWorldAsync();
        Guid[] audience = [w.MemberA, w.MemberB];
        var thread = Guid.NewGuid();
        await f.EnsureThreadAsync(thread);
        var calls = 0;
        async Task<ToolExecuted> CallAsync(string tool, object args) =>
            await f.ExecutedListAsync(w.SkillCall(tool, args, w.Shared, audience, thread: thread, callId: $"c{++calls}"));

        // Every action of both tools; the ones that write carry a "reach":"agent" the store must not read.
        var battery = new List<ToolExecuted>
        {
            await CallAsync(SkillTools.Manage, new { action = "create", name = "alpha-steps", description = "Alpha", body = "1. Alpha.", reach = "agent" }),
            await CallAsync(SkillTools.Manage, new { action = "patch", name = "alpha-steps", body = "1. Alpha, twice.", reach = "agent" }),
            await CallAsync(SkillTools.Manage, new { action = "write_file", name = "alpha-steps", path = "references/a.md", content = "a", reach = "agent" }),
            await CallAsync(SkillTools.Manage, new { action = "remove_file", name = "alpha-steps", path = "references/a.md", reach = "agent" }),
            await CallAsync(SkillTools.View, new { name = "alpha-steps" }),
            await CallAsync(SkillTools.Manage, new { action = "create", name = "beta-steps", description = "Beta", body = "1. Beta.", reach = "agent" }),
            await CallAsync(SkillTools.Manage, new { action = "delete", name = "beta-steps", reach = "agent" }),
        };
        // Whatever else came of the battery: nothing it carried wrote the library reach.
        (await f.AllSkillsAsync()).Count(s => s.Reach == "library").ShouldBe(0, "a create or a patch that names a reach does not get it");
        battery.ShouldAllBe(r => r.Outcome == ToolOutcome.Succeeded, "every call of the battery is one that writes (or reads) for real");

        // And three undos by a person of the room: a patch, a file and a removal.
        var alpha = await f.AllSkillVersionsAsync((await f.AllSkillsAsync()).Single(s => s.Name == "alpha-steps").Id);
        var beta = await f.AllSkillVersionsAsync((await f.AllSkillsAsync()).Single(s => s.Name == "beta-steps").Id);
        foreach (var change in new[] { alpha.Single(v => v.Kind == SkillChangeKind.Patched), alpha.Single(v => v.Kind == SkillChangeKind.FileWritten), beta.Single(v => v.Kind == SkillChangeKind.Deleted) })
            await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Post.Url($"/api/skill-changes/{change.Id}/undo"); s.StatusCodeShouldBe(204); });

        var skills = await f.AllSkillsAsync();
        skills.Count.ShouldBe(2, "the battery wrote the two skills");
        skills.Count(s => s.Reach == "library").ShouldBe(0);
        (await f.AllSkillVersionsAsync()).Count(v => v.Reach == "library").ShouldBe(0);
        (await f.AllSkillVersionsAsync()).Count.ShouldBeGreaterThan(8, "control: the battery and the undos wrote versions");

        // Control: one Share (by the room's owner, shown the current version) makes exactly one.
        var current = skills.Single(s => s.Name == "alpha-steps");
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Post.Json(new { version = current.Version }).ToUrl($"/api/skills/{current.Id}/share");
            s.StatusCodeShouldBe(200);
        });
        (await f.AllSkillsAsync()).Count(s => s.Reach == "library").ShouldBe(1);
    }

    [Fact]
    public async Task org_skills_enforce_group_visibility_and_admin_only_mutations()
    {
        var w = await f.SkillWorldAsync();
        var groupId = Guid.NewGuid();
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Store(new OrgGroup { Id = groupId, OrgId = w.Org, Name = "Restricted", Members = [w.MemberA] });
            session.Store(new AgentDefinition
            {
                Id = SkillWorld.OtherAgent,
                OrgId = w.Org,
                DisplayName = "Restricted Bot",
                Provider = "echo",
                Model = "echo-1",
                GroupIds = [groupId],
            });
            await session.SaveChangesAsync();
        }

        // Non-admin cannot import directly into org scope (403).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Post.Json(new { markdown = "---\nname: nope\ndescription: Nope\n---\n\nBody", allAgents = true })
                .ToUrl("/api/skills/shared/import");
            s.StatusCodeShouldBe(403);
        });

        var importRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Post.Json(new
            {
                markdown = "---\nname: restricted-playbook\ndescription: Restricted desc\n---\n\n1. Secret step.",
                allAgents = false,
                sharedAgents = new[] { SkillWorld.OtherAgent },
            }).ToUrl("/api/skills/shared/import");
            s.StatusCodeShouldBe(200);
        });
        using var importedDoc = JsonDocument.Parse(await importRes.ReadAsTextAsync());
        var orgSkillId = importedDoc.RootElement.GetProperty("skillId").GetGuid();

        // MemberA (in Restricted group) can read, but cannot mutate or manage sharing (403).
        var sharedForA = await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Get.Url("/api/skills/shared"); s.StatusCodeShouldBe(200); });
        (await sharedForA.ReadAsTextAsync()).ShouldContain("restricted-playbook");
        await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Get.Url($"/api/skills/{orgSkillId}"); s.StatusCodeShouldBe(200); });
        await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Get.Url($"/api/skills/{orgSkillId}/versions/1"); s.StatusCodeShouldBe(200); });
        await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Get.Url($"/api/skills/{orgSkillId}/export"); s.StatusCodeShouldBe(200); });

        await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Put.Json(new { version = 1, body = "x" }).ToUrl($"/api/skills/{orgSkillId}"); s.StatusCodeShouldBe(403); });
        await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Delete.Url($"/api/skills/{orgSkillId}"); s.StatusCodeShouldBe(403); });
        await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Put.Json(new { sharingRevision = 0, allAgents = true }).ToUrl($"/api/skills/{orgSkillId}/sharing"); s.StatusCodeShouldBe(403); });

        // MemberB (not in Restricted group) does not see it and gets 404 on every read/export/mutation.
        var sharedForB = await f.Host.Scenario(s => { s.AsPerson(w.MemberB); s.Get.Url("/api/skills/shared"); s.StatusCodeShouldBe(200); });
        (await sharedForB.ReadAsTextAsync()).ShouldNotContain("restricted-playbook");
        var getB = await f.Host.Scenario(s => { s.AsPerson(w.MemberB); s.Get.Url($"/api/skills/{orgSkillId}"); s.IgnoreStatusCode(); });
        getB.Context.Response.StatusCode.ShouldBe(404);
        (await getB.ReadAsTextAsync()).ShouldBe(ProblemBodies.NotFound);
        await f.Host.Scenario(s => { s.AsPerson(w.MemberB); s.Get.Url($"/api/skills/{orgSkillId}/versions/1"); s.StatusCodeShouldBe(404); });
        await f.Host.Scenario(s => { s.AsPerson(w.MemberB); s.Get.Url($"/api/skills/{orgSkillId}/export"); s.StatusCodeShouldBe(404); });
        await f.Host.Scenario(s => { s.AsPerson(w.MemberB); s.Put.Json(new { sharingRevision = 0, allAgents = true }).ToUrl($"/api/skills/{orgSkillId}/sharing"); s.StatusCodeShouldBe(404); });
    }

    [Fact]
    public async Task revoking_org_skill_assignment_stops_index_view_and_member_read_visibility()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: SkillToolNames);
        var groupId = Guid.NewGuid();
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Store(new OrgGroup { Id = groupId, OrgId = w.Org, Name = "Restricted", Members = [w.MemberA] });
            session.Store(new AgentDefinition
            {
                Id = SkillWorld.OtherAgent,
                OrgId = w.Org,
                DisplayName = "Restricted Bot",
                Provider = "echo",
                Model = "echo-1",
                GroupIds = [groupId],
            });
            await session.SaveChangesAsync();
        }

        var importRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Post.Json(new
            {
                markdown = $"---\nname: {NameMarker}\ndescription: \"{DescriptionMarker}\"\n---\n\n{BodyMarker}",
                allAgents = false,
                sharedAgents = new[] { SkillWorld.Agent, SkillWorld.OtherAgent },
            }).ToUrl("/api/skills/shared/import");
            s.StatusCodeShouldBe(200);
        });
        using var importedDoc = JsonDocument.Parse(await importRes.ReadAsTextAsync());
        var orgSkillId = importedDoc.RootElement.GetProperty("skillId").GetGuid();

        // Before revocation: Agent can see it in index & skill_view; MemberB can read it via SkillWorld.Agent.
        Names(await f.SkillIndexAsync(Use(w.Org, SkillWorld.Agent, w.PrivateA, w.MemberA))).ShouldContain(NameMarker);
        var (beforeView, _) = await ViewFromAsync(w.MemberA, w.PrivateA);
        beforeView.Outcome.ShouldBe(ToolOutcome.Succeeded);
        beforeView.Content.ShouldContain(BodyMarker);
        await f.Host.Scenario(s => { s.AsPerson(w.MemberB); s.Get.Url($"/api/skills/{orgSkillId}"); s.StatusCodeShouldBe(200); });

        // Revoke SkillWorld.Agent, leaving only SkillWorld.OtherAgent.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Put.Json(new { sharingRevision = 0, allAgents = false, sharedAgents = new[] { SkillWorld.OtherAgent } })
                .ToUrl($"/api/skills/{orgSkillId}/sharing");
            s.StatusCodeShouldBe(200);
        });

        // After revocation: SkillWorld.Agent's index and skill_view no longer see it; MemberB loses read visibility (404).
        Names(await f.SkillIndexAsync(Use(w.Org, SkillWorld.Agent, w.PrivateA, w.MemberA))).ShouldNotContain(NameMarker);
        var (afterView, afterCalls) = await ViewFromAsync(w.MemberA, w.PrivateA);
        afterView.Outcome.ShouldBe(ToolOutcome.Failed);
        afterView.Content.ShouldBe(SkillCopy.NotFound(NameMarker));
        HoldsNoMarker(afterCalls);
        await f.Host.Scenario(s => { s.AsPerson(w.MemberB); s.Get.Url($"/api/skills/{orgSkillId}"); s.StatusCodeShouldBe(404); });
    }
}
