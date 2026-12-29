using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Boards;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Tools;
using Meshstead.Web.Boards;
using Meshstead.Web.Tests.Api;
using Shouldly;

namespace Meshstead.Web.Tests.Boards;

[Collection("meshstead")]
public class KanbanBoardSpecs(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    [Fact]
    public async Task http_endpoints_manage_boards_cards_and_enforce_room_visibility()
    {
        var fam = await f.FamilyAsync(tools: ["board_list", "card_create"]);

        // 1. Create an org-wide board and a shared-room board (Room G = {Jeff, Amanda}, not Gus).
        var orgRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "Engineering", description = "Org engineering board" }).ToUrl("/api/boards");
            s.StatusCodeShouldBe(201);
        });
        var orgBoard = JsonSerializer.Deserialize<BoardCreatedResponse>(await orgRes.ReadAsTextAsync(), WebJson)!.Board;

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { autoDispatch = false }).ToUrl($"/api/boards/{orgBoard.Id}/settings");
            s.StatusCodeShouldBe(200);
        });

        var roomRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "Family Tasks", roomId = fam.G }).ToUrl("/api/boards");
            s.StatusCodeShouldBe(201);
        });
        var roomBoard = JsonSerializer.Deserialize<BoardCreatedResponse>(await roomRes.ReadAsTextAsync(), WebJson)!.Board;

        // Amanda (in Room G) sees both boards; Gus (not in Room G) sees only the org board and gets 404 on Room G's board.
        var amandaListRes = await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url("/api/boards"); s.StatusCodeShouldBe(200); });
        var amandaList = JsonSerializer.Deserialize<BoardListResponse>(await amandaListRes.ReadAsTextAsync(), WebJson)!;
        amandaList.Boards.Select(b => b.Id).ShouldContain(orgBoard.Id);
        amandaList.Boards.Select(b => b.Id).ShouldContain(roomBoard.Id);

        var gusListRes = await f.Host.Scenario(s => { s.AsPerson(fam.Gus); s.Get.Url("/api/boards"); s.StatusCodeShouldBe(200); });
        var gusList = JsonSerializer.Deserialize<BoardListResponse>(await gusListRes.ReadAsTextAsync(), WebJson)!;
        gusList.Boards.Select(b => b.Id).ShouldBe([orgBoard.Id]);

        await f.Host.Scenario(s => { s.AsPerson(fam.Gus); s.Get.Url($"/api/boards/{roomBoard.Id}"); s.StatusCodeShouldBe(404); });

        // 2. Create card on Engineering board assigned to agent jules.
        var cardRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                title = "Build phase 4b",
                description = "Implement subagents and Kanban",
                column = CardColumn.Ready,
                priority = CardPriority.High,
                labels = new[] { "wave-3", "backend" },
                acceptanceCriteria = new[] { "Unit tests pass", "QA verified" },
                assigneeId = "jules",
                assigneeKind = AssigneeKind.Agent,
            }).ToUrl($"/api/boards/{orgBoard.Id}/cards");
            s.StatusCodeShouldBe(201);
        });
        var created = JsonSerializer.Deserialize<CardCreatedResponse>(await cardRes.ReadAsTextAsync(), WebJson)!.Card;
        created.Number.ShouldBe(1);
        created.Column.ShouldBe(CardColumn.Ready);
        created.Priority.ShouldBe(CardPriority.High);
        created.Assignee.ShouldNotBeNull().Id.ShouldBe("jules");
        created.AcceptanceCriteria.Count.ShouldBe(2);

        // 3. Update card (toggle criterion 1 checked)
        var updRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                priority = CardPriority.Urgent,
                checkCriteria = new[] { "1" },
            }).ToUrl($"/api/boards/{orgBoard.Id}/cards/{created.Id}");
            s.StatusCodeShouldBe(200);
        });
        var updated = JsonSerializer.Deserialize<WorkCardView>(await updRes.ReadAsTextAsync(), WebJson)!;
        updated.Priority.ShouldBe(CardPriority.Urgent);
        updated.AcceptanceCriteria[0].Checked.ShouldBeTrue();
        updated.AcceptanceCriteria[1].Checked.ShouldBeFalse();

        // 4. Move to Blocked with reason, then InReview, and reassign to Amanda
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { column = CardColumn.Blocked, reason = "Need design signoff" })
                .ToUrl($"/api/boards/{orgBoard.Id}/cards/{created.Id}/move");
            s.StatusCodeShouldBe(200);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { assigneeId = fam.Amanda.ToString(), assigneeKind = AssigneeKind.Person })
                .ToUrl($"/api/boards/{orgBoard.Id}/cards/{created.Id}/assignee");
            s.StatusCodeShouldBe(200);
        });

        // 5. Comment on card
        var commentRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { body = "Design approved!" })
                .ToUrl($"/api/boards/{orgBoard.Id}/cards/{created.Id}/comments");
            s.StatusCodeShouldBe(200);
        });
        var commented = JsonSerializer.Deserialize<WorkCardView>(await commentRes.ReadAsTextAsync(), WebJson)!;
        commented.Comments.ShouldHaveSingleItem().Body.ShouldBe("Design approved!");
        commented.AuditTrail.Select(a => a.Action).ShouldBe(["created", "assigned", "updated", "moved", "assigned", "commented"]);

        // 6. Delete card & archive board, then verify recreating a board with the same archived name succeeds.
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Delete.Url($"/api/boards/{orgBoard.Id}/cards/{created.Id}"); s.StatusCodeShouldBe(204); });
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Delete.Url($"/api/boards/{orgBoard.Id}"); s.StatusCodeShouldBe(204); });

        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url($"/api/boards/{orgBoard.Id}"); s.StatusCodeShouldBe(404); });

        var recreatedRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "Engineering", description = "Recreated after archive" }).ToUrl("/api/boards");
            s.StatusCodeShouldBe(201);
        });
        var recreatedBoard = JsonSerializer.Deserialize<BoardCreatedResponse>(await recreatedRes.ReadAsTextAsync(), WebJson)!.Board;
        recreatedBoard.Id.ShouldNotBe(orgBoard.Id);
        recreatedBoard.Name.ShouldBe("Engineering");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "Engineering" }).ToUrl("/api/boards");
            s.StatusCodeShouldBe(409);
        });
    }

    [Fact]
    public async Task jules_coordinator_builder_qa_workflow_succeeds_via_agent_tools()
    {
        var allBoardTools = new[] { "board_list", "card_create", "card_update", "card_move", "card_assign", "card_comment" };
        var fam = await f.FamilyAsync(tools: allBoardTools);
        var org = await f.OrgOfAsync(fam.Jeff);
        await f.CreateAgentAsync(fam.Jeff, id: "coder", displayName: "Coder", tools: allBoardTools);
        await f.CreateAgentAsync(fam.Jeff, id: "qa", displayName: "QA", tools: allBoardTools);

        var mainBoardRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "Main Board", roomId = fam.G }).ToUrl("/api/boards");
            s.StatusCodeShouldBe(201);
        });
        var mainBoard = JsonSerializer.Deserialize<BoardCreatedResponse>(await mainBoardRes.ReadAsTextAsync(), WebJson)!.Board;
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { autoDispatch = false }).ToUrl($"/api/boards/{mainBoard.Id}/settings");
            s.StatusCodeShouldBe(200);
        });

        var thread = fam.GThread;
        var julesWhere = new ListTestData.Where(org, fam.G, fam.Jeff, [fam.Jeff, fam.Amanda], Agent: "jules");
        var coderWhere = new ListTestData.Where(org, fam.G, fam.Jeff, [fam.Jeff, fam.Amanda], Agent: "coder");
        var qaWhere = new ListTestData.Where(org, fam.G, fam.Jeff, [fam.Jeff, fam.Amanda], Agent: "qa");

        // 1. Coordinator (Jules) creates card #1 in Ready assigned to Coder.
        var createReply = await f.ExecutedListAsync(julesWhere.ListCall("card_create", JsonSerializer.Serialize(new
        {
            title = "Add health endpoint",
            column = "Ready",
            priority = "High",
            labels = new[] { "api" },
            acceptance_criteria = new[] { "Returns 200 ok", "Covered by tests" },
            assignee = "coder",
        }), threadId: thread, callId: "j1"));
        createReply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        createReply.Content.ShouldContain("Card #1");

        // 2. Builder (Coder) lists cards assigned to me, moves to InProgress, checks criterion 1, comments, hands off to QA in InReview.
        var coderList = await f.ExecutedListAsync(coderWhere.ListCall("board_list", """{"assignee":"me"}""", threadId: thread, callId: "c1"));
        coderList.Outcome.ShouldBe(ToolOutcome.Succeeded);
        coderList.Content.ShouldContain("#1 [Ready]");

        (await f.ExecutedListAsync(coderWhere.ListCall("card_move", """{"card":"#1","column":"InProgress"}""", threadId: thread, callId: "c2")))
            .Outcome.ShouldBe(ToolOutcome.Succeeded);
        (await f.ExecutedListAsync(coderWhere.ListCall("card_update", """{"card":"#1","check_criteria":["1"]}""", threadId: thread, callId: "c3")))
            .Outcome.ShouldBe(ToolOutcome.Succeeded);
        (await f.ExecutedListAsync(coderWhere.ListCall("card_comment", """{"card":"#1","comment":"Implemented /health endpoint."}""", threadId: thread, callId: "c4")))
            .Outcome.ShouldBe(ToolOutcome.Succeeded);
        (await f.ExecutedListAsync(coderWhere.ListCall("card_move", """{"card":"#1","column":"InReview"}""", threadId: thread, callId: "c5")))
            .Outcome.ShouldBe(ToolOutcome.Succeeded);
        (await f.ExecutedListAsync(coderWhere.ListCall("card_assign", """{"card":"#1","assignee":"qa"}""", threadId: thread, callId: "c6")))
            .Outcome.ShouldBe(ToolOutcome.Succeeded);

        // 3. QA lists InReview cards assigned to me, checks criterion 2, comments, moves to Done.
        var qaList = await f.ExecutedListAsync(qaWhere.ListCall("board_list", """{"column":"InReview","assignee":"me"}""", threadId: thread, callId: "q1"));
        qaList.Outcome.ShouldBe(ToolOutcome.Succeeded);
        qaList.Content.ShouldContain("#1 [InReview]");

        (await f.ExecutedListAsync(qaWhere.ListCall("card_update", """{"card":"#1","check_criteria":["2"]}""", threadId: thread, callId: "q2")))
            .Outcome.ShouldBe(ToolOutcome.Succeeded);
        (await f.ExecutedListAsync(qaWhere.ListCall("card_comment", """{"card":"#1","comment":"Verified all checks pass."}""", threadId: thread, callId: "q3")))
            .Outcome.ShouldBe(ToolOutcome.Succeeded);
        (await f.ExecutedListAsync(qaWhere.ListCall("card_move", """{"card":"#1","column":"Done"}""", threadId: thread, callId: "q4")))
            .Outcome.ShouldBe(ToolOutcome.Succeeded);

        await using var q = f.Query();
        var card = (await q.Query<WorkCard>().Where(c => c.OrgId == org).ToListAsync()).ShouldHaveSingleItem();
        card.Column.ShouldBe(CardColumn.Done);
        card.AcceptanceCriteria.ShouldAllBe(c => c.Checked);
        card.CommentCount.ShouldBe(2);
        card.Comments.ShouldBeEmpty();
        var comments = await q.Query<WorkCardCommentRecord>()
            .Where(c => c.CardId == card.Id)
            .OrderBy(c => c.CreatedAt)
            .ThenBy(c => c.Id)
            .ToListAsync();
        comments.Select(c => c.AuthorId).ShouldBe(["coder", "qa"]);
        card.AuditTrail.Count.ShouldBeGreaterThanOrEqualTo(8);
    }

    [Fact]
    public async Task board_and_card_mutations_push_org_scoped_signalr_notifications_without_cross_org_leakage()
    {
        var allBoardTools = new[] { "board_list", "card_create", "card_update", "card_move", "card_assign", "card_comment" };
        var fam = await f.FamilyAsync(tools: allBoardTools);
        var org1 = await f.OrgOfAsync(fam.Jeff);
        var otherOrg = Guid.NewGuid();
        var otherAdmin = Guid.NewGuid();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new Organization { Id = otherOrg, Name = "Other Org" });
            session.Store(new Person { Id = otherAdmin, OrgId = otherOrg, Role = OrgRole.Admin, DisplayName = "Other Org Admin" });
            await session.SaveChangesAsync();
        }

        await using var jeffHub = await HubClient.ConnectAsync(f, fam.Jeff);
        await using var amandaHub = await HubClient.ConnectAsync(f, fam.Amanda);
        await using var otherHub = await HubClient.ConnectAsync(f, otherAdmin);

        // 1. HTTP endpoint board creation pushes boardChanged to Org 1 members (without joining any thread), never Org 2.
        var createBoardRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "Live Sprint" }).ToUrl("/api/boards");
            s.StatusCodeShouldBe(201);
        });
        var board = JsonSerializer.Deserialize<BoardCreatedResponse>(await createBoardRes.ReadAsTextAsync(), WebJson)!.Board;

        var boardCreatedPayload = await amandaHub.WaitForAsync((name, p) =>
            name == "boardChanged" && p.GetProperty("boardId").GetGuid() == board.Id && p.GetProperty("kind").GetString() == BoardChangeKinds.BoardCreated);
        boardCreatedPayload.GetProperty("boardId").GetGuid().ShouldBe(board.Id);

        // 2. HTTP endpoint card creation + move push boardChanged with cardId.
        var createCardRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { title = "Live card" }).ToUrl($"/api/boards/{board.Id}/cards");
            s.StatusCodeShouldBe(201);
        });
        var card = JsonSerializer.Deserialize<CardCreatedResponse>(await createCardRes.ReadAsTextAsync(), WebJson)!.Card;

        await amandaHub.WaitForAsync((name, p) =>
            name == "boardChanged"
            && p.GetProperty("boardId").GetGuid() == board.Id
            && p.GetProperty("kind").GetString() == BoardChangeKinds.CardCreated
            && p.GetProperty("cardId").GetGuid() == card.Id);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { column = CardColumn.InProgress }).ToUrl($"/api/boards/{board.Id}/cards/{card.Id}/move");
            s.StatusCodeShouldBe(200);
        });

        await jeffHub.WaitForAsync((name, p) =>
            name == "boardChanged"
            && p.GetProperty("kind").GetString() == BoardChangeKinds.CardMoved
            && p.GetProperty("cardId").GetGuid() == card.Id);

        // 3. Agent BoardTools (card_comment) also pushes boardChanged to Org 1 clients.
        amandaHub.Clear();
        var julesWhere = new ListTestData.Where(org1, fam.G, fam.Jeff, [fam.Jeff, fam.Amanda], Agent: "jules");
        var commentReply = await f.ExecutedListAsync(julesWhere.ListCall("card_comment", JsonSerializer.Serialize(new
        {
            board = board.Id.ToString(),
            card = card.Id.ToString(),
            comment = "Agent progress update",
        }), threadId: fam.GThread, callId: "live-c1"));
        commentReply.Outcome.ShouldBe(ToolOutcome.Succeeded);

        await amandaHub.WaitForAsync((name, p) =>
            name == "boardChanged"
            && p.GetProperty("boardId").GetGuid() == board.Id
            && p.GetProperty("kind").GetString() == BoardChangeKinds.CardCommented
            && p.GetProperty("cardId").GetGuid() == card.Id);

        // Other org connection must never receive any boardChanged event from Org 1.
        await HubClient.SentinelAsync(f, otherHub);
        otherHub.Received.Where(r => r.Name == "boardChanged").ShouldBeEmpty();
    }

    [Fact]
    public void list_boards_endpoint_is_non_transactional_and_uses_query_session()
    {
        var loadParams = typeof(ListBoardsEndpoint).GetMethod(nameof(ListBoardsEndpoint.LoadAsync))!
            .GetParameters()
            .Select(p => p.ParameterType)
            .ToList();
        loadParams.ShouldContain(typeof(IQuerySession));
        loadParams.ShouldNotContain(typeof(IDocumentSession));
        loadParams.ShouldNotContain(typeof(BoardStore));
    }
}
