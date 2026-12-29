using Meshstead.Rooms;

namespace Meshstead.Web.Tests.Api;

/// <summary>A tool result is cut for the model's window: a quarter of it, never more than 64,000 characters, from a turn's real step.</summary>
[Collection("meshstead")]
public class ResultCapTurnTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static FakeCall Echo(string text) => new("c1", "echo_tool", $$"""{"text":"{{text}}"}""");

    private async Task<(ToolCallCompleted Completed, string PromptSeenByModel)> ResultOfAsync(int? window, int length)
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["echo_tool"]);
        await f.SetContextWindowAsync(window);
        var before = f.Model.Calls.Count;
        f.Model.Script(new FakeStep(Calls: [Echo(new string('x', length))]), new FakeStep("done"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "read it");

        var completed = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        var modelPrompt = string.Join("\n", f.Model.Calls[before + 1].Everything());
        return (completed, modelPrompt);
    }

    [Fact]
    public async Task a_small_window_cuts_a_result_earlier()
    {
        var (completed, modelPrompt) = await ResultOfAsync(window: 20_000, length: 30_000);

        completed.CutAtChars.ShouldBe(20_000);
        completed.Content.ShouldStartWith(new string('x', 1_024) + "\n[Result cut at 20,000 characters.");
        modelPrompt.ShouldContain(new string('x', 20_000) + "\n[Result cut at 20,000 characters.");
    }

    [Fact]
    public async Task a_large_window_keeps_sixty_four_thousand()
    {
        var (completed, modelPrompt) = await ResultOfAsync(window: 1_000_000, length: 70_000);

        completed.CutAtChars.ShouldBe(64_000);
        completed.Content.ShouldStartWith(new string('x', 1_024) + "\n[Result cut at 64,000 characters.");
        modelPrompt.ShouldContain(new string('x', 64_000) + "\n[Result cut at 64,000 characters.");
    }
}
