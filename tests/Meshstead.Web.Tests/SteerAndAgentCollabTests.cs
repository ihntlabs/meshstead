using System.Net;
using Alba;
using Marten;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests;

[Collection("meshstead")]
public class SteerAndAgentCollabTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task steer_validates_audience_room_state_and_text_bounds()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.HoldCall(1, reached, release);

        var postTask = f.PostTrackedAsync(fam.Jeff, fam.GThread, "@jules write a long report");
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Find the running turn id
        var runningRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/threads/{fam.GThread}/turns/running");
            s.StatusCodeShouldBe(200);
        });
        var running = (await runningRes.ReadAsJsonAsync<List<RunningTurnView>>())!;
        running.Count.ShouldBe(1);
        var turnId = running[0].TurnId;

        // 400 on empty / > 4000 chars
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { text = "   " }).ToUrl($"/api/threads/{fam.GThread}/turns/{turnId}/steer");
            s.StatusCodeShouldBe(400);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { text = new string('x', Meshstead.Web.Chat.Messages.MaxSteerLength + 1) }).ToUrl($"/api/threads/{fam.GThread}/turns/{turnId}/steer");
            s.StatusCodeShouldBe(400);
        });

        // 404 for non-member (Gus) and wrong thread
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Gus);
            s.Post.Json(new { text = "hi" }).ToUrl($"/api/threads/{fam.GThread}/turns/{turnId}/steer");
            s.StatusCodeShouldBe(404);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { text = "hi" }).ToUrl($"/api/threads/{fam.PJThread}/turns/{turnId}/steer");
            s.StatusCodeShouldBe(404);
        });

        // 200 OK for Amanda (in turn's pinned audience)
        var steerRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { text = "Focus on section 2" }).ToUrl($"/api/threads/{fam.GThread}/turns/{turnId}/steer");
            s.StatusCodeShouldBe(200);
        });
        var steered = (await steerRes.ReadAsJsonAsync<SteerTurnResponse>())!;
        steered.TurnId.ShouldBe(turnId);
        steered.By.ShouldBe(fam.Amanda);
        steered.ByName.ShouldBe("Amanda");
        steered.Text.ShouldBe("Focus on section 2");

        // Running turns endpoint includes Steering
        var runningAfterRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/threads/{fam.GThread}/turns/running");
            s.StatusCodeShouldBe(200);
        });
        var runningAfter = (await runningAfterRes.ReadAsJsonAsync<List<RunningTurnView>>())!;
        runningAfter[0].Steering.ShouldNotBeNull();
        runningAfter[0].Steering!.Count.ShouldBe(1);
        runningAfter[0].Steering![0].ByName.ShouldBe("Amanda");
        runningAfter[0].Steering![0].Text.ShouldBe("Focus on section 2");

        // Release the held model call -> DecideNextHandler detects steering, discards stale reply, re-runs with steering in tail
        release.SetResult();
        await postTask;

        f.Model.Calls.Count.ShouldBeGreaterThanOrEqualTo(2);
        var secondTail = f.Model.Calls[1].TailText();
        secondTail.ShouldContain("## Mid-turn steering from the user");
        secondTail.ShouldContain("- [Amanda]: Focus on section 2");

        // 409 once turn has completed
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { text = "Too late" }).ToUrl($"/api/threads/{fam.GThread}/turns/{turnId}/steer");
            s.StatusCodeShouldBe(409);
        });
    }

    [Fact]
    public async Task agent_to_agent_mention_in_shared_room_chains_turn_and_exposes_hop_metadata()
    {
        var setup = await f.SetupOrgAsync("Jeff");
        await f.CreateAgentAsync(setup.PersonId, id: "alpha", provider: "fake", displayName: "Alpha");
        await f.CreateAgentAsync(setup.PersonId, id: "beta", provider: "fake", displayName: "Beta");
        var roomId = await f.CreateSharedRoomAsync(setup.PersonId, "Collab", [setup.PersonId], ["alpha", "beta"]);
        var threadId = await f.StartThreadAsync(setup.PersonId, roomId);

        var call = 0;
        f.Model.Reply = _ => ++call == 1 ? "I will hand this to @beta for review." : "Reviewed and approved.";

        await f.PostAndWaitAsync(setup.PersonId, threadId, "@alpha start task");

        var msgRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Get.Url($"/api/threads/{threadId}/messages");
            s.StatusCodeShouldBe(200);
        });
        var messages = (await msgRes.ReadAsJsonAsync<List<MessageView>>())!;
        messages.Count.ShouldBe(3);

        var alphaMsg = messages[1];
        alphaMsg.AuthorId.ShouldBe("alpha");
        alphaMsg.AgentHop.ShouldBe(0);
        alphaMsg.InReplyTo.ShouldBe(messages[0].MessageId);

        var betaMsg = messages[2];
        betaMsg.AuthorId.ShouldBe("beta");
        betaMsg.AgentHop.ShouldBe(1);
        betaMsg.InReplyTo.ShouldBe(alphaMsg.MessageId);
    }
}
