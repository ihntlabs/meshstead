using System.Text.Json;
using Meshstead.Rooms;
using Meshstead.Turns;
using Microsoft.Extensions.AI;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// Leak suite, a step as a whole: what the agent said beside its calls and what it asked them to do can carry what it had
/// read. A step's text and every call's arguments are withheld from an audience when a call in it is withheld, when an
/// earlier step of its turn had one, or when the audience may not see what the step had read.
/// </summary>
[Collection("meshstead")]
public class StepLeakTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly string[] AgentTools = ["terminal", "echo_tool"];

    private static string Echo(string text) => JsonSerializer.Serialize(new { text });
    private static string Command(string command) => JsonSerializer.Serialize(new { command });

    private async Task<(Family Fam, Guid Room, Guid Thread)> WorkbenchAsync()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: AgentTools);
        // A room that holds only Jeff: his commands run in his own workspace, and their results are his alone.
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        return (fam, room, await f.StartThreadAsync(fam.Jeff, room));
    }

    private async Task AmandaJoinsAsync(Family fam, Guid room) =>
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff, fam.Amanda }).ToUrl($"/api/rooms/{room}/people"); s.StatusCodeShouldBe(204); });

    /// <summary>Amanda asks in <paramref name="thread"/>; returns the prompt the model was given.</summary>
    private async Task<IList<ChatMessage>> AmandaAsksAsync(Family fam, Guid thread)
    {
        var before = f.Model.Calls.Count;
        f.Model.Script(new FakeStep("ok"));
        await f.PostAndWaitAsync(fam.Amanda, thread, "@jules what happened?");
        return f.Model.Calls[before];
    }

    private static List<FunctionCallContent> CallsIn(IList<ChatMessage> prompt) =>
        prompt.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();

    [Fact]
    public async Task a_steps_narration_beside_a_withheld_call_never_reaches_a_later_shared_room_prompt()
    {
        var (fam, room, thread) = await WorkbenchAsync();
        f.Model.Script(new FakeStep("Reading your token-6161 notes.", Calls: [new FakeCall("c1", "terminal", Command("cat notes.txt"))]), new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules read my notes");

        await AmandaJoinsAsync(fam, room);
        var prompt = await AmandaAsksAsync(fam, thread);

        CallsIn(prompt).ShouldHaveSingleItem().CallId.ShouldBe("c1");
        prompt.Everything().ShouldContain(PromptBuilder.WithheldResult);
        prompt.Everything().ShouldNotContain(t => t.Contains("token-6161"));
    }

    [Fact]
    public async Task a_later_step_in_the_same_turn_is_withheld_after_an_earlier_withheld_call()
    {
        var (fam, room, thread) = await WorkbenchAsync();
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c1", "terminal", Command("cat notes.txt"))]),
            new FakeStep("Now the token-8181 part.", Calls: [new FakeCall("c2", "echo_tool", Echo("token-8080"))]),
            new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules read my notes");

        await AmandaJoinsAsync(fam, room);
        var prompt = await AmandaAsksAsync(fam, thread);

        var calls = CallsIn(prompt);
        calls.Select(c => c.CallId).ShouldBe(["c1", "c2"]);
        calls.ShouldAllBe(c => c.Arguments == null || c.Arguments.Count == 0);
        prompt.Everything().ShouldNotContain(t => t.Contains("token-8181"));
    }

    [Fact]
    public async Task an_ordinary_step_still_shows_its_text_and_arguments()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: AgentTools);
        f.Model.Script(new FakeStep("Echoing narration-ok.", Calls: [new FakeCall("c1", "echo_tool", Echo("args-ok"))]), new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules echo it");

        var prompt = await AmandaAsksAsync(fam, fam.GThread);

        var call = CallsIn(prompt).ShouldHaveSingleItem();
        call.Arguments!["text"]!.ToString().ShouldBe("args-ok");
        prompt.Everything().ShouldContain(t => t.Contains("narration-ok"));
        prompt.Everything().ShouldNotContain(PromptBuilder.WithheldResult);
    }
}
