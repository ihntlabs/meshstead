using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Memories;

namespace Meshstead.Web.Tests.Memories;

[Collection("meshstead")]
public class PeopleCardsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task groups_visible_about_facts_with_self_first_agent_filter_and_visibility_revocation()
    {
        var fam = await f.FamilyAsync(); // Jeff (admin), Amanda (member, in Family G), Gus (member, not in G)
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var otherOrgId = Guid.NewGuid();
        var otherPersonId = Guid.NewGuid();

        await f.CreateAgentAsync(fam.Jeff, id: "scout", displayName: "Scout");

        var pjMsg = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "I drink pour-over coffee.");
        var gMsgAmanda = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "Amanda runs marathons.");
        var gMsgGeneral = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "Team deploys on Tuesdays.");
        var now = f.Clock.GetUtcNow();

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new Person { Id = otherPersonId, OrgId = otherOrgId, DisplayName = "Stranger", Role = OrgRole.Member });
            s.Insert(new LearnedMemory
            {
                Id = Guid.NewGuid(), OrgId = orgId, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
                Text = "Jeff drinks pour-over coffee.", Sources = [pjMsg], About = fam.Jeff, At = now.AddMinutes(-3),
            });
            s.Insert(new LearnedMemory
            {
                Id = Guid.NewGuid(), OrgId = orgId, Agent = "scout", Home = $"room:{fam.G}", ThreadId = fam.GThread,
                Text = "Amanda runs marathons.", Sources = [gMsgAmanda], About = fam.Amanda, At = now.AddMinutes(-2),
            });
            // General room fact (About == null) must NOT appear in People Cards.
            s.Insert(new LearnedMemory
            {
                Id = Guid.NewGuid(), OrgId = orgId, Agent = "jules", Home = $"room:{fam.G}", ThreadId = fam.GThread,
                Text = "Team deploys on Tuesdays.", Sources = [gMsgGeneral], About = null, At = now.AddMinutes(-1),
            });
            // Cross-org and unknown About IDs must be skipped.
            s.Insert(new LearnedMemory
            {
                Id = Guid.NewGuid(), OrgId = orgId, Agent = "jules", Home = $"room:{fam.G}", ThreadId = fam.GThread,
                Text = "Cross-org fact.", Sources = [gMsgGeneral], About = otherPersonId, At = now,
            });
            s.Insert(new LearnedMemory
            {
                Id = Guid.NewGuid(), OrgId = orgId, Agent = "jules", Home = $"room:{fam.G}", ThreadId = fam.GThread,
                Text = "Unknown person fact.", Sources = [gMsgGeneral], About = Guid.NewGuid(), At = now,
            });
            await s.SaveChangesAsync();
        }

        // Jeff sees his own card first (IsSelf=true), then Amanda alphabetically; null/unknown/cross-org omitted.
        var jeffCards = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/me/people-cards");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<List<PersonCardView>>()!;

        jeffCards.Count.ShouldBe(2);
        jeffCards[0].PersonId.ShouldBe(fam.Jeff);
        jeffCards[0].IsSelf.ShouldBeTrue();
        jeffCards[0].Facts.ShouldHaveSingleItem().Text.ShouldBe("Jeff drinks pour-over coffee.");
        jeffCards[0].Facts[0].From.Kind.ShouldBe("private");

        jeffCards[1].PersonId.ShouldBe(fam.Amanda);
        jeffCards[1].IsSelf.ShouldBeFalse();
        jeffCards[1].Facts.ShouldHaveSingleItem().Text.ShouldBe("Amanda runs marathons.");
        jeffCards[1].Facts[0].From.Kind.ShouldBe("room");
        jeffCards[1].Facts[0].From.RoomId.ShouldBe(fam.G);

        // Agent filter narrows to only Scout's facts.
        var scoutOnly = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/me/people-cards?agent=scout");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<List<PersonCardView>>()!;
        scoutOnly.ShouldHaveSingleItem().PersonId.ShouldBe(fam.Amanda);

        // Amanda only sees her own card from Family G (not Jeff's private chat).
        var amandaCards = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/me/people-cards");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<List<PersonCardView>>()!;
        amandaCards.ShouldHaveSingleItem().PersonId.ShouldBe(fam.Amanda);
        amandaCards[0].IsSelf.ShouldBeTrue();

        // Removing Amanda from Family G revokes visibility of the G fact immediately.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new[] { fam.Jeff }).ToUrl($"/api/rooms/{fam.G}/people");
            s.StatusCodeShouldBe(204);
        });

        var amandaAfterRemoval = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/me/people-cards");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<List<PersonCardView>>()!;
        amandaAfterRemoval.ShouldBeEmpty();

        // Deleting the source message hides Jeff's private fact as well.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Delete.Url($"/api/threads/{fam.PJThread}/messages/{pjMsg}");
            s.StatusCodeShouldBe(204);
        });

        var jeffAfterDelete = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/me/people-cards");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<List<PersonCardView>>()!;
        jeffAfterDelete.ShouldHaveSingleItem().PersonId.ShouldBe(fam.Amanda);
    }
}
