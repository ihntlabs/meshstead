using Wolverine;
using Wolverine.Tracking;
using Meshstead.Messages;
using Meshstead.Rooms;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A call that asks first and is then approved gets the same result cap as any other call: a quarter of the model's window, never more
/// than 64,000 characters. The cap is decided with the step, stored on the call as its budget is, and copied by the grant.
/// </summary>
[Collection("meshstead")]
public class ApprovedResultCapTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<(ExecuteTool Sent, ToolCallCompleted Done, string PromptSeenByModel)> ApprovedResultAsync(int window, int length)
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["ask_echo_tool"]);
        await f.SetContextWindowAsync(window);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "ask_echo_tool", $$"""{"text":"{{new string('x', length)}}"}""")]));
        f.Model.Reply = _ => "all done";
        await f.PostTrackedAsync(fam.Jeff, fam.PJThread, "do it");
        var asked = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        var callsBeforeGrant = f.Model.Calls.Count;

        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/threads/{fam.PJThread}/approvals/{asked.TurnId}/c1/grant");
                s.StatusCodeShouldBe(204);
            })));
        var sent = tracked.Sent.MessagesOf<ExecuteTool>().ShouldHaveSingleItem();
        sent.Approved.ShouldBeTrue();
        var done = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        var modelPrompt = string.Join("\n", f.Model.Calls[callsBeforeGrant].Everything());
        return (sent, done, modelPrompt);
    }

    [Fact]
    public async Task an_approved_call_on_a_small_window_is_cut_at_the_window_cap()
    {
        var (sent, done, modelPrompt) = await ApprovedResultAsync(window: 20_000, length: 30_000);

        sent.MaxResultChars.ShouldBe(20_000);
        done.CutAtChars.ShouldBe(20_000);
        done.Content.ShouldStartWith(new string('x', 1_024) + "\n[Result cut at 20,000 characters.");
        modelPrompt.ShouldContain(new string('x', 20_000) + "\n[Result cut at 20,000 characters.");
    }

    [Fact]
    public async Task an_approved_call_on_a_large_window_keeps_sixty_four_thousand()
    {
        var (sent, done, modelPrompt) = await ApprovedResultAsync(window: 1_000_000, length: 70_000);

        sent.MaxResultChars.ShouldBe(1_000_000); // the window's share; the tools module's 64,000 is the ceiling
        done.CutAtChars.ShouldBe(64_000);
        done.Content.ShouldStartWith(new string('x', 1_024) + "\n[Result cut at 64,000 characters.");
        modelPrompt.ShouldContain(new string('x', 64_000) + "\n[Result cut at 64,000 characters.");
    }
}
