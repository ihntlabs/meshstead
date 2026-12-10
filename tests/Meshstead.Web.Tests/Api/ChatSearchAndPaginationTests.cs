using Marten;
using Meshstead.Rooms;
using Meshstead.Web.Chat;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class ChatSearchAndPaginationTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task SeedPostAsync(
        Guid threadId,
        AuthorKind authorKind,
        string authorId,
        string text,
        DateTimeOffset? at = null,
        bool offRecord = false)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        var thread = (await session.LoadAsync<ConversationThread>(threadId))!;
        session.Events.Append(threadId, new MessagePosted(
            Guid.NewGuid(),
            threadId,
            thread.RoomId,
            thread.OrgId,
            authorKind,
            authorId,
            text,
            $"room:{thread.RoomId}",
            at ?? DateTimeOffset.UtcNow,
            TurnId: null,
            OffRecord: offRecord));
        await session.SaveChangesAsync();
    }

    private async Task<ChatSearchResponse> SearchAsync(
        Guid person,
        string q,
        Guid? roomId = null,
        Guid? threadId = null,
        int? limit = null)
    {
        var query = new List<string> { $"q={Uri.EscapeDataString(q)}" };
        if (roomId is { } rId) query.Add($"roomId={rId}");
        if (threadId is { } tId) query.Add($"threadId={tId}");
        if (limit is { } l) query.Add($"limit={l}");

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Get.Url($"/api/chat/search?{string.Join("&", query)}");
            s.StatusCodeShouldBe(200);
        });
        return (await res.ReadAsJsonAsync<ChatSearchResponse>())!;
    }

    private async Task<List<MessageView>> ReadMessagesAsync(Guid person, Guid threadId, int last = 100, long? beforeVersion = null)
    {
        var url = $"/api/threads/{threadId}/messages?last={last}";
        if (beforeVersion is { } bv) url += $"&beforeVersion={bv}";

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Get.Url(url);
            s.StatusCodeShouldBe(200);
        });
        return (await res.ReadAsJsonAsync<List<MessageView>>())!;
    }

    private async Task<List<RoomView>> ListRoomsAsync(Guid person)
    {
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Get.Url("/api/rooms");
            s.StatusCodeShouldBe(200);
        });
        return (await res.ReadAsJsonAsync<List<RoomView>>())!;
    }

    private async Task<List<ThreadView>> ListThreadsAsync(Guid person, Guid roomId)
    {
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Get.Url($"/api/rooms/{roomId}/threads");
            s.StatusCodeShouldBe(200);
        });
        return (await res.ReadAsJsonAsync<List<ThreadView>>())!;
    }

    [Fact]
    public async Task search_finds_messages_and_threads_across_rooms_with_friendly_names_isolation_and_filters()
    {
        var fam = await f.FamilyAsync();
        var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        // Create Direct room between Jeff and Amanda and a thread in it.
        var dmRef = (await (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/people/{fam.Amanda}/direct-room");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<RoomRef>())!;
        var dmThread = await f.StartThreadAsync(fam.Jeff, dmRef.RoomId, "Direct nebula sync");

        // Extra shared thread whose title matches, plus one hidden thread.
        var matchingSharedThread = await f.StartThreadAsync(fam.Jeff, fam.G, "Nebula rollout plan");
        var hiddenThread = await f.StartThreadAsync(fam.Jeff, fam.G, "Hidden nebula notes");

        // Seed matching messages across Shared, Private, and Direct rooms.
        await SeedPostAsync(fam.GThread, AuthorKind.Person, fam.Amanda.ToString(), "Shared room nebula status update", t0);
        await SeedPostAsync(fam.PJThread, AuthorKind.Agent, "jules", "Private room nebula checklist\nwith second line", t0.AddMinutes(1));
        await SeedPostAsync(dmThread, AuthorKind.Person, fam.Jeff.ToString(), "Direct room nebula ping", t0.AddMinutes(2));

        // Seed an off-record message (must be excluded) and a message in the hidden thread (must be excluded for Jeff).
        await SeedPostAsync(fam.GThread, AuthorKind.Person, fam.Jeff.ToString(), "Off-record nebula secret", t0.AddMinutes(3), offRecord: true);
        await SeedPostAsync(hiddenThread, AuthorKind.Person, fam.Amanda.ToString(), "Hidden thread nebula message", t0.AddMinutes(4));

        // Hide hiddenThread for Jeff.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Url($"/api/threads/{hiddenThread}/hidden");
            s.StatusCodeShouldBe(204);
        });

        // Short / whitespace query returns empty.
        var shortRes = await SearchAsync(fam.Jeff, " n ");
        shortRes.Threads.ShouldBeEmpty();
        shortRes.Messages.ShouldBeEmpty();

        // Jeff sees matches across Shared, Private (friendly "Jules"), and Direct (friendly "Amanda"), excluding off-record and hidden.
        var jeffRes = await SearchAsync(fam.Jeff, "nebula");
        jeffRes.Threads.Select(t => t.ThreadId).ShouldContain(matchingSharedThread);
        jeffRes.Threads.Select(t => t.ThreadId).ShouldContain(dmThread);
        jeffRes.Threads.Select(t => t.ThreadId).ShouldNotContain(hiddenThread);
        jeffRes.Threads.Single(t => t.ThreadId == dmThread).RoomName.ShouldBe("Amanda");

        jeffRes.Messages.Count.ShouldBe(3);
        jeffRes.Messages.Select(m => m.Snippet).ShouldNotContain(s => s.Contains("Off-record"));
        jeffRes.Messages.Select(m => m.ThreadId).ShouldNotContain(hiddenThread);

        var privHit = jeffRes.Messages.Single(m => m.RoomId == fam.PJ);
        privHit.RoomKind.ShouldBe(RoomKind.Private);
        privHit.RoomName.ShouldBe("Jules");
        privHit.AuthorName.ShouldBe("Jules");
        privHit.Snippet.ShouldNotContain('\n');

        var dmHit = jeffRes.Messages.Single(m => m.RoomId == dmRef.RoomId);
        dmHit.RoomKind.ShouldBe(RoomKind.Direct);
        dmHit.RoomName.ShouldBe("Amanda");
        dmHit.AuthorName.ShouldBe("Jeff");

        // roomId filter narrows both threads and messages to that room.
        var filtered = await SearchAsync(fam.Jeff, "nebula", roomId: fam.G);
        filtered.Threads.ShouldAllBe(t => t.RoomId == fam.G);
        filtered.Messages.ShouldAllBe(m => m.RoomId == fam.G);
        filtered.Messages.ShouldHaveSingleItem();

        // Amanda sees Direct room named "Jeff", sees hiddenThread (she didn't hide it), and does NOT see Jeff's private room.
        var amandaRes = await SearchAsync(fam.Amanda, "nebula");
        amandaRes.Messages.ShouldNotContain(m => m.RoomId == fam.PJ);
        amandaRes.Messages.Single(m => m.RoomId == dmRef.RoomId).RoomName.ShouldBe("Jeff");
        amandaRes.Threads.Select(t => t.ThreadId).ShouldContain(hiddenThread);

        // Outsider Gus (in no rooms) gets 0 hits.
        var gusRes = await SearchAsync(fam.Gus, "nebula");
        gusRes.Threads.ShouldBeEmpty();
        gusRes.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task read_messages_before_version_paginates_without_gaps_or_duplicates()
    {
        var fam = await f.FamilyAsync();
        var t0 = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        const int total = 125;
        for (var i = 0; i < total; i++)
            await SeedPostAsync(fam.GThread, AuthorKind.Person, fam.Jeff.ToString(), $"msg-{i:D3}", t0.AddSeconds(i));

        // Page 1 with probe (last=101) returns 101 newest (msg-024 .. msg-124).
        var page1 = await ReadMessagesAsync(fam.Jeff, fam.GThread, last: 101);
        page1.Count.ShouldBe(101);
        page1.ShouldAllBe(m => m.Version.HasValue && m.Version.Value > 0);
        page1[0].Text.ShouldBe("msg-024");
        page1[^1].Text.ShouldBe("msg-124");

        // Trim probe: displayed newest 100 are page1[1..], whose oldest is page1[1] (msg-025).
        var displayedPage1 = page1.Skip(1).ToList();
        var oldestDisplayedVersion = displayedPage1[0].Version!.Value;

        // Page 2 returns remaining 25 oldest (msg-000 .. msg-024).
        var page2 = await ReadMessagesAsync(fam.Jeff, fam.GThread, last: 101, beforeVersion: oldestDisplayedVersion);
        page2.Count.ShouldBe(25);
        page2[0].Text.ShouldBe("msg-000");
        page2[^1].Text.ShouldBe("msg-024");

        var combined = page2.Concat(displayedPage1).ToList();
        combined.Count.ShouldBe(total);
        combined.Select(m => m.MessageId).Distinct().Count().ShouldBe(total);
        combined.Select(m => m.Text).ShouldBe(Enumerable.Range(0, total).Select(i => $"msg-{i:D3}"));

        // beforeVersion=0 returns empty.
        var empty = await ReadMessagesAsync(fam.Jeff, fam.GThread, last: 100, beforeVersion: 0);
        empty.ShouldBeEmpty();
    }

    [Fact]
    public async Task rooms_and_threads_sort_by_recent_activity_descending()
    {
        var fam = await f.FamilyAsync();
        var t0 = new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

        // Create a second shared room "Alpha" (alphabetically before "Family") and a second thread in "Family".
        var alphaRoom = await f.CreateSharedRoomAsync(fam.Jeff, "Alpha", [fam.Jeff, fam.Amanda], ["jules"]);
        var alphaThread = await f.StartThreadAsync(fam.Jeff, alphaRoom, "Alpha thread");
        var secondFamilyThread = await f.StartThreadAsync(fam.Jeff, fam.G, "Second family thread");

        // Post in Alpha at t0, then in Family's original thread (fam.GThread) at t0 + 10m.
        await SeedPostAsync(alphaThread, AuthorKind.Person, fam.Jeff.ToString(), "alpha activity", t0);
        await SeedPostAsync(secondFamilyThread, AuthorKind.Person, fam.Jeff.ToString(), "second thread older", t0.AddMinutes(5));
        await SeedPostAsync(fam.GThread, AuthorKind.Person, fam.Jeff.ToString(), "family newer activity", t0.AddMinutes(10));

        // Family room has newer activity than Alpha, so Family comes before Alpha despite alphabetical order.
        var rooms = await ListRoomsAsync(fam.Jeff);
        var familyIdx = rooms.FindIndex(r => r.Id == fam.G);
        var alphaIdx = rooms.FindIndex(r => r.Id == alphaRoom);
        familyIdx.ShouldBeGreaterThanOrEqualTo(0);
        alphaIdx.ShouldBeGreaterThan(familyIdx);
        rooms[familyIdx].LastActivityAt.ShouldNotBeNull();
        rooms[alphaIdx].LastActivityAt.ShouldNotBeNull();
        rooms[familyIdx].LastActivityAt!.Value.ShouldBeGreaterThan(rooms[alphaIdx].LastActivityAt!.Value);

        // In Family, fam.GThread (older StartedAt, newer LastMessageAt) comes before secondFamilyThread.
        var threads = await ListThreadsAsync(fam.Jeff, fam.G);
        threads[0].Id.ShouldBe(fam.GThread);
        threads[1].Id.ShouldBe(secondFamilyThread);

        // Now post a newer message in Alpha -> Alpha moves ahead of Family.
        await SeedPostAsync(alphaThread, AuthorKind.Person, fam.Jeff.ToString(), "alpha newest", t0.AddMinutes(20));
        var roomsAfter = await ListRoomsAsync(fam.Jeff);
        roomsAfter.FindIndex(r => r.Id == alphaRoom).ShouldBeLessThan(roomsAfter.FindIndex(r => r.Id == fam.G));

        // And post a newer message in secondFamilyThread -> it moves ahead of fam.GThread.
        await SeedPostAsync(secondFamilyThread, AuthorKind.Person, fam.Jeff.ToString(), "second thread newest", t0.AddMinutes(25));
        var threadsAfter = await ListThreadsAsync(fam.Jeff, fam.G);
        threadsAfter[0].Id.ShouldBe(secondFamilyThread);
        threadsAfter[1].Id.ShouldBe(fam.GThread);
    }
}
