using System.Text.Json;
using Meshstead.Rooms;
using Meshstead.Web.Tests.Api;

namespace Meshstead.Web.Tests.Authority;

/// <summary>
/// An approval card says whether its turn is a listening one (plan v5, Task 4), so the client can offer Send away on it: in the
/// thread's approvals and in the hub's <c>approvalRequested</c>, from the turn's mode, with nothing stored on the card.
/// <c>yoloEligible</c> follows <c>listening</c> on the wire so older clients ignore both.
/// </summary>
[Collection("meshstead")]
public class ListeningCardTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly string[] CardNames =
    [
        "turnId", "callId", "agent", "tool", "arguments", "reason", "owner", "ownerName", "target", "canApprove", "canDeny", "requestedAt",
        "expiresAt", "turnKey", "standingKey", "standingLabel", "canAllowTurn", "canAlwaysAllow", "turnLabel", "listening", "yoloEligible",
    ];

    private static readonly string[] HubCardNames = ["threadId", .. CardNames];

    private async Task<(Family Fam, Guid Listening, Guid Named)> TwoCardsAsync()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["danger_tool"]);
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");
        // An untagged message to an engaged agent is a listening turn; "@jules" is a named one. Each parks on its own card.
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "clear out the old notes");
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c2", "danger_tool", "{}")]));
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "@jules and the old photos");
        var turns = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().ToList();
        var listening = turns.Single(t => t.Mode == TurnMode.Optional).TurnId;
        var named = turns.Last(t => t.Mode == TurnMode.Required).TurnId;
        return (fam, listening, named);
    }

    [Fact]
    public async Task the_approvals_view_says_which_cards_are_a_listening_turns()
    {
        var (fam, listening, named) = await TwoCardsAsync();

        var r = await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url($"/api/threads/{fam.GThread}/approvals"); s.StatusCodeShouldBe(200); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        var cards = json.RootElement.EnumerateArray().ToList();

        cards.Count.ShouldBe(2);
        cards.ShouldAllBe(c => c.EnumerateObject().Select(p => p.Name).SequenceEqual(CardNames), "the wire names, with listening and yoloEligible last");
        cards.ToDictionary(c => c.GetProperty("turnId").GetGuid(), c => c.GetProperty("listening").GetBoolean())
            .ShouldBe(new Dictionary<Guid, bool> { [listening] = true, [named] = false });
    }

    [Fact]
    public async Task the_approval_requested_event_says_which_card_is_a_listening_turns()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["danger_tool"]);
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);
        await amanda.JoinAsync(fam.GThread);

        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "clear out the old notes");
        var heard = await amanda.WaitForAsync((n, _) => n == "approvalRequested");
        amanda.Clear();
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c2", "danger_tool", "{}")]));
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "@jules and the old photos");
        var asked = await amanda.WaitForAsync((n, _) => n == "approvalRequested");

        heard.EnumerateObject().Select(p => p.Name).ShouldBe(HubCardNames, "the wire names, with listening and yoloEligible last");
        heard.GetProperty("listening").GetBoolean().ShouldBeTrue();
        asked.EnumerateObject().Select(p => p.Name).ShouldBe(HubCardNames);
        asked.GetProperty("listening").GetBoolean().ShouldBeFalse();
    }
}
