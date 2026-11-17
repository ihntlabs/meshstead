using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;

namespace Meshstead.Web.Tests;

/// <summary>
/// Test data for the guest-history rule. Joins and posts both go through the API, so each is stamped by the fixture's
/// <see cref="TestClock"/>: a test sets a join time and a message time by moving that clock, and never mixes it with
/// <c>SeedMessageAsync</c>, which stamps the wall clock.
/// </summary>
public static class GuestTestData
{
    /// <summary>Adds <paramref name="guest"/> to a shared room, as <paramref name="admin"/>, keeping everyone already in it. The join is stamped by the fixture's clock.</summary>
    public static async Task AddGuestToRoomAsync(this MeshsteadFixture f, Guid admin, Guid room, Guid guest)
    {
        await using var q = f.Query();
        var current = (await q.LoadAsync<Room>(room))!.People;
        await f.SetRoomPeopleAsync(admin, room, [.. current, guest]);
    }

    /// <summary>Posts as <paramref name="person"/> (202) and returns the message's id; the post is stamped by the fixture's clock. It does not wait for a turn.</summary>
    public static async Task<Guid> PostAsAsync(this MeshsteadFixture f, Guid person, Guid thread, string text)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Post.Json(new { text }).ToUrl($"/api/threads/{thread}/messages");
            s.StatusCodeShouldBe(202);
        });
        return (await r.ReadAsJsonAsync<MessageAccepted>())!.MessageId;
    }

    /// <summary>One more guest, "Second guest", added to the org by <paramref name="admin"/>. Not in any room.</summary>
    public static async Task<Guid> SecondGuestAsync(this MeshsteadFixture f, Guid admin) =>
        (await f.AddPersonAsync(admin, "Second guest", OrgRole.Guest)).PersonId;
}
