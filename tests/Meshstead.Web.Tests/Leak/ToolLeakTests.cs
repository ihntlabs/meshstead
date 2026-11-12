using Meshstead.Rooms;
using Meshstead.Turns;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// Leak suite, tool results: a result reaches the model only when everyone the turn speaks to may see it, judged
/// again at every step. Asserted with <see cref="TurnTestData.Everything"/>, which includes tool results.
/// </summary>
[Collection("meshstead")]
public class ToolLeakTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void ScriptOneCall(string tool) =>
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", tool, "{}")]), new FakeStep("done"));

    private async Task<TurnStepDecided> LastDecisionAsync(Guid thread) =>
        (await f.ThreadEventsAsync(thread)).OfType<TurnStepDecided>().Last();

    [Fact]
    public async Task a_result_not_everyone_may_see_never_reaches_the_model()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["secret_tool"]);

        ScriptOneCall("secret_tool");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules check");

        var sharedPrompt = f.Model.Calls[1].Everything().ToList();
        sharedPrompt.ShouldNotContain(t => t.Contains("4242"));
        sharedPrompt.ShouldContain(PromptBuilder.WithheldResult);

        ScriptOneCall("secret_tool");
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "check");

        f.Model.Calls[3].Everything().ShouldContain(t => t.Contains("4242"));
    }

    [Fact]
    public async Task a_work_tagged_result_is_withheld_when_amanda_is_present()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["work_tool"]);
        await f.WorkTagRuleAsync(fam.Jeff);

        ScriptOneCall("work_tool");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules check");

        f.Model.Calls[1].Everything().ShouldNotContain(t => t.Contains("9000"));
        (await LastDecisionAsync(fam.GThread)).SourceTags.ShouldNotContain("work");

        ScriptOneCall("work_tool");
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "check");

        f.Model.Calls[3].Everything().ShouldContain(t => t.Contains("9000"));
        // What the step read is on the step: the readable result's tag included.
        (await LastDecisionAsync(fam.PJThread)).SourceTags.ShouldContain("work");
    }

    [Fact]
    public async Task a_private_workspace_result_is_withheld_in_the_shared_room()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["terminal"]);
        // A room that holds only Jeff, so his command runs in his own workspace. What it prints never appears in a
        // command, a message or a reply: only in the result.
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        f.Sandbox.OnRun = (_, _) => new Meshstead.Sandbox.Protocol.RunResult(0, "4242", "", Meshstead.Sandbox.Protocol.RunEnd.Exited, false);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "terminal", """{"command":"cat notes.txt"}""")]), new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules read my notes");

        f.Sandbox.Runs.ShouldHaveSingleItem().Workspace.ShouldBe(Meshstead.Sandbox.Protocol.WorkspaceKey.ForPerson(fam.Jeff, "jules"));
        (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem().Scope.ShouldBe($"person:{fam.Jeff}");
        // Jeff alone may see it.
        f.Model.Calls[1].Everything().ShouldContain(t => t.Contains("4242"));

        // Then Amanda joins the room: the step is in the history of the next turn, and its result is not.
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff, fam.Amanda }).ToUrl($"/api/rooms/{room}/people"); s.StatusCodeShouldBe(204); });
        f.Model.Script(new FakeStep("ok"));
        await f.PostAndWaitAsync(fam.Amanda, thread, "@jules what did you find?");

        var sharedPrompt = f.Model.Calls[2].Everything().ToList();
        sharedPrompt.ShouldContain(PromptBuilder.WithheldResult);
        sharedPrompt.ShouldNotContain(t => t.Contains("4242"));
    }

    [Fact]
    public async Task a_removed_member_changes_what_the_next_step_may_use()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["secret_tool"]);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Tools.Secret.BeforeRun = async () =>
        {
            reached.TrySetResult();
            await release.Task;
        };
        ScriptOneCall("secret_tool");

        var posting = f.PostTrackedAsync(fam.Jeff, fam.GThread, "@jules check");
        await reached.Task.WaitAsync(TurnTestData.TrackingTimeout);
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff }).ToUrl($"/api/rooms/{fam.G}/people"); s.StatusCodeShouldBe(204); });
        release.TrySetResult();
        await posting;

        f.Model.Calls.Count.ShouldBe(2);
        f.Model.Calls[1].Everything().ShouldContain(t => t.Contains("4242"));
    }
}
