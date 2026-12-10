using System.Text.Json;
using Marten;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Web.Lists;
using Shouldly;

namespace Meshstead.Web.Tests.Lists;

[Collection("meshstead")]
public class SharedListsEndpointTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task personal_and_room_lists_crud_and_visibility_gates()
    {
        var w = await f.SkillWorldAsync();

        // Create personal list
        var createPersonal = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Post.Json(new { name = "Shopping", scope = "person" }).ToUrl("/api/lists");
            s.StatusCodeShouldBe(201);
        });
        using var personalDoc = JsonDocument.Parse(createPersonal.ReadAsText());
        var personalId = personalDoc.RootElement.GetProperty("list").GetProperty("id").GetGuid();

        // Duplicate personal list name returns 409
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Post.Json(new { name = " shopping ", scope = "person" }).ToUrl("/api/lists");
            s.StatusCodeShouldBe(409);
        });

        // MemberB cannot read MemberA's personal list
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberB);
            s.Get.Url($"/api/lists/{personalId}");
            s.StatusCodeShouldBe(404);
        });

        // Add, toggle, edit, clear-completed, delete item
        var added = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Post.Json(new { text = "Milk" }).ToUrl($"/api/lists/{personalId}/items");
            s.StatusCodeShouldBe(200);
        });
        using var addedDoc = JsonDocument.Parse(added.ReadAsText());
        var itemId = addedDoc.RootElement.GetProperty("items")[0].GetProperty("id").GetGuid();
        itemId.ShouldNotBe(Guid.Empty);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Patch.Json(new { done = true, text = "Whole milk" }).ToUrl($"/api/lists/{personalId}/items/{itemId}");
            s.StatusCodeShouldBe(200);
        });

        var cleared = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Post.Url($"/api/lists/{personalId}/clear-completed");
            s.StatusCodeShouldBe(200);
        });
        using var clearedDoc = JsonDocument.Parse(cleared.ReadAsText());
        clearedDoc.RootElement.GetProperty("items").GetArrayLength().ShouldBe(0);

        // Room list: create in shared room, verify MemberB (in room) sees it, rename & delete
        var createRoomList = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Post.Json(new { name = "Weekend", scope = "room", roomId = w.Shared }).ToUrl("/api/lists");
            s.StatusCodeShouldBe(201);
        });
        using var roomListDoc = JsonDocument.Parse(createRoomList.ReadAsText());
        var roomListId = roomListDoc.RootElement.GetProperty("list").GetProperty("id").GetGuid();

        var bLists = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberB);
            s.Get.Url($"/api/lists?roomId={w.Shared}");
            s.StatusCodeShouldBe(200);
        });
        using var bDoc = JsonDocument.Parse(bLists.ReadAsText());
        bDoc.RootElement.GetArrayLength().ShouldBe(1);
        bDoc.RootElement[0].GetProperty("id").GetGuid().ShouldBe(roomListId);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberB);
            s.Patch.Json(new { name = "Weekend Chores" }).ToUrl($"/api/lists/{roomListId}");
            s.StatusCodeShouldBe(200);
        });

        // Archived room rejects list mutations with 409
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var room = await session.LoadAsync<Room>(w.Shared);
            room!.ArchivedAt = DateTimeOffset.UtcNow;
            session.Update(room);
            await session.SaveChangesAsync();
        }

        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Post.Json(new { text = "Mow lawn" }).ToUrl($"/api/lists/{roomListId}/items");
            s.StatusCodeShouldBe(409);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Delete.Url($"/api/lists/{personalId}");
            s.StatusCodeShouldBe(204);
        });
    }

    [Fact]
    public async Task list_item_id_upgrade_backfills_empty_ids_idempotently()
    {
        var w = await f.SkillWorldAsync();
        var listId = Guid.NewGuid();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Insert(new SharedList
            {
                Id = listId,
                OrgId = w.Org,
                Name = "Legacy",
                NameKey = "legacy",
                Scope = Scope.Person(new PersonId(w.MemberA)).ToString(),
                Items = [new ListItem { Id = Guid.Empty, Text = "Bread", Done = false, AddedAt = DateTimeOffset.UtcNow, AddedBy = w.MemberA }],
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await session.SaveChangesAsync();
        }

        var upgrade = new ListItemIdUpgradeInitialData();
        await upgrade.Populate(f.Host.DocumentStore(), CancellationToken.None);

        Guid assignedId;
        await using (var q = f.Host.DocumentStore().QuerySession())
        {
            var loaded = await q.LoadAsync<SharedList>(listId);
            assignedId = loaded!.Items[0].Id;
            assignedId.ShouldNotBe(Guid.Empty);
        }

        // Second run is a no-op and preserves existing IDs
        await upgrade.Populate(f.Host.DocumentStore(), CancellationToken.None);
        await using (var q = f.Host.DocumentStore().QuerySession())
        {
            var loaded = await q.LoadAsync<SharedList>(listId);
            loaded!.Items[0].Id.ShouldBe(assignedId);
        }
    }
}
