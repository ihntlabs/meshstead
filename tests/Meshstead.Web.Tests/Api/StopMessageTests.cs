using System.ClientModel;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Meshstead.Rooms;
using Meshstead.Turns;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// What a person is told when a named turn in their private chat stops without an answer, and that "continue" then really does carry
/// on. The listening-turn version is in EngagedWorkTests; these are the path the owner meets.
/// </summary>
[Collection("meshstead")]
public class StopMessageTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private TurnSettings Settings => f.Host.Services.GetRequiredService<TurnSettings>();

    private static FakeCall Echo(string id, string text) => new(id, "echo_tool", $$"""{"text":"{{text}}"}""");

    private static bool Of(JsonElement p, Guid turn) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty("turnId", out var t) && t.ValueKind == JsonValueKind.String && t.GetGuid() == turn;

    /// <summary>After "continue", the next prompt holds the stopped turn's call and its result, in order: the ask, the result, "continue".</summary>
    private async Task ContinueCarriesTheStoppedStepsAsync(Family fam)
    {
        var before = f.Model.Calls.Count;
        f.Model.Script(new FakeStep("carried on"));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "continue");

        var prompt = f.Model.Calls[before].ToList();
        prompt.Where(m => m.Role == ChatRole.Tool).SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .ShouldContain(r => r.CallId == "c1" && r.Result!.ToString()!.Contains("alpha-7171"));
        var askedAt = prompt.FindIndex(m => m.Role == ChatRole.User && m.Text.Contains("do the long thing"));
        var resultAt = prompt.FindIndex(m => m.Role == ChatRole.Tool);
        var continueAt = prompt.FindIndex(m => m.Role == ChatRole.User && m.Text.Contains("continue"));
        askedAt.ShouldBeGreaterThan(0);
        resultAt.ShouldBeGreaterThan(askedAt);
        continueAt.ShouldBeGreaterThan(resultAt);
        (await f.AgentMessagesAsync(fam.PJThread)).ShouldHaveSingleItem().Text.ShouldBe("carried on");
    }

    [Fact]
    public async Task a_named_private_turn_at_the_step_limit_says_what_happened_and_continue_carries_on()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["echo_tool"]);
        Settings.MaxSteps = 1;
        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff); // an admin: he also gets the detail
        await jeff.JoinAsync(fam.PJThread);
        f.Model.Script(new FakeStep(Calls: [Echo("c1", "alpha-7171")]), new FakeStep(null, [Echo("c2", "beta")]));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "do the long thing");

        var failedEvent = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnFailed>().ShouldHaveSingleItem();
        var failed = await jeff.WaitForAsync((n, p) => n == "turnFailed" && Of(p, failedEvent.TurnId));
        failed.GetProperty("message").GetString().ShouldBe(
            "Jules used up its 1 step on this and stopped before giving an answer. Say \"continue\" and it will carry on from there.");
        failed.GetProperty("detail").GetString().ShouldBe("step limit: no answer after 1 tool steps");
        await ContinueCarriesTheStoppedStepsAsync(fam);
    }

    [Fact]
    public async Task a_named_private_turn_whose_prompt_will_not_fit_says_so_and_continue_goes_on()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["echo_tool"]);
        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff);
        await jeff.JoinAsync(fam.PJThread);
        const string overflow = "This model's maximum context length is 1000 tokens";
        // Step 1 reads something. Step 2 overflows, and there is nothing older to summarise (the thread is one short question), so it
        // overflows again: the turn fails, and nothing is retried.
        f.Model.Script(new FakeStep(Calls: [Echo("c1", "alpha-7171")]), new FakeStep(Throw: new ClientResultException(overflow)),
            new FakeStep(Throw: new ClientResultException(overflow)));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "do the long thing");

        var failedEvent = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnFailed>().ShouldHaveSingleItem();
        failedEvent.Reason.ShouldStartWith("context:");
        var failed = await jeff.WaitForAsync((n, p) => n == "turnFailed" && Of(p, failedEvent.TurnId));
        failed.GetProperty("message").GetString().ShouldBe(
            "Jules ran out of room for this conversation before giving an answer. Say \"continue\" and it will carry on from a summary of what it has done so far.");
        failed.GetProperty("detail").GetString().ShouldBe(failedEvent.Reason);
        await ContinueCarriesTheStoppedStepsAsync(fam);
    }
}
