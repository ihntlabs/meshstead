using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Agent.Boards;
using Meshstead.Boards;
using Meshstead.Messages;
using Meshstead.Web.Boards;
using Meshstead.Web.Tests.Api;
using Shouldly;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Boards;

[Collection("meshstead")]
public class CardWorkflowSagaSpecs(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private async Task<BoardSummaryView> CreateBoardAsync(Guid personId, string name = "Dispatch Board")
    {
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(personId);
            s.Post.Json(new { name }).ToUrl("/api/boards");
            s.StatusCodeShouldBe(201);
        });
        return JsonSerializer.Deserialize<BoardCreatedResponse>(await res.ReadAsTextAsync(), WebJson)!.Board;
    }

    private async Task<WorkCardView> GetCardAsync(Guid personId, Guid boardId, Guid cardId)
    {
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(personId);
            s.Get.Url($"/api/boards/{boardId}");
            s.StatusCodeShouldBe(200);
        });
        var detail = JsonSerializer.Deserialize<BoardDetailView>(await res.ReadAsTextAsync(), WebJson)!;
        return detail.Cards.Single(c => c.Id == cardId);
    }

    private Task TrackAsync(Func<IMessageContext, Task> action) =>
        f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync(action);

    [Fact]
    public async Task ready_card_assigned_to_agent_auto_dispatches_runs_turn_and_completes_saga()
    {
        var fam = await f.FamilyAsync(tools: ["board_list", "card_comment", "card_move"]);
        var board = await CreateBoardAsync(fam.Jeff);
        board.Settings.AutoDispatch.ShouldBeTrue();

        WorkCardView? created = null;
        await TrackAsync(async _ =>
        {
            var res = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new
                {
                    title = "Investigate login latency",
                    description = "Check p95 on /api/auth/login",
                    column = CardColumn.Ready,
                    assigneeId = "jules",
                    assigneeKind = AssigneeKind.Agent,
                }).ToUrl($"/api/boards/{board.Id}/cards");
                s.StatusCodeShouldBe(201);
            });
            created = JsonSerializer.Deserialize<CardCreatedResponse>(await res.ReadAsTextAsync(), WebJson)!.Card;
        });

        created.ShouldNotBeNull();
        var updated = await GetCardAsync(fam.Jeff, board.Id, created.Id);
        updated.Column.ShouldBe(CardColumn.InProgress);
        updated.LinkedRoomId.ShouldNotBeNull();
        updated.LinkedThreadId.ShouldNotBeNull();
        updated.DispatchStatus.ShouldBe(CardDispatchStatus.Idle);
        updated.ActiveDispatchTurnId.ShouldBeNull();
        updated.LastDispatchSummary.ShouldBe("Turn finished.");
        updated.DispatchedAt.ShouldNotBeNull();

        await using var q = f.Query();
        var saga = await q.LoadAsync<CardWorkflowSaga>(created.Id);
        saga.ShouldBeNull();
    }

    [Fact]
    public async Task in_review_with_reviewer_agent_auto_dispatches_reviewer()
    {
        var fam = await f.FamilyAsync(tools: ["board_list", "card_comment", "card_move"]);
        await f.CreateAgentAsync(fam.Jeff, id: "qa", displayName: "QA", tools: ["board_list", "card_comment", "card_move"]);
        var board = await CreateBoardAsync(fam.Jeff, "QA Board");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                autoDispatch = true,
                reviewerAgentId = "qa",
                maxConcurrentDispatches = 2,
                maxHandoffsPerCard = 6,
                denyAndCarryOn = false,
            }).ToUrl($"/api/boards/{board.Id}/settings");
            s.StatusCodeShouldBe(200);
        });

        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                title = "Verify checkout flow",
                column = CardColumn.Backlog,
                assigneeId = "jules",
                assigneeKind = AssigneeKind.Agent,
            }).ToUrl($"/api/boards/{board.Id}/cards");
            s.StatusCodeShouldBe(201);
        });
        var card = JsonSerializer.Deserialize<CardCreatedResponse>(await createRes.ReadAsTextAsync(), WebJson)!.Card;

        await TrackAsync(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new { column = CardColumn.InReview })
                    .ToUrl($"/api/boards/{board.Id}/cards/{card.Id}/move");
                s.StatusCodeShouldBe(200);
            });
        });

        var reviewed = await GetCardAsync(fam.Jeff, board.Id, card.Id);
        reviewed.Assignee.ShouldNotBeNull().Id.ShouldBe("qa");
        reviewed.LinkedThreadId.ShouldNotBeNull();
        reviewed.DispatchStatus.ShouldBe(CardDispatchStatus.Idle);
    }

    [Fact]
    public async Task handoff_cap_moves_card_to_blocked_and_completes_saga()
    {
        var fam = await f.FamilyAsync(tools: ["board_list"]);
        await f.CreateAgentAsync(fam.Jeff, id: "qa", displayName: "QA", tools: ["board_list"]);
        var board = await CreateBoardAsync(fam.Jeff, "Cap Board");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                autoDispatch = true,
                reviewerAgentId = "qa",
                maxConcurrentDispatches = 2,
                maxHandoffsPerCard = 1,
                denyAndCarryOn = false,
            }).ToUrl($"/api/boards/{board.Id}/settings");
            s.StatusCodeShouldBe(200);
        });

        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                title = "Ping-pong card",
                column = CardColumn.Backlog,
                assigneeId = "jules",
                assigneeKind = AssigneeKind.Agent,
            }).ToUrl($"/api/boards/{board.Id}/cards");
            s.StatusCodeShouldBe(201);
        });
        var card = JsonSerializer.Deserialize<CardCreatedResponse>(await createRes.ReadAsTextAsync(), WebJson)!.Card;

        // Seed an active saga that already used 1 handoff (at the cap) and ends a turn while card is in InReview.
        var turnId = Guid.NewGuid();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var storedCard = await session.LoadAsync<WorkCard>(card.Id);
            storedCard!.Column = CardColumn.InReview;
            storedCard.DispatchStatus = CardDispatchStatus.Running;
            storedCard.ActiveDispatchTurnId = turnId;
            session.Store(storedCard);

            session.Store(new CardWorkflowSaga
            {
                Id = card.Id,
                OrgId = storedCard.OrgId,
                BoardId = board.Id,
                ActiveTurnId = turnId,
                CurrentAgentId = "jules",
                TriggerPersonId = fam.Jeff,
                HandoffCount = 1,
                StartedAt = DateTimeOffset.UtcNow,
            });
            await session.SaveChangesAsync();
        }

        await TrackAsync(async bus =>
        {
            await bus.PublishAsync(new CardTurnEnded(card.Id, turnId, "completed"));
        });

        var blocked = await GetCardAsync(fam.Jeff, board.Id, card.Id);
        blocked.Column.ShouldBe(CardColumn.Blocked);
        blocked.BlockedReason.ShouldNotBeNull().ShouldContain("handoff limit");

        await using var q = f.Query();
        (await q.LoadAsync<CardWorkflowSaga>(card.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task manual_dispatch_validates_state_and_runs_backlog_card()
    {
        var fam = await f.FamilyAsync(tools: ["board_list"]);
        var board = await CreateBoardAsync(fam.Jeff, "Manual Board");

        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { title = "Draft task", column = CardColumn.Backlog })
                .ToUrl($"/api/boards/{board.Id}/cards");
            s.StatusCodeShouldBe(201);
        });
        var card = JsonSerializer.Deserialize<CardCreatedResponse>(await createRes.ReadAsTextAsync(), WebJson)!.Card;

        // Unassigned card cannot be dispatched.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/boards/{board.Id}/cards/{card.Id}/dispatch");
            s.StatusCodeShouldBe(400);
        });

        // Assign to Jules (in Backlog -> no auto-dispatch), then manually dispatch.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { assigneeId = "jules", assigneeKind = AssigneeKind.Agent })
                .ToUrl($"/api/boards/{board.Id}/cards/{card.Id}/assignee");
            s.StatusCodeShouldBe(200);
        });

        await TrackAsync(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/boards/{board.Id}/cards/{card.Id}/dispatch");
                s.StatusCodeShouldBe(200);
            });
        });

        var afterDispatch = await GetCardAsync(fam.Jeff, board.Id, card.Id);
        afterDispatch.LinkedThreadId.ShouldNotBeNull();
        afterDispatch.DispatchStatus.ShouldBe(CardDispatchStatus.Idle);

        // Move to Done -> manual dispatch rejected with 409.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { column = CardColumn.Done })
                .ToUrl($"/api/boards/{board.Id}/cards/{card.Id}/move");
            s.StatusCodeShouldBe(200);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/boards/{board.Id}/cards/{card.Id}/dispatch");
            s.StatusCodeShouldBe(409);
        });
    }

    [Fact]
    public async Task update_board_settings_persists_config_and_rejects_unknown_agent()
    {
        var fam = await f.FamilyAsync(tools: ["board_list"]);
        var board = await CreateBoardAsync(fam.Jeff, "Settings Board");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { reviewerAgentId = "missing-agent" })
                .ToUrl($"/api/boards/{board.Id}/settings");
            s.StatusCodeShouldBe(400);
        });

        var putRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                autoDispatch = false,
                reviewerAgentId = "jules",
                coordinatorAgentId = (string?)null,
                maxConcurrentDispatches = 4,
                maxHandoffsPerCard = 10,
                denyAndCarryOn = true,
            }).ToUrl($"/api/boards/{board.Id}/settings");
            s.StatusCodeShouldBe(200);
        });
        var saved = JsonSerializer.Deserialize<BoardWorkflowSettingsView>(await putRes.ReadAsTextAsync(), WebJson)!;
        saved.AutoDispatch.ShouldBeFalse();
        saved.ReviewerAgentId.ShouldBe("jules");
        saved.MaxConcurrentDispatches.ShouldBe(4);
        saved.MaxHandoffsPerCard.ShouldBe(10);
        saved.DenyAndCarryOn.ShouldBeTrue();

        var listRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/boards");
            s.StatusCodeShouldBe(200);
        });
        var list = JsonSerializer.Deserialize<BoardListResponse>(await listRes.ReadAsTextAsync(), WebJson)!;
        var fetched = list.Boards.Single(b => b.Id == board.Id);
        fetched.Settings.AutoDispatch.ShouldBeFalse();
        fetched.Settings.ReviewerAgentId.ShouldBe("jules");
        fetched.Settings.DenyAndCarryOn.ShouldBeTrue();
    }

    [Fact]
    public async Task manual_move_to_done_cancels_active_saga()
    {
        var fam = await f.FamilyAsync(tools: ["board_list"]);
        var board = await CreateBoardAsync(fam.Jeff, "Cancel Board");

        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                title = "Cancel mid-flight",
                column = CardColumn.Backlog,
                assigneeId = "jules",
                assigneeKind = AssigneeKind.Agent,
            }).ToUrl($"/api/boards/{board.Id}/cards");
            s.StatusCodeShouldBe(201);
        });
        var card = JsonSerializer.Deserialize<CardCreatedResponse>(await createRes.ReadAsTextAsync(), WebJson)!.Card;

        var turnId = Guid.NewGuid();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var storedCard = await session.LoadAsync<WorkCard>(card.Id);
            storedCard!.Column = CardColumn.InProgress;
            storedCard.DispatchStatus = CardDispatchStatus.Running;
            storedCard.ActiveDispatchTurnId = turnId;
            session.Store(storedCard);

            session.Store(new CardWorkflowSaga
            {
                Id = card.Id,
                OrgId = storedCard.OrgId,
                BoardId = board.Id,
                ActiveTurnId = turnId,
                CurrentAgentId = "jules",
                TriggerPersonId = fam.Jeff,
                StartedAt = DateTimeOffset.UtcNow,
            });
            await session.SaveChangesAsync();
        }

        await TrackAsync(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new { column = CardColumn.Done })
                    .ToUrl($"/api/boards/{board.Id}/cards/{card.Id}/move");
                s.StatusCodeShouldBe(200);
            });
        });

        var doneCard = await GetCardAsync(fam.Jeff, board.Id, card.Id);
        doneCard.Column.ShouldBe(CardColumn.Done);
        doneCard.DispatchStatus.ShouldBe(CardDispatchStatus.Idle);
        doneCard.ActiveDispatchTurnId.ShouldBeNull();

        await using var q = f.Query();
        (await q.LoadAsync<CardWorkflowSaga>(card.Id)).ShouldBeNull();
    }
}
