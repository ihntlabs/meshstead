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
/// Leak suite, artifacts: an artifact is read only when everyone the turn speaks to may see it, judged against the org
/// as it is now; one they may not, one from another org and one that isn't there all answer the same.
/// </summary>
[Collection("meshstead")]
public class ArtifactLeakTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly string[] AgentTools = ["artifact_read", "echo_tool", "terminal", "read_file"];

    private Task<Family> FamilyAsync() => f.FamilyAsync(provider: "fake", tools: AgentTools);

    private async Task SetPeopleAsync(Guid admin, Guid room, params Guid[] people) =>
        await f.Host.Scenario(s => { s.AsPerson(admin); s.Put.Json(people).ToUrl($"/api/rooms/{room}/people"); s.StatusCodeShouldBe(204); });

    /// <summary>A long text with <paramref name="marker"/> only past the cut, so only the artifact holds it.</summary>
    private static string LongWith(string marker) => Numbered(7_000) + marker;

    [Fact]
    public async Task jeffs_private_artifact_cannot_be_read_from_the_family_room()
    {
        var fam = await FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var mine = await f.SeedArtifactAsync(org, $"person:{fam.Jeff}", "salary-4242");
        // The room's own scope, but another org's.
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
        var alone = new Where(org, fam.PJ, fam.Jeff, [fam.Jeff]);
        (await f.ReadArtifactAsync(alone, mine.Id)).Content.ShouldContain("salary-4242");
    }

    [Fact]
    public async Task a_person_removed_from_the_room_cannot_read_its_artifact()
    {
        var fam = await FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var k = await f.CreateSharedRoomAsync(fam.Jeff, "Planning", [fam.Jeff, fam.Amanda], ["jules"]);
        var artifact = await f.SeedArtifactAsync(org, $"room:{k}", "surprise-6161");
        var amandaAlone = new Where(org, await f.PrivateRoomAsync(fam.Amanda), fam.Amanda, [fam.Amanda]);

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
        var org = await f.OrgOfAsync(fam.Jeff);
        var broken = await f.SeedArtifactAsync(org, "not a scope", "broken-7171");
        var fine = await f.SeedArtifactAsync(org, $"person:{fam.Jeff}", "fine-7272");
        var alone = new Where(org, fam.PJ, fam.Jeff, [fam.Jeff]);

        var read = await f.ReadArtifactAsync(alone, broken.Id);
        read.Outcome.ShouldBe(ToolOutcome.Failed);
        read.Content.ShouldBe(NoArtifact);
        // Control: the same reader, an artifact whose scope reads.
        (await f.ReadArtifactAsync(alone, fine.Id)).Content.ShouldContain("fine-7272");
    }

    [Fact]
    public async Task an_artifact_read_in_private_is_withheld_when_the_step_is_seen_in_a_shared_room()
    {
        var fam = await FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var bench = await f.CreateSharedRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, bench);
        var artifact = await f.SeedArtifactAsync(org, $"person:{fam.Jeff}", "salary-8181");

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
}
