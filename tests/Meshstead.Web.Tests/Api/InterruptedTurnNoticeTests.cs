using System.Text.Json;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A turn closed as interrupted is announced from its own record: to its own pinned audience still in the room, the admins
/// among them with the detail, never to the audience of the turn that closed it. A turn that took over a stalled one's chat
/// (a new start or a resume), and a start redelivered past its own lease, each announce the stalled turn this way. A turn with
/// no stored audience is announced to nobody. Each person has their own connection; every negative is fenced by a sentinel.
/// </summary>
[Collection("meshstead")]
public class InterruptedTurnNoticeTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Plain = "Jules couldn't answer just now — try again.";
    private static TimeSpan Lease => TurnSettings.Lease(TurnSettings.DefaultTimeout);
    private static DateTimeOffset PastItsLease => DateTimeOffset.UtcNow - Lease - TimeSpan.FromSeconds(1);

    private static Guid TurnFor(Guid trigger) => TurnIds.ForTrigger(trigger, "jules").Value;

    private static bool Of(JsonElement p, Guid turn) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty("turnId", out var t) && t.ValueKind == JsonValueKind.String && t.GetGuid() == turn;

    /// <summary>The names of the hub events about <paramref name="turn"/> that <paramref name="client"/> has had, in order.</summary>
    private static List<string> HubFor(HubClient client, Guid turn) => client.Received.Where(r => Of(r.Payload, turn)).Select(r => r.Name).ToList();

    private static JsonElement FailureOf(HubClient client, Guid turn) =>
        client.Received.Single(r => r.Name == "turnFailed" && Of(r.Payload, turn)).Payload;

    private async Task<Guid> SecondAdminAsync(Family fam) => (await f.AddPersonAsync(fam.Jeff, "Second admin", OrgRole.Admin)).PersonId;

    private async Task<HubClient> JoinedAsync(Guid person, Guid thread)
    {
        var client = await HubClient.ConnectAsync(f, person);
        await client.JoinAsync(thread);
        return client;
    }

    /// <summary>
    /// A turn whose runner died: started past its lease and never ended, holding the chat. <paramref name="audience"/> is who it was
    /// pinned to when it started (null: a start written before audiences were pinned).
    /// </summary>
    private async Task<Guid> StalledTurnAsync(Family fam, Guid[]? audience, TurnMode mode = TurnMode.Required)
    {
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "stuck");
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.Append(fam.GThread, new TurnStarted(TurnFor(trigger), fam.Jeff, "jules", trigger, mode, PastItsLease,
            Audience: audience is null ? null : [.. audience]));
        await session.SaveChangesAsync();
        return trigger;
    }

    /// <summary>Sets a room's people behind the route's back: no RoomPeopleChanged, so a removed person's connection stays in the chat's group.</summary>
    private async Task SetPeopleDirectlyAsync(Guid room, params Guid[] people)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        var r = (await session.LoadAsync<Room>(room))!;
        r.People = [.. people];
        session.Store(r);
        await session.SaveChangesAsync();
    }

    private Task PostAsync(Guid person, Guid thread, string text) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Post.Json(new { text }).ToUrl($"/api/threads/{thread}/messages"); s.StatusCodeShouldBe(202); });

    [Fact]
    public async Task a_late_joiner_who_saw_the_stalled_turn_is_told_it_failed_when_a_resume_takes_the_chat()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["danger_tool"]);
        await using var jeff = await JoinedAsync(fam.Jeff, fam.GThread); // an admin in both turns' audiences

        // The resuming turn parks on Amanda's card while the room is Jeff and Amanda: that is its audience.
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));
        f.Model.Reply = _ => "all done";
        await f.PostTrackedAsync(fam.Amanda, fam.GThread, "@jules please do it");
        var asked = (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalRequested>().Single();

        // Gus (a guest) joins; the next turn starts with him in it and he sees its bubble; then its runner dies.
        await f.SetRoomPeopleAsync(fam.Jeff, fam.G, fam.Jeff, fam.Amanda, fam.Gus);
        await using var gus = await JoinedAsync(fam.Gus, fam.GThread);
        var stalled = TurnFor(await StalledTurnAsync(fam, [fam.Jeff, fam.Amanda, fam.Gus]));

        // The card is answered after the stalled turn's lease ran out: the resume closes it as interrupted and takes the chat.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Amanda);
                s.Post.Url($"/api/threads/{fam.GThread}/approvals/{asked.TurnId}/{asked.CallId}/deny");
                s.StatusCodeShouldBe(204);
            })));
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnFailed>().ShouldHaveSingleItem().ShouldBe(new TurnFailed(stalled, "interrupted"));
        await jeff.WaitForAsync((n, p) => n == "turnCompleted" && Of(p, asked.TurnId));
        await HubClient.SentinelAsync(f, fam.GThread, gus, jeff);

        // Gus was in the stalled turn's audience, not the resuming one's: his bubble is cleared, with the plain message only.
        HubFor(gus, stalled).ShouldBe(["turnFailed"]);
        FailureOf(gus, stalled).GetProperty("message").GetString().ShouldBe(Plain);
        FailureOf(gus, stalled).TryGetProperty("detail", out _).ShouldBeFalse();
        // Control: the admin in its audience gets the detail.
        FailureOf(jeff, stalled).GetProperty("detail").GetString().ShouldBe("interrupted");
    }

    [Theory]
    [InlineData(TurnMode.Required)]
    [InlineData(TurnMode.Optional)] // a listening turn
    public async Task people_added_after_the_stalled_turn_began_hear_nothing_of_it_when_a_new_turn_takes_the_chat(TurnMode mode)
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var second = await SecondAdminAsync(fam);
        // The stalled turn started while Jeff was alone in the room; Amanda (a member) and an admin were added after. Set behind the
        // route's back, before anyone connects: a RoomPeopleChanged naming Amanda removed could land after she joins and drop her.
        await SetPeopleDirectlyAsync(fam.G, fam.Jeff);
        var stalled = TurnFor(await StalledTurnAsync(fam, [fam.Jeff], mode));
        await f.SetRoomPeopleAsync(fam.Jeff, fam.G, fam.Jeff, fam.Amanda, second);
        await using var jeff = await JoinedAsync(fam.Jeff, fam.GThread);
        await using var amanda = await JoinedAsync(fam.Amanda, fam.GThread);
        await using var other = await JoinedAsync(second, fam.GThread);
        f.Model.Reply = _ => "next answer";

        // A new turn starts with all three in its audience; its claim closes the stalled turn as interrupted.
        await PostAsync(fam.Jeff, fam.GThread, "@jules next");
        await jeff.WaitForAsync((n, p) => n == "turnCompleted" && !Of(p, stalled));
        var next = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().Last().TurnId;
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnFailed>().ShouldHaveSingleItem().ShouldBe(new TurnFailed(stalled, "interrupted"));
        await HubClient.SentinelAsync(f, fam.GThread, jeff, amanda, other);

        // Control: the stalled turn's own audience is told, with the detail for the admin.
        HubFor(jeff, stalled).ShouldBe(["turnFailed"]);
        FailureOf(jeff, stalled).GetProperty("detail").GetString().ShouldBe("interrupted");
        // Control: the two added are in the new turn's audience.
        HubFor(amanda, next).ShouldContain("turnStarted");
        HubFor(other, next).ShouldContain("turnStarted");
        // They never saw the stalled turn, so nothing of it reaches them: no plain message, no detail.
        HubFor(amanda, stalled).ShouldBeEmpty();
        HubFor(other, stalled).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_start_redelivered_past_its_lease_announces_its_turn_to_its_pinned_audience_not_the_room()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var second = await SecondAdminAsync(fam);
        // Started with Jeff and Amanda; its runner died. Since then an admin was added, and Amanda has left.
        var trigger = await StalledTurnAsync(fam, [fam.Jeff, fam.Amanda]);
        var turn = TurnFor(trigger);
        await f.SetRoomPeopleAsync(fam.Jeff, fam.G, fam.Jeff, fam.Amanda, second);
        await using var jeff = await JoinedAsync(fam.Jeff, fam.GThread);
        await using var amanda = await JoinedAsync(fam.Amanda, fam.GThread);
        await using var other = await JoinedAsync(second, fam.GThread);
        await SetPeopleDirectlyAsync(fam.G, fam.Jeff, second); // Amanda leaves; her connection is still in the chat's group

        // Its own RunTurn comes back after the lease: the claim closes the turn as interrupted instead of running it again.
        await f.Host.InvokeMessageAndWaitAsync(new RunTurn(fam.GThread, trigger, "jules"));
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnFailed>().ShouldHaveSingleItem().ShouldBe(new TurnFailed(turn, "interrupted"));
        await jeff.WaitForAsync((n, p) => n == "turnFailed" && Of(p, turn));
        await HubClient.SentinelAsync(f, fam.GThread, jeff, amanda, other);

        // Control: the admin in its audience still in the room is told, with the detail.
        FailureOf(jeff, turn).GetProperty("detail").GetString().ShouldBe("interrupted");
        // An admin in the room but not the turn's audience gets nothing: neither the message nor the detail.
        HubFor(other, turn).ShouldBeEmpty();
        // Amanda was in its audience, but has left the room.
        HubFor(amanda, turn).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)] // a start written before audiences were pinned
    [InlineData(true)]  // a turn from before turn records existed
    public async Task a_stalled_turn_with_no_stored_audience_is_announced_to_nobody(bool noRecord)
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var stalled = TurnFor(await StalledTurnAsync(fam, audience: null));
        if (noRecord)
        {
            await using var session = f.Host.DocumentStore().LightweightSession();
            session.Delete<TurnRecord>(stalled);
            await session.SaveChangesAsync();
        }
        await using var jeff = await JoinedAsync(fam.Jeff, fam.GThread);
        await using var amanda = await JoinedAsync(fam.Amanda, fam.GThread);
        f.Model.Reply = _ => "next answer";

        await PostAsync(fam.Amanda, fam.GThread, "@jules next");
        await jeff.WaitForAsync((n, p) => n == "turnCompleted" && !Of(p, stalled));
        // Control: it was closed, and the new turn reached both.
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnFailed>().ShouldHaveSingleItem().ShouldBe(new TurnFailed(stalled, "interrupted"));
        await HubClient.SentinelAsync(f, fam.GThread, jeff, amanda);
        jeff.Received.ShouldContain(r => r.Name == "turnStarted");
        amanda.Received.ShouldContain(r => r.Name == "turnStarted");

        // Who it was for is not known, so it fails closed: nobody is told.
        HubFor(jeff, stalled).ShouldBeEmpty();
        HubFor(amanda, stalled).ShouldBeEmpty();
    }
}
