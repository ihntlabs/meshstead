using System.Text.Json;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Meshstead.Web.Tests.Api;
using Microsoft.AspNetCore.SignalR;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// What a shared file's live notice (<c>turnPart</c>) tells whom. It goes only to a connection whose person is in the room
/// now and may see the part, however open the connection still is: the part's visibility is its result's, and the hub
/// decides it per connection.
/// <para>And who may fetch a file or see it listed: someone in the thread's room now whom the file's visibility lets see it,
/// against the org as it is now. Every other answer is the same 404: the id is not a capability.</para>
/// </summary>
[Collection("meshstead")]
public class FileLeakTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string[] PartIds(HubClient client) =>
        [.. client.Received.Where(r => r.Name == "turnPart").Select(r => r.Payload.GetProperty("part").GetProperty("partId").GetString()!)];

    /// <summary>
    /// A group-wide event sent after the parts: once it reaches a connection, anything sent to it before has too (the
    /// same device as in <c>tool_activity_reaches_room_members_only</c>), so what it did not receive it was never sent.
    /// </summary>
    private async Task SentinelAsync(Guid thread, params HubClient[] clients)
    {
        // Its own mark, so a second sentinel in one test is not answered by the first.
        var mark = Guid.NewGuid().ToString();
        await f.Host.Services.GetRequiredService<IHubContext<ChatHub>>().Clients.Group(ChatHub.Group(thread)).SendAsync("sentinel", new { mark });
        foreach (var c in clients) await c.WaitForAsync((n, p) => n == "sentinel" && p.GetProperty("mark").GetString() == mark);
    }

    [Fact]
    public async Task a_turn_part_is_sent_only_to_connections_that_may_see_it()
    {
        var fam = await f.FamilyAsync();
        var turn = await f.StartTurnWithTwoOpenCallsAsync(fam.GThread, fam.Jeff, fam.Jeff, fam.Amanda);
        await using var owner = await HubClient.ConnectAsync(f, fam.Jeff);
        await using var member = await HubClient.ConnectAsync(f, fam.Amanda);
        await owner.JoinAsync(fam.GThread);
        await member.JoinAsync(fam.GThread);
        var privateRead = ArtifactIds.New();
        var forTheRoom = ArtifactIds.New();

        // The asker's own workspace was read: the result, and so the file, is for the asker alone, though the room is the group's.
        await f.ReplyWithFilesAsync(fam.GThread, turn, "c1", $"person:{fam.Jeff}", privateRead);
        // Control: a room-scoped file reaches both.
        await f.ReplyWithFilesAsync(fam.GThread, turn, "c2", $"room:{fam.G}", forTheRoom);
        await SentinelAsync(fam.GThread, owner, member);

        PartIds(owner).ShouldBe([privateRead, forTheRoom]);
        PartIds(member).ShouldBe([forTheRoom]);
    }

    [Fact]
    public async Task a_member_removed_before_the_part_gets_nothing()
    {
        var fam = await f.FamilyAsync();
        var turn = await f.StartTurnWithTwoOpenCallsAsync(fam.GThread, fam.Jeff, fam.Jeff, fam.Amanda);
        await using var owner = await HubClient.ConnectAsync(f, fam.Jeff);
        await using var member = await HubClient.ConnectAsync(f, fam.Amanda);
        await owner.JoinAsync(fam.GThread);
        await member.JoinAsync(fam.GThread);

        // Out of the room by a write that publishes nothing, so the member's connection is still in the thread's group, and the
        // part's scope is the whole org's, which visibility alone would show the member: only the send-time room check stops it.
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var room = (await session.LoadAsync<Room>(fam.G))!;
            room.People = [fam.Jeff];
            session.Store(room);
            await session.SaveChangesAsync();
        }
        var orgScope = Scope.Org(new OrgId(await f.OrgOfAsync(fam.Jeff))).ToString();
        var id = ArtifactIds.New();

        await f.ReplyWithFilesAsync(fam.GThread, turn, "c1", orgScope, id);
        await SentinelAsync(fam.GThread, owner, member);

        PartIds(owner).ShouldBe([id]); // control: the owner, still in the room, gets it
        PartIds(member).ShouldBeEmpty();
    }

    private async Task<int> FetchStatusAsync(Guid person, Guid thread, string id) => (await f.FetchAsync(person, thread, id)).Status();

    [Fact]
    public async Task a_removed_member_cannot_fetch_a_rooms_file()
    {
        var fam = await f.FamilyAsync();
        var id = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}");
        (await FetchStatusAsync(fam.Amanda, fam.GThread, id)).ShouldBe(200); // control: a moment before, it is served

        await f.SetRoomPeopleAsync(fam.Jeff, fam.G, fam.Jeff);

        (await FetchStatusAsync(fam.Amanda, fam.GThread, id)).ShouldBe(404);
        (await f.ListFilesAsync(fam.Amanda, fam.GThread)).ShouldBeNull();
        (await FetchStatusAsync(fam.Jeff, fam.GThread, id)).ShouldBe(200); // the one still in the room still gets it
    }

    [Fact]
    public async Task an_artifact_id_from_another_thread_fetches_nothing()
    {
        var fam = await f.FamilyAsync();
        var other = await f.StartThreadAsync(fam.Jeff, fam.G, "Other");
        // Org-wide, so visibility alone would show it anywhere in the org: only the thread match refuses it.
        var orgScope = Scope.Org(new OrgId(await f.OrgOfAsync(fam.Jeff))).ToString();
        var id = await f.SeedFileAsync(other, orgScope);
        // Bytes under the same id in this thread too, as a second share of a taken id leaves them (its part projects nothing),
        // so the byte store's per-thread folder can't be what refuses it: only the record's thread match does.
        await f.Host.Services.GetRequiredService<IArtifactFileStore>()
            .WriteAsync(fam.GThread, id, new MemoryStream("other bytes"u8.ToArray()), 1_000, CancellationToken.None);

        (await FetchStatusAsync(fam.Amanda, other, id)).ShouldBe(200); // control: its own thread serves it
        (await FetchStatusAsync(fam.Amanda, fam.GThread, id)).ShouldBe(404);
    }

    [Fact]
    public async Task a_file_from_a_private_workspace_never_appears_in_a_group_room()
    {
        var fam = await f.FamilyAsync();
        await using var owner = await HubClient.ConnectAsync(f, fam.Jeff);
        await using var member = await HubClient.ConnectAsync(f, fam.Amanda);
        await owner.JoinAsync(fam.GThread);
        await member.JoinAsync(fam.GThread);
        var turn = await f.StartTurnWithTwoOpenCallsAsync(fam.PJThread, fam.Jeff, fam.Jeff);
        var id = ArtifactIds.New();
        await f.Host.Services.GetRequiredService<IArtifactFileStore>()
            .WriteAsync(fam.PJThread, id, new MemoryStream("their own notes"u8.ToArray()), 1_000, CancellationToken.None);

        // Shared in the owner's private chat, from the owner's own workspace.
        await f.ReplyWithFilesAsync(fam.PJThread, turn, "c1", $"person:{fam.Jeff}", id);
        await SentinelAsync(fam.GThread, owner, member);

        (await FetchStatusAsync(fam.Jeff, fam.PJThread, id)).ShouldBe(200); // control: the private chat serves it
        (await FetchStatusAsync(fam.Jeff, fam.GThread, id)).ShouldBe(404);
        (await FetchStatusAsync(fam.Amanda, fam.GThread, id)).ShouldBe(404);
        (await f.ListFilesAsync(fam.Jeff, fam.GThread))!.ShouldBeEmpty();
        (await f.ListFilesAsync(fam.Amanda, fam.GThread))!.ShouldBeEmpty();
        PartIds(owner).ShouldBeEmpty();
        PartIds(member).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_tag_rule_added_later_hides_a_rooms_file()
    {
        var fam = await f.FamilyAsync();
        var id = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", tags: ["work"]);
        (await FetchStatusAsync(fam.Amanda, fam.GThread, id)).ShouldBe(200); // control: before the rule

        await f.WorkTagRuleAsync(fam.Jeff); // work: visible only to the owner

        (await FetchStatusAsync(fam.Amanda, fam.GThread, id)).ShouldBe(404);
        (await f.ListFilesAsync(fam.Amanda, fam.GThread))!.ShouldBeEmpty();
        (await FetchStatusAsync(fam.Jeff, fam.GThread, id)).ShouldBe(200);
    }

    [Fact]
    public async Task a_person_added_later_may_fetch_when_the_rule_passes_now()
    {
        var fam = await f.FamilyAsync();
        var id = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}");
        var later = (await f.AddPersonAsync(fam.Jeff, "Later")).PersonId;
        (await FetchStatusAsync(later, fam.GThread, id)).ShouldBe(404); // not in the room yet

        await f.SetRoomPeopleAsync(fam.Jeff, fam.G, fam.Jeff, fam.Amanda, later);

        (await FetchStatusAsync(later, fam.GThread, id)).ShouldBe(200);
        (await f.ListFilesAsync(later, fam.GThread))!.Select(i => i.PartIdOf()).ShouldBe([id]);
    }

    [Fact]
    public async Task a_guest_added_later_sees_no_file_from_a_workspace_written_without_a_guest()
    {
        var fam = await f.FamilyAsync();
        var (owner, member, guest) = (fam.Jeff, fam.Amanda, fam.Gus);
        // The turn spoke to the room as it was, with no guest in it; the guest is added while it runs.
        var turn = await f.StartTurnWithTwoOpenCallsAsync(fam.GThread, owner, owner, member);
        await f.SetRoomPeopleAsync(owner, fam.G, owner, member, guest);
        await using var memberHub = await HubClient.ConnectAsync(f, member);
        await using var guestHub = await HubClient.ConnectAsync(f, guest);
        await memberHub.JoinAsync(fam.GThread);
        await guestHub.JoinAsync(fam.GThread);
        var files = f.Host.Services.GetRequiredService<IArtifactFileStore>();
        var earlier = ArtifactIds.New();
        await files.WriteAsync(fam.GThread, earlier, new MemoryStream("hello, room\n"u8.ToArray()), 1_000, CancellationToken.None);

        // Room-scoped, as share_file gives a shared room's file: the scope alone lets in everyone in the room, guests included.
        // Only the part's mark that its workspace was written without a guest keeps it from the guest.
        await f.ReplyWithPartsAsync(fam.GThread, turn, "c1", $"room:{fam.G}", ArtifactTestData.FilePartOutput(earlier) with { WrittenWithoutGuest = true });
        await SentinelAsync(fam.GThread, memberHub, guestHub);

        PartIds(memberHub).ShouldBe([earlier]); // control: the member gets it live, fetches it and sees it listed
        (await FetchStatusAsync(member, fam.GThread, earlier)).ShouldBe(200);
        (await f.ListFilesAsync(member, fam.GThread))!.Select(i => i.PartIdOf()).ShouldBe([earlier]);
        PartIds(guestHub).ShouldBeEmpty();
        (await FetchStatusAsync(guest, fam.GThread, earlier)).ShouldBe(404);
        (await f.ListFilesAsync(guest, fam.GThread))!.ShouldBeEmpty();

        // Control: with the org's option on, the guest gets it, at once: the fetch and the listing, and a live part sent after.
        await f.SetGuestsSeeEarlierFilesAsync(owner, true);
        (await FetchStatusAsync(guest, fam.GThread, earlier)).ShouldBe(200);
        (await f.ListFilesAsync(guest, fam.GThread))!.Select(i => i.PartIdOf()).ShouldBe([earlier]);
        var next = ArtifactIds.New();
        await f.ReplyWithPartsAsync(fam.GThread, turn, "c2", $"room:{fam.G}", ArtifactTestData.FilePartOutput(next) with { WrittenWithoutGuest = true });
        await SentinelAsync(fam.GThread, memberHub, guestHub);
        PartIds(guestHub).ShouldBe([next]);
    }

    [Fact]
    public async Task turning_the_option_off_again_hides_the_file_from_the_guest()
    {
        var fam = await f.FamilyAsync();
        var (owner, member, guest) = (fam.Jeff, fam.Amanda, fam.Gus);
        await f.SetRoomPeopleAsync(owner, fam.G, owner, member, guest);
        var marked = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", writtenWithoutGuest: true);
        var unmarked = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}");
        await f.SetGuestsSeeEarlierFilesAsync(owner, true);
        (await FetchStatusAsync(guest, fam.GThread, marked)).ShouldBe(200); // control: on, the guest gets it

        await f.SetGuestsSeeEarlierFilesAsync(owner, false);

        (await FetchStatusAsync(guest, fam.GThread, marked)).ShouldBe(404);
        (await f.ListFilesAsync(guest, fam.GThread))!.Select(i => i.PartIdOf()).ShouldBe([unmarked]);
        (await FetchStatusAsync(guest, fam.GThread, unmarked)).ShouldBe(200); // a file from a workspace a guest was in is theirs
        (await FetchStatusAsync(member, fam.GThread, marked)).ShouldBe(200); // the mark keeps out guests only
    }

    [Fact]
    public async Task every_refusal_is_the_same_404()
    {
        var fam = await f.FamilyAsync();
        var roomFile = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}");
        var hidden = await f.SeedFileAsync(fam.GThread, $"person:{fam.Jeff}");
        var elsewhere = await f.SeedFileAsync(fam.PJThread, $"person:{fam.Jeff}");
        (await FetchStatusAsync(fam.Amanda, fam.GThread, roomFile)).ShouldBe(200); // control

        var refusals = new (string Why, Alba.IScenarioResult Result)[]
        {
            ("not a member", await f.FetchAsync(fam.Gus, fam.GThread, roomFile)),
            ("wrong thread", await f.FetchAsync(fam.Jeff, fam.GThread, elsewhere)),
            ("missing id", await f.FetchAsync(fam.Amanda, fam.GThread, ArtifactIds.New())),
            ("hidden", await f.FetchAsync(fam.Amanda, fam.GThread, hidden)),
            ("malformed id", await f.FetchAsync(fam.Amanda, fam.GThread, "NOT-AN-ID")),
            ("no such thread", await f.FetchAsync(fam.Amanda, Guid.NewGuid(), roomFile)),
            ("malformed thread id", await f.FetchUrlAsync(fam.Amanda, $"/api/threads/not-a-guid/artifacts/{roomFile}")),
        };

        var shapes = new List<string>();
        foreach (var (why, r) in refusals)
        {
            r.Status().ShouldBe(404, why);
            var headers = r.Context.Response.Headers.Where(h => h.Key != "Date")
                .OrderBy(h => h.Key, StringComparer.Ordinal).Select(h => $"{h.Key}: {h.Value}");
            shapes.Add($"{r.Status()}|{string.Join(";", headers)}|{await r.ReadAsTextAsync()}");
        }
        shapes.Distinct().Count().ShouldBe(1, string.Join("\n", refusals.Select((x, i) => $"{x.Why}: {shapes[i]}")));
        shapes[0].ShouldBe("404||"); // nothing at all: no body, no header that says why
    }

    [Fact]
    public async Task the_listing_shows_only_what_the_viewer_may_see()
    {
        var fam = await f.FamilyAsync();
        await using var member = await HubClient.ConnectAsync(f, fam.Amanda);
        await member.JoinAsync(fam.GThread);
        await f.WorkTagRuleAsync(fam.Jeff);
        var turn = await f.StartTurnWithTwoOpenCallsAsync(fam.GThread, fam.Jeff, fam.Jeff, fam.Amanda);
        var forTheRoom = ArtifactIds.New();
        await f.ReplyWithFilesAsync(fam.GThread, turn, "c1", $"room:{fam.G}", forTheRoom);
        var ownersOwn = await f.SeedFileAsync(fam.GThread, $"person:{fam.Jeff}");
        var work = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", tags: ["work"]);
        await SentinelAsync(fam.GThread, member);

        (await f.ListFilesAsync(fam.Jeff, fam.GThread))!.Select(i => i.PartIdOf()).ShouldBe([forTheRoom, ownersOwn, work]);
        var memberList = (await f.ListFilesAsync(fam.Amanda, fam.GThread))!;
        memberList.Select(i => i.PartIdOf()).ShouldBe([forTheRoom]);
        (await f.ListFilesAsync(fam.Gus, fam.GThread)).ShouldBeNull(); // not in the room: 404

        // The listed item is what the hub sent for the same part.
        var live = member.Received.Single(r => r.Name == "turnPart").Payload;
        FileFetchTestData.Normalized(memberList[0]).ShouldBe(FileFetchTestData.Normalized(live));
    }
}
