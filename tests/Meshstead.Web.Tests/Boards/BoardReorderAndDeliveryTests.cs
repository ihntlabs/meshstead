using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Boards;
using Meshstead.Delivery;
using Meshstead.Messages;
using Meshstead.Web.Boards;
using Shouldly;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Boards;

[Collection("meshstead")]
public class BoardReorderAndDeliveryTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    [Fact]
    public async Task intra_column_and_cross_column_reorder_updates_contiguous_sibling_positions()
    {
        var fam = await f.FamilyAsync();

        var boardRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "Reorder Board" }).ToUrl("/api/boards");
            s.StatusCodeShouldBe(201);
        });
        var boardId = JsonSerializer.Deserialize<BoardCreatedResponse>(await boardRes.ReadAsTextAsync(), WebJson)!.Board.Id;

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { autoDispatch = false }).ToUrl($"/api/boards/{boardId}/settings");
            s.StatusCodeShouldBe(200);
        });

        async Task<WorkCardView> CreateAsync(string title, CardColumn col = CardColumn.Ready)
        {
            var r = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new { title, column = col }).ToUrl($"/api/boards/{boardId}/cards");
                s.StatusCodeShouldBe(201);
            });
            return JsonSerializer.Deserialize<CardCreatedResponse>(await r.ReadAsTextAsync(), WebJson)!.Card;
        }

        var c1 = await CreateAsync("First");
        var c2 = await CreateAsync("Second");
        var c3 = await CreateAsync("Third");

        // Move c3 to top (index 0) within Ready
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { column = CardColumn.Ready, position = 0 }).ToUrl($"/api/boards/{boardId}/cards/{c3.Id}/move");
            s.StatusCodeShouldBe(200);
        });

        var detailRes = await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url($"/api/boards/{boardId}"); s.StatusCodeShouldBe(200); });
        var detail = JsonSerializer.Deserialize<BoardDetailView>(await detailRes.ReadAsTextAsync(), WebJson)!;
        var ready = detail.Cards.Where(c => c.Column == CardColumn.Ready).OrderBy(c => c.Position).ToList();
        ready.Select(c => (c.Id, c.Position)).ShouldBe([(c3.Id, 0), (c1.Id, 1), (c2.Id, 2)]);

        // Move a Backlog card into index 1 of Ready
        var c4 = await CreateAsync("Fourth", CardColumn.Backlog);
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { column = CardColumn.Ready, position = 1 }).ToUrl($"/api/boards/{boardId}/cards/{c4.Id}/move");
            s.StatusCodeShouldBe(200);
        });

        detailRes = await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url($"/api/boards/{boardId}"); s.StatusCodeShouldBe(200); });
        detail = JsonSerializer.Deserialize<BoardDetailView>(await detailRes.ReadAsTextAsync(), WebJson)!;
        ready = detail.Cards.Where(c => c.Column == CardColumn.Ready).OrderBy(c => c.Position).ToList();
        ready.Select(c => (c.Id, c.Position)).ShouldBe([(c3.Id, 0), (c4.Id, 1), (c1.Id, 2), (c2.Id, 3)]);
    }

    [Fact]
    public async Task assigning_and_commenting_for_human_creates_deliveries_and_suppresses_self_and_invisible_users()
    {
        var fam = await f.FamilyAsync();

        // Room G has Jeff & Amanda (not Gus)
        var boardRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "Room G Board", roomId = fam.G }).ToUrl("/api/boards");
            s.StatusCodeShouldBe(201);
        });
        var boardId = JsonSerializer.Deserialize<BoardCreatedResponse>(await boardRes.ReadAsTextAsync(), WebJson)!.Board.Id;

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { autoDispatch = false }).ToUrl($"/api/boards/{boardId}/settings");
            s.StatusCodeShouldBe(200);
        });

        // 1. Self-assignment by Jeff -> NO delivery created
        WorkCardView card = null!;
        await f.Host.ExecuteAndWaitAsync(async () =>
        {
            var r = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new
                {
                    title = "Prepare release",
                    assigneeId = fam.Jeff.ToString(),
                    assigneeKind = AssigneeKind.Person,
                }).ToUrl($"/api/boards/{boardId}/cards");
                s.StatusCodeShouldBe(201);
            });
            card = JsonSerializer.Deserialize<CardCreatedResponse>(await r.ReadAsTextAsync(), WebJson)!.Card;
        });

        await using (var q = f.Query())
            (await q.Query<Meshstead.Delivery.Delivery>().ToListAsync()).ShouldBeEmpty();

        // 2. Reassign from Jeff to Amanda -> BoardCardAssigned delivery for Amanda
        await f.Host.ExecuteAndWaitAsync(async () =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Put.Json(new { assigneeId = fam.Amanda.ToString(), assigneeKind = AssigneeKind.Person })
                    .ToUrl($"/api/boards/{boardId}/cards/{card.Id}/assignee");
                s.StatusCodeShouldBe(200);
            });
        });

        await using (var q = f.Query())
        {
            var deliveries = await q.Query<Meshstead.Delivery.Delivery>().ToListAsync();
            var assigned = deliveries.ShouldHaveSingleItem();
            assigned.PersonId.ShouldBe(fam.Amanda);
            assigned.BoardId.ShouldBe(boardId);
            assigned.Kind.ShouldBe(DeliveryKind.BoardCardAssigned);
            assigned.Url.ShouldBe($"/boards/{boardId}?card={card.Id}");
        }

        // 3. Jeff comments mentioning @Gus (who cannot see Room G) while Amanda is assignee -> Amanda gets BoardCardCommented, Gus gets nothing
        await f.Host.ExecuteAndWaitAsync(async () =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new { body = "Please check this @Gus and let me know", notifyAssignee = true })
                    .ToUrl($"/api/boards/{boardId}/cards/{card.Id}/comments");
                s.StatusCodeShouldBe(200);
            });
        });

        await using (var q = f.Query())
        {
            var deliveries = await q.Query<Meshstead.Delivery.Delivery>().OrderBy(d => d.CreatedAt).ToListAsync();
            deliveries.Count.ShouldBe(2);
            deliveries.ShouldNotContain(d => d.PersonId == fam.Gus);
            var commented = deliveries.Single(d => d.Kind == DeliveryKind.BoardCardCommented);
            commented.PersonId.ShouldBe(fam.Amanda);
            commented.Body.ShouldContain("Please check this");
        }
    }
}
