using System.Text.Json;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Turns;
using static Meshstead.Web.Tests.ArtifactTestData;
using static Meshstead.Web.Tests.ListTestData;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// Leak suite, artifacts: an artifact is read only when everyone the turn speaks to may see it, judged against the circle
/// as it is now; one they may not, one from another circle and one that isn't there all answer the same. A spilled
/// result's artifact carries the result's final visibility: the tags of what its turn had read and, after a private
/// read, only the audience that may see it.
/// </summary>
[Collection("meshstead")]
public class ArtifactLeakTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly string[] AgentTools = ["artifact_read", "echo_tool", "terminal", "read_file"];

    private static string Echo(string text) => JsonSerializer.Serialize(new { text });

    private Task<Family> FamilyAsync() => f.FamilyAsync(provider: "fake", tools: AgentTools);

    private async Task WorkVisibleToAsync(Guid admin, params Guid[] people) =>
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new[] { new { tag = "work", visibleOnlyTo = people } }).ToUrl("/api/circle/tag-rules");
            s.StatusCodeShouldBe(204);
        });

    private async Task SetPeopleAsync(Guid admin, Guid room, params Guid[] people) =>
        await f.Host.Scenario(s => { s.AsPerson(admin); s.Put.Json(people).ToUrl($"/api/rooms/{room}/people"); s.StatusCodeShouldBe(204); });

    /// <summary>A long text with <paramref name="marker"/> only past the cut, so only the artifact holds it.</summary>
    private static string LongWith(string marker) => Numbered(2_000) + marker;

    [Fact]
    public async Task jeffs_private_artifact_cannot_be_read_from_the_family_room()
    {
        var fam = await FamilyAsync();
        var circle = await f.CircleOfAsync(fam.Jeff);
        var mine = await f.SeedArtifactAsync(circle, $"person:{fam.Jeff}", "salary-4242");
        // The room's own scope, but another circle's.
        var elsewhere = await f.SeedArtifactAsync(Guid.NewGuid(), $"room:{fam.G}", "elsewhere-4343");

        f.Model.Script(
            new FakeStep(Calls:
            [
                new FakeCall("c1", "artifact_read", ReadArgs(mine.Id)),
                new FakeCall("c2", "artifact_read", ReadArgs(elsewhere.Id)),
                new FakeCall("c3", "artifact_read", ReadArgs("no-such-artifact")),
            ]),
            new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules read it");

        var results = (await f.ThreadEventsAsync(fam.GThread)).OfType<ToolCallCompleted>().ToList();
        results.Count.ShouldBe(3);
        results.ShouldAllBe(r => r.Outcome == ToolOutcome.Failed && r.Content == NoArtifact);
        f.Model.Calls[1].Everything().ShouldNotContain(t => t.Contains("salary-4242") || t.Contains("elsewhere-4343"));

        // Control: Jeff alone reads his own.
        var alone = new Where(circle, fam.PJ, fam.Jeff, [fam.Jeff]);
        (await f.ReadArtifactAsync(alone, mine.Id)).Content.ShouldContain("salary-4242");
    }

    [Fact]
    public async Task a_tag_rule_added_later_hides_an_artifact()
    {
        var fam = await FamilyAsync();
        var circle = await f.CircleOfAsync(fam.Jeff);
        var artifact = await f.SeedArtifactAsync(circle, $"room:{fam.G}", "launch-5151", tags: ["work"]);
        var group = new Where(circle, fam.G, fam.Jeff, [fam.Jeff, fam.Amanda]);

        (await f.ReadArtifactAsync(group, artifact.Id)).Content.ShouldContain("launch-5151");

        await f.WorkTagRuleAsync(fam.Jeff);
        var hidden = await f.ReadArtifactAsync(group, artifact.Id);
        hidden.Outcome.ShouldBe(ToolOutcome.Failed);
        hidden.Content.ShouldBe(NoArtifact);
        // Control: Jeff, whom the rule allows, still reads it.
        (await f.ReadArtifactAsync(group with { Audience = [fam.Jeff] }, artifact.Id)).Content.ShouldContain("launch-5151");
    }

    [Fact]
    public async Task a_person_removed_from_the_room_cannot_read_its_artifact()
    {
        var fam = await FamilyAsync();
        var circle = await f.CircleOfAsync(fam.Jeff);
        var k = await f.CreateGroupRoomAsync(fam.Jeff, "Planning", [fam.Jeff, fam.Amanda], ["jules"]);
        var artifact = await f.SeedArtifactAsync(circle, $"room:{k}", "surprise-6161");
        var amandaAlone = new Where(circle, await f.PrivateRoomAsync(fam.Amanda), fam.Amanda, [fam.Amanda]);

        (await f.ReadArtifactAsync(amandaAlone, artifact.Id)).Content.ShouldContain("surprise-6161");

        await SetPeopleAsync(fam.Jeff, k, fam.Jeff);
        var after = await f.ReadArtifactAsync(amandaAlone, artifact.Id);
        after.Outcome.ShouldBe(ToolOutcome.Failed);
        after.Content.ShouldBe(NoArtifact);
    }

    [Fact]
    public async Task an_artifact_with_an_unreadable_scope_is_readable_by_nobody()
    {
        var fam = await FamilyAsync();
        var circle = await f.CircleOfAsync(fam.Jeff);
        var broken = await f.SeedArtifactAsync(circle, "not a scope", "broken-7171");
        var fine = await f.SeedArtifactAsync(circle, $"person:{fam.Jeff}", "fine-7272");
        var alone = new Where(circle, fam.PJ, fam.Jeff, [fam.Jeff]);

        var read = await f.ReadArtifactAsync(alone, broken.Id);
        read.Outcome.ShouldBe(ToolOutcome.Failed);
        read.Content.ShouldBe(NoArtifact);
        // Control: the same reader, an artifact whose scope reads.
        (await f.ReadArtifactAsync(alone, fine.Id)).Content.ShouldContain("fine-7272");
    }

    [Fact]
    public async Task an_artifact_read_in_private_is_withheld_when_the_step_is_seen_in_a_group()
    {
        var fam = await FamilyAsync();
        var circle = await f.CircleOfAsync(fam.Jeff);
        var bench = await f.CreateGroupRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, bench);
        var artifact = await f.SeedArtifactAsync(circle, $"person:{fam.Jeff}", "salary-8181");

        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "artifact_read", ReadArgs(artifact.Id))]), new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules read it");

        var read = (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        read.Content.ShouldContain("salary-8181");
        read.Scope.ShouldBe($"person:{fam.Jeff}", "the read carries the artifact's scope, not the room's");

        await SetPeopleAsync(fam.Jeff, bench, fam.Jeff, fam.Amanda);
        var before = f.Model.Calls.Count;
        f.Model.Script(new FakeStep("ok"));
        await f.PostAndWaitAsync(fam.Amanda, thread, "@jules anything new?");
        var prompt = f.Model.Calls[before].Everything().ToList();
        prompt.ShouldNotContain(t => t.Contains("salary-8181"));
        prompt.ShouldContain(PromptBuilder.WithheldResult);
    }

    [Fact]
    public async Task a_spilled_result_of_a_turn_that_read_something_private_is_not_read_by_a_member_who_joins_later()
    {
        var fam = await FamilyAsync();
        var circle = await f.CircleOfAsync(fam.Jeff);
        // Jeff alone: his command runs in his own workspace, so the turn has read something private.
        var bench = await f.CreateGroupRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, bench);
        f.Sandbox.OnRun = (_, _) => new RunResult(0, "the code is 9090", "", RunEnd.Exited, false);
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c1", "terminal", JsonSerializer.Serialize(new { command = "cat notes.txt" }))]),
            // The echo is the room's by the tool's own account; it is long, so it spills.
            new FakeStep(Calls: [new FakeCall("c2", "echo_tool", Echo(LongWith("code-9393")))]),
            new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules what's the code?");

        var spilled = (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().Single(c => c.CallId == "c2");
        spilled.Scope.ShouldBe($"person:{fam.Jeff}");
        var id = ToolRun.IdFor(spilled.TurnId, "c2");
        spilled.Content.ShouldEndWith($"saved as artifact {id}.]");
        (await f.AllArtifactsAsync()).ShouldHaveSingleItem().Scope.ShouldBe($"person:{fam.Jeff}");

        // Control: the audience it was spilled for reads it.
        var jeff = new Where(circle, bench, fam.Jeff, [fam.Jeff]);
        (await f.ReadArtifactAsync(jeff, id, offset: 16_000)).Content.ShouldContain("code-9393");

        await SetPeopleAsync(fam.Jeff, bench, fam.Jeff, fam.Amanda);
        (await f.ReadArtifactAsync(jeff with { Speaker = fam.Amanda, Audience = [fam.Amanda] }, id)).Content.ShouldBe(NoArtifact);
        (await f.ReadArtifactAsync(jeff with { Audience = [fam.Jeff, fam.Amanda] }, id)).Content.ShouldBe(NoArtifact);
        // And through a turn of hers.
        var before = f.Model.Calls.Count;
        f.Model.Script(new FakeStep(Calls: [new FakeCall("r1", "artifact_read", ReadArgs(id, 16_000))]), new FakeStep("ok"));
        await f.PostAndWaitAsync(fam.Amanda, thread, "@jules read the rest");
        f.Model.Calls[before + 1].Everything().ShouldNotContain(t => t.Contains("code-9393"));
    }

    [Fact]
    public async Task a_spilled_result_of_a_turn_that_read_something_tagged_is_hidden_from_an_audience_the_tag_hides()
    {
        var fam = await FamilyAsync();
        var circle = await f.CircleOfAsync(fam.Jeff);
        await WorkVisibleToAsync(fam.Jeff, fam.Jeff, fam.Amanda);
        var group = new Where(circle, fam.G, fam.Jeff, [fam.Jeff, fam.Amanda]);
        // The turn had read something tagged work; the echo itself is untagged.
        var cmd = group.ListCall("echo_tool", Echo(LongWith("launch-9494"))) with { SourceTags = ["work"] };
        var id = ToolRun.IdFor(cmd.TurnId, cmd.Call.CallId);

        var spilled = await f.ExecutedListAsync(cmd);
        spilled.Tags.ShouldBe(["work"]);
        (await f.AllArtifactsAsync()).ShouldHaveSingleItem().Tags.ShouldBe(["work"]);

        // Control: the audience it was spilled for reads it.
        (await f.ReadArtifactAsync(group, id, offset: 16_000)).Content.ShouldContain("launch-9494");

        await f.WorkTagRuleAsync(fam.Jeff);
        (await f.ReadArtifactAsync(group, id, offset: 16_000)).Content.ShouldBe(NoArtifact);
        (await f.ReadArtifactAsync(group with { Speaker = fam.Amanda, Audience = [fam.Amanda] }, id)).Content.ShouldBe(NoArtifact);
    }

    [Fact]
    public async Task a_spilled_result_from_a_tainted_workspace_keeps_the_tags_on_its_artifact()
    {
        var fam = await FamilyAsync();
        var circle = await f.CircleOfAsync(fam.Jeff);
        await WorkVisibleToAsync(fam.Jeff, fam.Jeff, fam.Amanda);
        // Another turn, which had read something tagged work, wrote to the family room's workspace.
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<ToolCallScope>().SourceTags = ["work"];
            await Workspaces.TaintAsync(new Workspace(WorkspaceKey.ForRoom(fam.G), Scope.Room(new RoomId(fam.G))), scope.ServiceProvider, default);
        }
        var lines = string.Join("\n", Enumerable.Range(0, 399).Select(i => $"{i:D5} {new string('x', 50)}")) + "\nplan-9595";
        f.Sandbox.Files[WorkspaceKey.ForRoom(fam.G)] = new() { ["plan.txt"] = lines };
        var group = new Where(circle, fam.G, fam.Jeff, [fam.Jeff, fam.Amanda]);
        // This turn has read nothing tagged: the tags come from the workspace alone.
        var cmd = group.ListCall("read_file", JsonSerializer.Serialize(new { path = "plan.txt" })) with { BudgetSeconds = 210 };
        var id = ToolRun.IdFor(cmd.TurnId, cmd.Call.CallId);

        var read = await f.ExecutedListAsync(cmd);
        read.Tags.ShouldBe(["work"]);
        read.Content.ShouldEndWith($"saved as artifact {id}.]");
        (await f.AllArtifactsAsync()).ShouldHaveSingleItem().Tags.ShouldBe(["work"]);
        // Control: while Amanda may see work, the room reads it.
        (await f.ReadArtifactAsync(group, id, offset: 16_000)).Content.ShouldContain("plan-9595");

        await f.WorkTagRuleAsync(fam.Jeff);
        (await f.ReadArtifactAsync(group, id, offset: 16_000)).Content.ShouldBe(NoArtifact);
    }

    [Fact]
    public async Task a_spill_after_a_private_read_shared_with_both_keeps_the_share_and_no_one_else_reads_it()
    {
        var fam = await FamilyAsync();
        var circle = await f.CircleOfAsync(fam.Jeff);
        var lee = (await f.AddPersonAsync(fam.Jeff, "Lee")).PersonId;
        // A private record of Jeff's, shared with Amanda: both of the family room may see it, and nobody else.
        var shared = await f.SeedArtifactAsync(circle, $"person:{fam.Jeff}", "shared-5353", sharedWith: [fam.Amanda]);
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c1", "artifact_read", ReadArgs(shared.Id))]),
            new FakeStep(Calls: [new FakeCall("c2", "echo_tool", Echo(LongWith("spill-5454")))]),
            new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules read it and pass it on");

        var spilled = (await f.ThreadEventsAsync(fam.GThread)).OfType<ToolCallCompleted>().Single(c => c.CallId == "c2");
        var id = ToolRun.IdFor(spilled.TurnId, "c2");
        spilled.Content.ShouldEndWith($"saved as artifact {id}.]");
        var artifact = (await f.AllArtifactsAsync()).Single(a => a.Id == id);
        // Narrowed to the turn's audience: Jeff's, shared with Amanda; and the answer says the same.
        artifact.Scope.ShouldBe($"person:{fam.Jeff}");
        artifact.SharedWith.ShouldBe([fam.Amanda]);
        spilled.Scope.ShouldBe(artifact.Scope);
        spilled.SharedWith.ShouldBe(artifact.SharedWith);

        // Control: each of the two reads it, together and alone.
        var group = new Where(circle, fam.G, fam.Jeff, [fam.Jeff, fam.Amanda]);
        (await f.ReadArtifactAsync(group, id, offset: 16_000)).Content.ShouldContain("spill-5454");
        var amandaAlone = new Where(circle, await f.PrivateRoomAsync(fam.Amanda), fam.Amanda, [fam.Amanda]);
        (await f.ReadArtifactAsync(amandaAlone, id, offset: 16_000)).Content.ShouldContain("spill-5454");

        // Outside the share: another member, and the guest.
        (await f.ReadArtifactAsync(group with { Speaker = lee, Audience = [lee] }, id)).Content.ShouldBe(NoArtifact);
        (await f.ReadArtifactAsync(group with { Speaker = fam.Gus, Audience = [fam.Gus] }, id)).Content.ShouldBe(NoArtifact);
        (await f.ReadArtifactAsync(group with { Audience = [fam.Jeff, fam.Amanda, lee] }, id)).Content.ShouldBe(NoArtifact);
    }
}
