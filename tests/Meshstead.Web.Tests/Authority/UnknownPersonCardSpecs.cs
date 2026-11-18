using Bobcat;
using Bobcat.Xunit;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Tests.Specs;

namespace Meshstead.Web.Tests.Authority;

/// <summary>
/// A card made while the room lists someone the org does not know (a person removed from the org whose id a room still holds, say). Before
/// the guest role was removed such a person was read as a guest, and a card made with them listening was marked as one a guest may see
/// (remove-guests plan, B3). With no guest role, the one rule that protects against them is the generic one: someone the org does not know
/// sees nothing (<see cref="VisibilityPolicy.CanSee"/>), so <see cref="ApprovalAuthority.CanSeeCard"/> refuses them, while the members the
/// card was made for are shown it.
/// </summary>
[BobcatFeature("A card made while the room lists someone the org does not know")]
public class UnknownPersonCardSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    private Family _fam = null!;
    private readonly Guid _stranger = Guid.NewGuid();

    [BobcatSpec]
    public async Task a_card_made_with_someone_the_org_does_not_know_is_not_shown_to_them()
    {
        // Given a shared room that lists, beside its two members, someone the org does not know
        await ASharedRoomThatListsSomeoneTheOrgDoesNotKnow();
        // And the agent will ask to act on the room
        TheAgentWillAskToActOnTheRoom();

        // When a member asks the agent in the room
        await AMemberAsksTheAgentInTheRoom();

        // Then one card waits, made for an audience that holds that person
        await OneCardWaitsMadeForAnAudienceHoldingThem();
        // And the card is not shown to them
        await TheCardIsNotShownToThem();
        // And both members are shown it
        await BothMembersAreShownIt();
    }

    [Given("a shared room that lists, beside its two members, someone the org does not know")]
    public async Task ASharedRoomThatListsSomeoneTheOrgDoesNotKnow()
    {
        _fam = await F.FamilyAsync(provider: "fake", tools: ["room_danger_tool"]);
        await using var session = F.Host.DocumentStore().LightweightSession();
        var room = (await session.LoadAsync<Room>(_fam.G))!;
        room.People = [_fam.Jeff, _fam.Amanda, _stranger];
        session.Store(room);
        await session.SaveChangesAsync();
    }

    [Given("the agent will ask to act on the room")]
    public void TheAgentWillAskToActOnTheRoom()
    {
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "room_danger_tool", "{}")]));
        F.Model.Reply = _ => "all done";
    }

    [When("a member asks the agent in the room")]
    public Task AMemberAsksTheAgentInTheRoom() =>
        WhenRequested("the member posts in the shared chat", _fam.Amanda,
            s => s.Post.Json(new { text = "@jules please do it" }).ToUrl($"/api/threads/{_fam.GThread}/messages"), answers: 202);

    [Then("one card waits, made for an audience that holds that person")]
    public async Task OneCardWaitsMadeForAnAudienceHoldingThem()
    {
        var cards = await PendingAsync();
        ClaimEqual("cards waiting", cards.Count, 1);
        if (cards.Count == 1) Claim(cards[0].Audience.Contains(_stranger), "the card's audience holds the person the org does not know");
    }

    [Then("the card is not shown to them")]
    public async Task TheCardIsNotShownToThem()
    {
        var (card, room, org) = await CardAsync();
        Claim(!org.People.ContainsKey(new PersonId(_stranger)), "the org does not know them");
        ClaimEqual("may see the card", ApprovalAuthority.CanSeeCard(new PersonId(_stranger), card, room, org), false);
        var (approve, deny) = ApprovalAuthority.For(new PersonId(_stranger), card, room, org);
        ClaimEqual("may approve", approve, false);
        ClaimEqual("may deny", deny, false);
    }

    [Then("both members are shown it")]
    public async Task BothMembersAreShownIt()
    {
        foreach (var (name, person) in new[] { ("the member who asked", _fam.Amanda), ("the admin", _fam.Jeff) })
        {
            var r = await F.Host.Scenario(s => { s.AsPerson(person); s.Get.Url($"/api/threads/{_fam.GThread}/approvals"); s.StatusCodeShouldBe(200); });
            using var json = System.Text.Json.JsonDocument.Parse(await r.ReadAsTextAsync());
            ClaimEqual($"cards shown to {name}", json.RootElement.GetArrayLength(), 1);
        }
    }

    private async Task<List<PendingApproval>> PendingAsync()
    {
        await using var q = F.Query();
        return [.. (await q.LoadAsync<ConversationThread>(_fam.GThread))!.PendingApprovals.Values];
    }

    private async Task<(PendingApproval Card, RoomId Room, OrgSnapshot Org)> CardAsync()
    {
        await using var q = F.Query();
        var thread = (await q.LoadAsync<ConversationThread>(_fam.GThread))!;
        var org = await new MartenOrgSnapshotSource(q).GetAsync(new OrgId(thread.OrgId), default);
        return (thread.PendingApprovals.Values.Single(), new RoomId(thread.RoomId), org);
    }
}
