using System.Net;
using System.Text.Json;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class ChatOrganizationTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record World(
        Guid OrgId,
        Guid Admin,
        Guid Alice,
        Guid Bob,
        Guid Outsider,
        Guid OtherOrgAdmin,
        Guid Shared,
        Guid Direct,
        Guid Private,
        Guid SideThread,
        Guid MainThread);

    private async Task<World> SeedAsync()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var orgId = await f.OrgOfAsync(admin);
        var alice = (await f.AddPersonAsync(admin, "Alice")).PersonId;
        var bob = (await f.AddPersonAsync(admin, "Bob")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;
        var otherOrgId = Guid.NewGuid();
        var otherOrgAdmin = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new Organization { Id = otherOrgId, Name = "Other Org" });
            s.Store(new Person { Id = otherOrgAdmin, OrgId = otherOrgId, DisplayName = "Other Org Admin", Role = OrgRole.Admin });
            await s.SaveChangesAsync();
        }
        await f.CreateAgentAsync(admin);

        var shared = await f.CreateSharedRoomAsync(alice, "Team Room", [bob], ["jules"]);
        var priv = await f.PrivateRoomAsync(alice);
        var dmResult = await f.Host.Scenario(s =>
        {
            s.AsPerson(alice);
            s.Post.Url($"/api/people/{bob}/direct-room");
            s.StatusCodeShouldBe(200);
        });
        var direct = (await dmResult.ReadAsJsonAsync<RoomCreated>())!.RoomId;
        var sideThread = await f.StartThreadAsync(alice, shared, "Side workstream");

        var mainResult = await f.Host.Scenario(s =>
        {
            s.AsPerson(alice);
            s.Post.Url($"/api/rooms/{shared}/main-thread");
            s.StatusCodeShouldBe(200);
        });
        var mainThread = (await mainResult.ReadAsJsonAsync<MainThreadOpened>())!.ThreadId;

        return new World(orgId, admin, alice, bob, outsider, otherOrgAdmin, shared, direct, priv, sideThread, mainThread);
    }

    private async Task<ChatFolderCreated> CreateFolderAsync(Guid personId, string name)
    {
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(personId);
            s.Post.Json(new { name }).ToUrl("/api/me/chat-folders");
            s.StatusCodeShouldBe(201);
        });
        return (await res.ReadAsJsonAsync<ChatFolderCreated>())!;
    }

    private async Task<IReadOnlyList<RoomView>> GetRoomsAsync(Guid personId)
    {
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(personId);
            s.Get.Url("/api/rooms");
            s.StatusCodeShouldBe(200);
        });
        return (await res.ReadAsJsonAsync<List<RoomView>>())!;
    }

    private async Task<IReadOnlyList<ThreadView>> GetThreadsAsync(Guid personId, Guid roomId)
    {
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(personId);
            s.Get.Url($"/api/rooms/{roomId}/threads");
            s.StatusCodeShouldBe(200);
        });
        return (await res.ReadAsJsonAsync<List<ThreadView>>())!;
    }

    private async Task<MeResponse> GetMeAsync(Guid personId)
    {
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(personId);
            s.Get.Url("/api/me");
            s.StatusCodeShouldBe(200);
        });
        return (await res.ReadAsJsonAsync<MeResponse>())!;
    }

    private async Task<IReadOnlyList<ChatFolderView>> GetFoldersAsync(Guid personId)
    {
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(personId);
            s.Get.Url("/api/me/chat-folders");
            s.StatusCodeShouldBe(200);
        });
        return (await res.ReadAsJsonAsync<List<ChatFolderView>>())!;
    }

    [Fact]
    public async Task empty_reads_return_empty_collections_and_delete_when_missing_inserts_nothing()
    {
        var w = await SeedAsync();

        (await GetFoldersAsync(w.Alice)).ShouldBeEmpty();
        (await GetMeAsync(w.Alice)).ChatFolders.ShouldBeEmpty();

        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Delete.Url($"/api/rooms/{w.Shared}/pin"); s.StatusCodeShouldBe(204); });
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Delete.Url($"/api/rooms/{w.Shared}/folder"); s.StatusCodeShouldBe(204); });
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Delete.Url($"/api/threads/{w.SideThread}/pin"); s.StatusCodeShouldBe(204); });

        await using var q = f.Query();
        (await q.LoadAsync<PersonChatOrganization>(w.Alice)).ShouldBeNull();
    }

    [Fact]
    public async Task pins_and_folders_are_isolated_per_person_and_orthogonal()
    {
        var w = await SeedAsync();

        var folder = await CreateFolderAsync(w.Alice, "  Work  ");
        folder.Name.ShouldBe("Work");

        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Url($"/api/rooms/{w.Shared}/pin"); s.StatusCodeShouldBe(204); });
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Json(new { folderId = folder.Id }).ToUrl($"/api/rooms/{w.Shared}/folder"); s.StatusCodeShouldBe(204); });
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Url($"/api/rooms/{w.Direct}/pin"); s.StatusCodeShouldBe(204); });
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Json(new { folderId = folder.Id }).ToUrl($"/api/rooms/{w.Private}/folder"); s.StatusCodeShouldBe(204); });
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Url($"/api/threads/{w.SideThread}/pin"); s.StatusCodeShouldBe(204); });

        // Alice sees her folder, pinned rooms, folder assignments, and pinned thread.
        (await GetMeAsync(w.Alice)).ChatFolders!.Select(f => f.Name).ShouldBe(["Work"]);
        (await GetFoldersAsync(w.Alice)).Select(f => f.Name).ShouldBe(["Work"]);

        var aliceRooms = (await GetRoomsAsync(w.Alice)).ToDictionary(r => r.Id);
        aliceRooms[w.Shared].PinnedAt.ShouldNotBeNull();
        aliceRooms[w.Shared].FolderId.ShouldBe(folder.Id);
        aliceRooms[w.Shared].FolderName.ShouldBe("Work");
        aliceRooms[w.Direct].PinnedAt.ShouldNotBeNull();
        aliceRooms[w.Direct].FolderId.ShouldBeNull();
        aliceRooms[w.Private].PinnedAt.ShouldBeNull();
        aliceRooms[w.Private].FolderId.ShouldBe(folder.Id);

        var aliceThreads = (await GetThreadsAsync(w.Alice, w.Shared)).ToDictionary(t => t.Id);
        aliceThreads[w.SideThread].PinnedAt.ShouldNotBeNull();
        aliceThreads[w.MainThread].IsMain.ShouldBeTrue();
        aliceThreads[w.MainThread].PinnedAt.ShouldBeNull();

        // Bob sees none of Alice's organization.
        (await GetMeAsync(w.Bob)).ChatFolders.ShouldBeEmpty();
        (await GetFoldersAsync(w.Bob)).ShouldBeEmpty();
        var bobRooms = (await GetRoomsAsync(w.Bob)).ToDictionary(r => r.Id);
        bobRooms[w.Shared].PinnedAt.ShouldBeNull();
        bobRooms[w.Shared].FolderId.ShouldBeNull();
        bobRooms[w.Shared].FolderName.ShouldBeNull();
        bobRooms[w.Direct].PinnedAt.ShouldBeNull();
        var bobThreads = (await GetThreadsAsync(w.Bob, w.Shared)).ToDictionary(t => t.Id);
        bobThreads[w.SideThread].PinnedAt.ShouldBeNull();

        // Removing from folder does not unpin, and unpinning does not remove from folder.
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Delete.Url($"/api/rooms/{w.Shared}/pin"); s.StatusCodeShouldBe(204); });
        aliceRooms = (await GetRoomsAsync(w.Alice)).ToDictionary(r => r.Id);
        aliceRooms[w.Shared].PinnedAt.ShouldBeNull();
        aliceRooms[w.Shared].FolderId.ShouldBe(folder.Id);

        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Url($"/api/rooms/{w.Shared}/pin"); s.StatusCodeShouldBe(204); });
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Delete.Url($"/api/rooms/{w.Shared}/folder"); s.StatusCodeShouldBe(204); });
        aliceRooms = (await GetRoomsAsync(w.Alice)).ToDictionary(r => r.Id);
        aliceRooms[w.Shared].PinnedAt.ShouldNotBeNull();
        aliceRooms[w.Shared].FolderId.ShouldBeNull();
    }

    [Fact]
    public async Task wall_one_404s_hold_for_outsiders_non_participant_admins_cross_org_deleted_and_closed()
    {
        var w = await SeedAsync();
        var aliceFolder = await CreateFolderAsync(w.Alice, "Alice");

        // Deleted room & closed thread (created before archiving w.Shared).
        var deletedRoom = await f.CreateSharedRoomAsync(w.Alice, "Deleting", [w.Bob], ["jules"]);
        var closedThread = await f.StartThreadAsync(w.Alice, w.Shared, "Closing");

        // Archive the shared room to prove outsiders still get 404 (not 409).
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var r = (await s.LoadAsync<Room>(w.Shared))!;
            r.ArchivedAt = DateTimeOffset.UtcNow;
            s.Store(r);

            var dr = (await s.LoadAsync<Room>(deletedRoom))!;
            dr.DeletingAt = DateTimeOffset.UtcNow;
            s.Store(dr);

            var ct = (await s.LoadAsync<ConversationThread>(closedThread))!;
            ct.ClosedAt = DateTimeOffset.UtcNow;
            s.Store(ct);
            await s.SaveChangesAsync();
        }

        Guid[] nonMembers = [w.Outsider, w.Admin, w.OtherOrgAdmin];
        foreach (var caller in nonMembers)
        {
            foreach (var roomId in new[] { w.Shared, w.Direct, w.Private })
            {
                await AssertNotFoundAsync(caller, s => s.Put.Url($"/api/rooms/{roomId}/pin"));
                await AssertNotFoundAsync(caller, s => s.Delete.Url($"/api/rooms/{roomId}/pin"));
                await AssertNotFoundAsync(caller, s => s.Put.Json(new { }).ToUrl($"/api/rooms/{roomId}/folder"));
                await AssertNotFoundAsync(caller, s => s.Delete.Url($"/api/rooms/{roomId}/folder"));
            }

            await AssertNotFoundAsync(caller, s => s.Put.Url($"/api/threads/{w.SideThread}/pin"));
            await AssertNotFoundAsync(caller, s => s.Delete.Url($"/api/threads/{w.SideThread}/pin"));
            await AssertNotFoundAsync(caller, s => s.Put.Json(new { name = "" }).ToUrl($"/api/me/chat-folders/{aliceFolder.Id}"));
            await AssertNotFoundAsync(caller, s => s.Delete.Url($"/api/me/chat-folders/{aliceFolder.Id}"));
        }

        // Even Alice gets 404 for deleted rooms and closed threads.
        await AssertNotFoundAsync(w.Alice, s => s.Put.Url($"/api/rooms/{deletedRoom}/pin"));
        await AssertNotFoundAsync(w.Alice, s => s.Put.Json(new { folderId = aliceFolder.Id }).ToUrl($"/api/rooms/{deletedRoom}/folder"));
        await AssertNotFoundAsync(w.Alice, s => s.Put.Url($"/api/threads/{closedThread}/pin"));

        // Non-member callers never created a PersonChatOrganization row.
        await using var q = f.Query();
        foreach (var caller in nonMembers)
            (await q.LoadAsync<PersonChatOrganization>(caller)).ShouldBeNull();
    }

    private async Task AssertNotFoundAsync(Guid caller, Action<Alba.Scenario> configure)
    {
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(caller);
            configure(s);
            s.IgnoreStatusCode();
        });
        res.Context.Response.StatusCode.ShouldBe(404);
        (await res.ReadAsTextAsync()).ShouldBe(ProblemBodies.NotFound);
    }

    [Fact]
    public async Task folder_crud_validation_caps_case_only_rename_and_delete_unassigns_rooms()
    {
        var w = await SeedAsync();

        // Validation errors -> 400.
        foreach (var badName in new string?[] { null, "", "   ", new string('a', 41), "bad\nname" })
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(w.Alice);
                s.Post.Json(new { name = badName }).ToUrl("/api/me/chat-folders");
                s.StatusCodeShouldBe(400);
            });
        }

        var work = await CreateFolderAsync(w.Alice, "work");
        var bobFolder = await CreateFolderAsync(w.Bob, "Bob Only");

        // Case-insensitive duplicate -> 409.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Alice);
            s.Post.Json(new { name = "WORK" }).ToUrl("/api/me/chat-folders");
            s.StatusCodeShouldBe(409);
        });

        // Assigning missing or other person's folder -> 404; missing/empty folderId -> 400.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Alice);
            s.Put.Json(new { }).ToUrl($"/api/rooms/{w.Shared}/folder");
            s.StatusCodeShouldBe(400);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Alice);
            s.Put.Json(new { folderId = Guid.Empty }).ToUrl($"/api/rooms/{w.Shared}/folder");
            s.StatusCodeShouldBe(400);
        });
        await AssertNotFoundAsync(w.Alice, s => s.Put.Json(new { folderId = bobFolder.Id }).ToUrl($"/api/rooms/{w.Shared}/folder"));
        await AssertNotFoundAsync(w.Alice, s => s.Put.Json(new { folderId = Guid.NewGuid() }).ToUrl($"/api/rooms/{w.Shared}/folder"));

        // Exact same rename is a no-op (UpdatedAt unchanged); case-only rename persists.
        await using var q1 = f.Query();
        var t0 = (await q1.LoadAsync<PersonChatOrganization>(w.Alice))!.UpdatedAt;

        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Alice);
            s.Put.Json(new { name = "work" }).ToUrl($"/api/me/chat-folders/{work.Id}");
            s.StatusCodeShouldBe(200);
        });
        await using var q2 = f.Query();
        (await q2.LoadAsync<PersonChatOrganization>(w.Alice))!.UpdatedAt.ShouldBe(t0);

        var renamedRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Alice);
            s.Put.Json(new { name = "Work" }).ToUrl($"/api/me/chat-folders/{work.Id}");
            s.StatusCodeShouldBe(200);
        });
        (await renamedRes.ReadAsJsonAsync<ChatFolderView>())!.Name.ShouldBe("Work");
        await using var q3 = f.Query();
        (await q3.LoadAsync<PersonChatOrganization>(w.Alice))!.Folders.Single(f => f.Id == work.Id).Name.ShouldBe("Work");

        // Assign room, then delete folder: room stays intact and caller stays member.
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Json(new { folderId = work.Id }).ToUrl($"/api/rooms/{w.Shared}/folder"); s.StatusCodeShouldBe(204); });
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Delete.Url($"/api/me/chat-folders/{work.Id}"); s.StatusCodeShouldBe(204); });

        var roomsAfter = (await GetRoomsAsync(w.Alice)).ToDictionary(r => r.Id);
        roomsAfter.ShouldContainKey(w.Shared);
        roomsAfter[w.Shared].FolderId.ShouldBeNull();
        roomsAfter[w.Shared].FolderName.ShouldBeNull();

        // Cap at 20 folders -> 21st returns 409.
        for (var i = 1; i <= PersonChatOrganization.MaxFolders; i++)
            await CreateFolderAsync(w.Alice, $"Folder {i:D2}");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Alice);
            s.Post.Json(new { name = "Folder 21" }).ToUrl("/api/me/chat-folders");
            s.StatusCodeShouldBe(409);
        });
    }

    [Fact]
    public async Task main_channel_pin_400_archived_rules_and_idempotent_pin_with_pruning()
    {
        var w = await SeedAsync();

        // Main channel pin -> 400 (both with MainThreadId set and when MainThreadId is null via deterministic id).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Alice);
            s.Put.Url($"/api/threads/{w.MainThread}/pin");
            s.StatusCodeShouldBe(400);
        });

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var r = (await s.LoadAsync<Room>(w.Shared))!;
            r.MainThreadId = null;
            s.Store(r);
            await s.SaveChangesAsync();
        }
        var threadsNoMainId = (await GetThreadsAsync(w.Alice, w.Shared)).ToDictionary(t => t.Id);
        threadsNoMainId[w.MainThread].IsMain.ShouldBeTrue();
        threadsNoMainId[w.MainThread].PinnedAt.ShouldBeNull();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Alice);
            s.Put.Url($"/api/threads/{w.MainThread}/pin");
            s.StatusCodeShouldBe(400);
        });

        // Pin room + side thread + assign folder, then archive room.
        var folder = await CreateFolderAsync(w.Alice, "Archive Test");
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Url($"/api/rooms/{w.Shared}/pin"); s.StatusCodeShouldBe(204); });
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Json(new { folderId = folder.Id }).ToUrl($"/api/rooms/{w.Shared}/folder"); s.StatusCodeShouldBe(204); });
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Url($"/api/threads/{w.SideThread}/pin"); s.StatusCodeShouldBe(204); });

        await using var qPin = f.Query();
        var originalPinnedAt = (await qPin.LoadAsync<PersonChatOrganization>(w.Alice))!.PinnedRooms[w.Shared];
        var originalUpdatedAt = (await qPin.LoadAsync<PersonChatOrganization>(w.Alice))!.UpdatedAt;

        // Inject a stale deleted room ID into Alice's doc, then repeat idempotent PUT /pin on Shared:
        // original PinnedAt MUST be preserved while the stale ID is pruned and persisted.
        var staleRoomId = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var doc = (await s.LoadAsync<PersonChatOrganization>(w.Alice))!;
            doc.PinnedRooms[staleRoomId] = DateTimeOffset.UtcNow;
            s.Store(doc);
            await s.SaveChangesAsync();
        }
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Url($"/api/rooms/{w.Shared}/pin"); s.StatusCodeShouldBe(204); });
        await using (var qAfterPrune = f.Query())
        {
            var doc = (await qAfterPrune.LoadAsync<PersonChatOrganization>(w.Alice))!;
            doc.PinnedRooms.ShouldContainKey(w.Shared);
            doc.PinnedRooms[w.Shared].ShouldBe(originalPinnedAt);
            doc.PinnedRooms.ShouldNotContainKey(staleRoomId);
            doc.UpdatedAt.ShouldBeGreaterThanOrEqualTo(originalUpdatedAt);
        }

        // Archive room: unrelated folder create MUST preserve archived room pin/folder & archived thread pin.
        var secondThread = await f.StartThreadAsync(w.Alice, w.Shared, "Second thread");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var r = (await s.LoadAsync<Room>(w.Shared))!;
            r.ArchivedAt = DateTimeOffset.UtcNow;
            s.Store(r);
            await s.SaveChangesAsync();
        }

        await CreateFolderAsync(w.Alice, "Unrelated");
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Url($"/api/rooms/{w.Direct}/pin"); s.StatusCodeShouldBe(204); });

        await using (var qArchived = f.Query())
        {
            var doc = (await qArchived.LoadAsync<PersonChatOrganization>(w.Alice))!;
            doc.PinnedRooms.ShouldContainKey(w.Shared);
            doc.RoomFolders.ShouldContainKey(w.Shared);
            doc.PinnedThreads.ShouldContainKey(w.SideThread);
        }

        // Archived room rejects new pin / folder assign / thread pin with 409.
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Url($"/api/rooms/{w.Shared}/pin"); s.StatusCodeShouldBe(409); });
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Json(new { folderId = folder.Id }).ToUrl($"/api/rooms/{w.Shared}/folder"); s.StatusCodeShouldBe(409); });
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Url($"/api/threads/{secondThread}/pin"); s.StatusCodeShouldBe(409); });

        // Archived room allows unpin room, clear folder, unpin thread -> 204.
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Delete.Url($"/api/rooms/{w.Shared}/pin"); s.StatusCodeShouldBe(204); });
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Delete.Url($"/api/rooms/{w.Shared}/folder"); s.StatusCodeShouldBe(204); });
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Delete.Url($"/api/threads/{w.SideThread}/pin"); s.StatusCodeShouldBe(204); });
    }

    [Fact]
    public async Task pinning_caps_lazily_prune_stale_ids_and_reject_overflow_with_409()
    {
        var w = await SeedAsync();

        // Seed 24 live rooms + 1 stale deleted room in Alice's PinnedRooms (total 25).
        var liveRooms = new List<Guid>(PersonChatOrganization.MaxPinnedRooms);
        for (var i = 0; i < PersonChatOrganization.MaxPinnedRooms; i++)
            liveRooms.Add(await f.CreateSharedRoomAsync(w.Alice, $"Cap Room {i:D2}", [], ["jules"]));

        var staleRoom = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var doc = PersonChatOrganization.Create(w.Alice, w.OrgId, now);
            for (var i = 0; i < 24; i++)
                doc.PinnedRooms[liveRooms[i]] = now;
            doc.PinnedRooms[staleRoom] = now;
            s.Store(doc);
            await s.SaveChangesAsync();
        }

        // Pinning the 25th live room succeeds because staleRoom is pruned.
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Url($"/api/rooms/{liveRooms[24]}/pin"); s.StatusCodeShouldBe(204); });
        await using (var q1 = f.Query())
        {
            var doc = (await q1.LoadAsync<PersonChatOrganization>(w.Alice))!;
            doc.PinnedRooms.ShouldNotContainKey(staleRoom);
            doc.PinnedRooms.Count.ShouldBe(PersonChatOrganization.MaxPinnedRooms);
        }

        // Pinning a 26th live room fails with 409.
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Url($"/api/rooms/{w.Shared}/pin"); s.StatusCodeShouldBe(409); });

        // Thread pinning cap (50) with 1 stale closed thread.
        var liveThreads = new List<Guid>(PersonChatOrganization.MaxPinnedThreads);
        for (var i = 0; i < PersonChatOrganization.MaxPinnedThreads; i++)
            liveThreads.Add(await f.StartThreadAsync(w.Alice, w.Shared, $"Cap Thread {i:D2}"));

        var staleThread = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var doc = (await s.LoadAsync<PersonChatOrganization>(w.Alice))!;
            for (var i = 0; i < 49; i++)
                doc.PinnedThreads[liveThreads[i]] = now;
            doc.PinnedThreads[staleThread] = now;
            s.Store(doc);
            await s.SaveChangesAsync();
        }

        // 50th live thread succeeds (stale pruned), 51st fails with 409.
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Url($"/api/threads/{liveThreads[49]}/pin"); s.StatusCodeShouldBe(204); });
        await using (var q2 = f.Query())
        {
            var doc = (await q2.LoadAsync<PersonChatOrganization>(w.Alice))!;
            doc.PinnedThreads.ShouldNotContainKey(staleThread);
            doc.PinnedThreads.Count.ShouldBe(PersonChatOrganization.MaxPinnedThreads);
        }
        await f.Host.Scenario(s => { s.AsPerson(w.Alice); s.Put.Url($"/api/threads/{w.SideThread}/pin"); s.StatusCodeShouldBe(409); });
    }

    [Fact]
    public async Task optimistic_concurrency_conflict_maps_to_409_not_500()
    {
        var w = await SeedAsync();
        await CreateFolderAsync(w.Alice, "Initial");

        // (a) Concurrent UPDATE race -> deterministic JasperFx.ConcurrencyException -> HTTP 409.
        var updateHold = f.CommitFailure.HoldNextCommit(
            u => u.UpdatesFor<PersonChatOrganization>().Any(d => d.Id == w.Alice));
        Task<Alba.IScenarioResult> losingUpdate;
        try
        {
            losingUpdate = f.Host.Scenario(s =>
            {
                s.AsPerson(w.Alice);
                s.Post.Json(new { name = "Losing" }).ToUrl("/api/me/chat-folders");
                s.IgnoreStatusCode();
            });
            await updateHold.Reached;

            await using var winnerSession = f.Host.DocumentStore().LightweightSession();
            var aliceDoc = (await winnerSession.LoadAsync<PersonChatOrganization>(w.Alice))!;
            aliceDoc.Folders.Add(new PersonRoomFolder { Id = Guid.NewGuid(), Name = "Winning", CreatedAt = DateTimeOffset.UtcNow });
            winnerSession.Update(aliceDoc);
            await winnerSession.SaveChangesAsync();
        }
        finally
        {
            updateHold.Release();
        }

        var updateResult = await losingUpdate;
        updateResult.Context.Response.StatusCode.ShouldBe((int)HttpStatusCode.Conflict);
        updateResult.Context.Response.ContentType.ShouldStartWith(ProblemBodies.ContentType);
        using (var body = JsonDocument.Parse(await updateResult.ReadAsTextAsync()))
        {
            body.RootElement.GetProperty("title").GetString().ShouldBe("Conflict");
            body.RootElement.GetProperty("detail").GetString().ShouldBe(Refusals.ConcurrencyConflictDetail);
        }

        await using (var qAlice = f.Query())
        {
            var names = (await qAlice.LoadAsync<PersonChatOrganization>(w.Alice))!.Folders.Select(x => x.Name).ToList();
            names.ShouldBe(["Initial", "Winning"]);
        }

        // (b) First-write INSERT race -> deterministic DocumentAlreadyExistsException -> HTTP 409.
        var insertHold = f.CommitFailure.HoldNextCommit(
            u => u.InsertsFor<PersonChatOrganization>().Any(d => d.Id == w.Bob));
        Task<Alba.IScenarioResult> losingInsert;
        try
        {
            losingInsert = f.Host.Scenario(s =>
            {
                s.AsPerson(w.Bob);
                s.Put.Url($"/api/rooms/{w.Shared}/pin");
                s.IgnoreStatusCode();
            });
            await insertHold.Reached;

            await using var winnerSession = f.Host.DocumentStore().LightweightSession();
            var bobDoc = PersonChatOrganization.Create(w.Bob, w.OrgId, DateTimeOffset.UtcNow);
            bobDoc.PinnedRooms[w.Direct] = DateTimeOffset.UtcNow;
            winnerSession.Insert(bobDoc);
            await winnerSession.SaveChangesAsync();
        }
        finally
        {
            insertHold.Release();
        }

        var insertResult = await losingInsert;
        insertResult.Context.Response.StatusCode.ShouldBe((int)HttpStatusCode.Conflict);
        insertResult.Context.Response.ContentType.ShouldStartWith(ProblemBodies.ContentType);
        using (var body = JsonDocument.Parse(await insertResult.ReadAsTextAsync()))
        {
            body.RootElement.GetProperty("title").GetString().ShouldBe("Conflict");
            body.RootElement.GetProperty("detail").GetString().ShouldBe(Refusals.ConcurrencyConflictDetail);
        }

        await using (var qBob = f.Query())
        {
            var bobAfter = (await qBob.LoadAsync<PersonChatOrganization>(w.Bob))!;
            bobAfter.PinnedRooms.Keys.ShouldBe([w.Direct]);
        }
    }
}
