using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Agent.Boards;
using Meshstead.Boards;
using Meshstead.Messages;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Web.Boards;
using Meshstead.Web.Tests.Api;
using Microsoft.Extensions.AI;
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

    [Fact]
    public async Task comment_with_notify_wakes_agent_and_notify_false_does_not()
    {
        f.Model.Reset();
        var fam = await f.FamilyAsync(provider: "fake", tools: []);
        var board = await CreateBoardAsync(fam.Jeff, "Comment Board");

        WorkCardView? created = null;
        await TrackAsync(async _ =>
        {
            var res = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new
                {
                    title = "Build TODO app",
                    column = CardColumn.Ready,
                    assigneeId = "jules",
                    assigneeKind = AssigneeKind.Agent,
                }).ToUrl($"/api/boards/{board.Id}/cards");
                s.StatusCodeShouldBe(201);
            });
            created = JsonSerializer.Deserialize<CardCreatedResponse>(await res.ReadAsTextAsync(), WebJson)!.Card;
        });

        var dispatched = await GetCardAsync(fam.Jeff, board.Id, created!.Id);
        dispatched.LinkedThreadId.ShouldNotBeNull();
        var callsAfterDispatch = f.Model.Calls.Count;

        // Comment with notifyAssignee: false -> no new model call
        await TrackAsync(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new { body = "Silent note", notifyAssignee = false })
                    .ToUrl($"/api/boards/{board.Id}/cards/{created!.Id}/comments");
                s.StatusCodeShouldBe(200);
            });
        });
        f.Model.Calls.Count.ShouldBe(callsAfterDispatch);

        // Comment with default notifyAssignee: true -> wakes assignee on existing linked thread with concise comment prompt
        await TrackAsync(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new { body = "Please add validation." })
                    .ToUrl($"/api/boards/{board.Id}/cards/{created!.Id}/comments");
                s.StatusCodeShouldBe(200);
            });
        });

        f.Model.Calls.Count.ShouldBeGreaterThan(callsAfterDispatch);
        var lastCall = f.Model.Calls[^1];
        lastCall.ShouldContain(m => m.Text.Contains("New comment on Card #1") && m.Text.Contains("Please add validation."));
        var afterComment = await GetCardAsync(fam.Jeff, board.Id, created!.Id);
        afterComment.LinkedThreadId.ShouldBe(dispatched.LinkedThreadId);
        afterComment.DispatchStatus.ShouldBe(CardDispatchStatus.Idle);
    }

    [Fact]
    public async Task workflow_room_unifies_handoff_thread_and_pins_workspace_key()
    {
        var fam = await f.FamilyAsync(tools: ["terminal"]);
        await f.CreateAgentAsync(fam.Jeff, id: "qa", displayName: "QA", tools: ["terminal"]);
        var sharedRoom = await f.CreateSharedRoomAsync(fam.Jeff, "Eng Room", [fam.Jeff], ["jules", "qa"]);
        var board = await CreateBoardAsync(fam.Jeff, "Unified Board");

        // Reject unknown workflowRoomId
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { workflowRoomId = Guid.NewGuid() })
                .ToUrl($"/api/boards/{board.Id}/settings");
            s.StatusCodeShouldBe(400);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                autoDispatch = true,
                reviewerAgentId = "qa",
                workflowRoomId = sharedRoom,
                maxConcurrentDispatches = 2,
                maxHandoffsPerCard = 6,
                denyAndCarryOn = false,
            }).ToUrl($"/api/boards/{board.Id}/settings");
            s.StatusCodeShouldBe(200);
        });

        WorkCardView? created = null;
        await TrackAsync(async _ =>
        {
            var res = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new
                {
                    title = "Shared workspace task",
                    column = CardColumn.Ready,
                    assigneeId = "jules",
                    assigneeKind = AssigneeKind.Agent,
                }).ToUrl($"/api/boards/{board.Id}/cards");
                s.StatusCodeShouldBe(201);
            });
            created = JsonSerializer.Deserialize<CardCreatedResponse>(await res.ReadAsTextAsync(), WebJson)!.Card;
        });

        var dispatched = await GetCardAsync(fam.Jeff, board.Id, created!.Id);
        dispatched.LinkedRoomId.ShouldBe(sharedRoom);
        dispatched.WorkspaceKey.ShouldBe($"r-{sharedRoom:N}");

        // Move to InReview -> hands off to QA in the SAME thread and keeps Jules's pinned WorkspaceKey
        await TrackAsync(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new { column = CardColumn.InReview })
                    .ToUrl($"/api/boards/{board.Id}/cards/{created.Id}/move");
                s.StatusCodeShouldBe(200);
            });
        });

        var reviewed = await GetCardAsync(fam.Jeff, board.Id, created.Id);
        reviewed.Assignee.ShouldNotBeNull().Id.ShouldBe("qa");
        reviewed.LinkedRoomId.ShouldBe(sharedRoom);
        reviewed.LinkedThreadId.ShouldBe(dispatched.LinkedThreadId);
        reviewed.WorkspaceKey.ShouldBe($"r-{sharedRoom:N}");
    }

    [Fact]
    public async Task coordinator_triages_unassigned_ready_card_and_board_tools_are_auto_offered()
    {
        f.Model.Reset();
        var fam = await f.FamilyAsync(provider: "fake", tools: []); // zero board tools ticked!
        var board = await CreateBoardAsync(fam.Jeff, "Coord Board");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                autoDispatch = true,
                coordinatorAgentId = "jules",
                maxConcurrentDispatches = 2,
                maxHandoffsPerCard = 6,
                denyAndCarryOn = false,
            }).ToUrl($"/api/boards/{board.Id}/settings");
            s.StatusCodeShouldBe(200);
        });

        var callsBefore = f.Model.Calls.Count;
        WorkCardView? created = null;
        await TrackAsync(async _ =>
        {
            var res = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new
                {
                    title = "Triage me",
                    column = CardColumn.Ready,
                }).ToUrl($"/api/boards/{board.Id}/cards");
                s.StatusCodeShouldBe(201);
            });
            created = JsonSerializer.Deserialize<CardCreatedResponse>(await res.ReadAsTextAsync(), WebJson)!.Card;
        });

        f.Model.Calls.Count.ShouldBeGreaterThan(callsBefore);
        var card = await GetCardAsync(fam.Jeff, board.Id, created!.Id);
        // Coordinator triage leaves the card in Ready until assigned/moved
        card.Column.ShouldBe(CardColumn.Ready);
        card.LinkedThreadId.ShouldNotBeNull();
        // Board tools were auto-offered on the BoardCard turn even though jules.Tools was empty
        f.Model.Calls[^1].ShouldContain(m => m.Role == ChatRole.System && m.Text.Contains("## Kanban card turn"));
    }

    [Fact]
    public async Task card_move_blocks_while_subagent_running_and_saga_waits_for_completion()
    {
        var fam = await f.FamilyAsync(tools: ["board_list", "card_move", "delegate_task", "terminal"]);
        await f.CreateAgentAsync(fam.Jeff, id: "scout", displayName: "Scout", tools: ["terminal"]);
        var board = await CreateBoardAsync(fam.Jeff, "Subagent Board");

        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                title = "Async QA card",
                column = CardColumn.Backlog,
                assigneeId = "jules",
                assigneeKind = AssigneeKind.Agent,
            }).ToUrl($"/api/boards/{board.Id}/cards");
            s.StatusCodeShouldBe(201);
        });
        var card = JsonSerializer.Deserialize<CardCreatedResponse>(await createRes.ReadAsTextAsync(), WebJson)!.Card;

        // Seed an active saga turn and a running SubagentRun linked to this card
        var turnId = Guid.NewGuid();
        var subRunId = Guid.NewGuid();
        var followUpTurnId = Guid.NewGuid();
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

            session.Store(new SubagentRun
            {
                Id = subRunId,
                OrgId = storedCard.OrgId,
                RoomId = fam.PJ,
                ParentThreadId = fam.PJThread,
                ParentTurnId = turnId,
                ParentAgentId = "jules",
                TargetAgentId = "scout",
                SpeakerId = fam.Jeff,
                BoardCardId = card.Id,
                Status = SubagentStatus.Running,
                TaskPrompt = "QA the app",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await session.SaveChangesAsync();
        }

        // CardMoveTool refuses moving to InReview while subagent is running
        var where = new ListTestData.Where(await f.OrgOfAsync(fam.Jeff), fam.PJ, fam.Jeff, [fam.Jeff]);
        var moveRes = await f.ExecutedListAsync(where.ListCall(
            "card_move",
            JsonSerializer.Serialize(new { card = card.Id.ToString(), column = "InReview" }),
            threadId: fam.PJThread,
            callId: "m1"));
        moveRes.Outcome.ShouldBe(ToolOutcome.Failed);
        moveRes.Content.ShouldContain("still running");

        // Ending the parent turn while subagent is still running puts card in WaitingSubagents and keeps saga alive
        await TrackAsync(async bus => await bus.PublishAsync(new CardTurnEnded(card.Id, turnId, "completed")));
        var waiting = await GetCardAsync(fam.Jeff, board.Id, card.Id);
        waiting.DispatchStatus.ShouldBe(CardDispatchStatus.WaitingSubagents);

        await using (var q = f.Query())
        {
            var activeSaga = await q.LoadAsync<CardWorkflowSaga>(card.Id);
            activeSaga.ShouldNotBeNull().WaitingForSubagents.ShouldBeTrue();
        }

        // Mark subagent completed and publish CardSubagentCompleted -> follow-up turn -> CardTurnEnded completes saga
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var sub = await session.LoadAsync<SubagentRun>(subRunId);
            sub!.Status = SubagentStatus.Completed;
            session.Store(sub);
            await session.SaveChangesAsync();
        }

        await TrackAsync(async bus => await bus.PublishAsync(new CardSubagentCompleted(card.Id, subRunId, followUpTurnId)));
        var resumed = await GetCardAsync(fam.Jeff, board.Id, card.Id);
        resumed.DispatchStatus.ShouldBe(CardDispatchStatus.Running);
        resumed.ActiveDispatchTurnId.ShouldBe(followUpTurnId);

        await TrackAsync(async bus => await bus.PublishAsync(new CardTurnEnded(card.Id, followUpTurnId, "completed")));
        var finished = await GetCardAsync(fam.Jeff, board.Id, card.Id);
        finished.DispatchStatus.ShouldBe(CardDispatchStatus.Idle);

        await using (var q = f.Query())
        {
            (await q.LoadAsync<CardWorkflowSaga>(card.Id)).ShouldBeNull();
        }
    }

    [Fact]
    public async Task delegate_task_includes_browser_for_workspace_agents_and_shares_workspace_on_board_card()
    {
        var fam = await f.FamilyAsync(tools: ["terminal", "delegate_task"]);
        await f.CreateAgentAsync(fam.Jeff, id: "scout", displayName: "Scout", tools: ["terminal"]);
        var cardId = Guid.NewGuid();
        var where = new ListTestData.Where(await f.OrgOfAsync(fam.Jeff), fam.PJ, fam.Jeff, [fam.Jeff]);

        var call = where.ListCall(
            "delegate_task",
            JsonSerializer.Serialize(new
            {
                agent = "scout",
                task = "Verify UI with browser",
                tools = new[] { "terminal", "browser" },
            }),
            threadId: fam.PJThread,
            callId: "d1");
        call = call with { Context = call.Context with { InitiatedBy = [Initiators.BoardCard(cardId)] } };
        var res = await f.ExecutedListAsync(call);

        res.Outcome.ShouldBe(ToolOutcome.Succeeded);
        res.Content.ShouldContain("browser");

        await using var q = f.Query();
        var run = (await q.Query<SubagentRun>().Where(r => r.BoardCardId == cardId).ToListAsync()).ShouldHaveSingleItem();
        run.AllowedTools.ShouldContain("browser");
        run.WorkspaceKeyOverride.ShouldBe($"p-{fam.Jeff:N}-jules");
    }

    [Fact]
    public async Task card_dispatch_tool_dispatches_card_with_auto_dispatch_off_and_completes_saga()
    {
        var fam = await f.FamilyAsync(tools: ["board_list", "card_create", "card_dispatch", "card_comment", "card_move"]);
        var org = await f.OrgOfAsync(fam.Jeff);
        var board = await CreateBoardAsync(fam.Jeff, "Manual Dispatch Board");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { autoDispatch = false }).ToUrl($"/api/boards/{board.Id}/settings");
            s.StatusCodeShouldBe(200);
        });

        var where = new ListTestData.Where(org, fam.G, fam.Jeff, [fam.Jeff, fam.Amanda], Agent: "jules");
        var createRes = await f.ExecutedListAsync(where.ListCall(
            "card_create",
            JsonSerializer.Serialize(new
            {
                title = "Backlog task to dispatch",
                board = board.Id.ToString(),
                column = "Backlog",
                assignee = "jules",
            }),
            threadId: fam.GThread,
            callId: "cd1"));
        createRes.Outcome.ShouldBe(ToolOutcome.Succeeded);

        WorkCardView createdCard;
        await using (var q = f.Query())
        {
            var stored = (await q.Query<WorkCard>().Where(c => c.BoardId == board.Id).ToListAsync()).ShouldHaveSingleItem();
            stored.DispatchStatus.ShouldBe(CardDispatchStatus.Idle);
            createdCard = WorkCardView.Of(stored);
        }

        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync(new Func<IMessageContext, Task>(async _ =>
        {
            var dispatchRes = await f.InvokeListAsync(where.ListCall(
                "card_dispatch",
                JsonSerializer.Serialize(new { card = $"#{createdCard.Number}", board = board.Id.ToString() }),
                threadId: fam.GThread,
                callId: "cd2"));
            dispatchRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
            dispatchRes.Content.ShouldContain("Queued for Jules");
        }));

        tracked.Executed.MessagesOf<DispatchCard>().ShouldContain(m => m.CardId == createdCard.Id && m.Manual);

        var updated = await GetCardAsync(fam.Jeff, board.Id, createdCard.Id);
        updated.Column.ShouldBe(CardColumn.Backlog);
        updated.LinkedRoomId.ShouldNotBeNull();
        updated.LinkedThreadId.ShouldNotBeNull();
        updated.DispatchStatus.ShouldBe(CardDispatchStatus.Idle);
        updated.LastDispatchSummary.ShouldBe("Completed in Backlog.");

        await using (var q = f.Query())
        {
            (await q.LoadAsync<CardWorkflowSaga>(createdCard.Id)).ShouldBeNull();
        }
    }

    [Fact]
    public async Task card_dispatch_tool_refuses_done_unassigned_running_and_self_dispatch()
    {
        var fam = await f.FamilyAsync(tools: ["card_create", "card_dispatch"]);
        var org = await f.OrgOfAsync(fam.Jeff);
        var board = await CreateBoardAsync(fam.Jeff, "Refusal Board");
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { autoDispatch = false }).ToUrl($"/api/boards/{board.Id}/settings");
            s.StatusCodeShouldBe(200);
        });

        var where = new ListTestData.Where(org, fam.G, fam.Jeff, [fam.Jeff, fam.Amanda], Agent: "jules");

        // 1. Done card
        await f.ExecutedListAsync(where.ListCall(
            "card_create",
            JsonSerializer.Serialize(new { title = "Already done", board = board.Id.ToString(), column = "Done", assignee = "jules" }),
            threadId: fam.GThread,
            callId: "r1"));
        var doneRes = await f.ExecutedListAsync(where.ListCall("card_dispatch", JsonSerializer.Serialize(new { card = "#1", board = board.Id.ToString() }), threadId: fam.GThread, callId: "r2"));
        doneRes.Outcome.ShouldBe(ToolOutcome.Failed);
        doneRes.Content.ShouldContain("Done");

        // 2. Unassigned card (no board coordinator)
        await f.ExecutedListAsync(where.ListCall(
            "card_create",
            JsonSerializer.Serialize(new { title = "Unassigned", board = board.Id.ToString(), column = "Ready" }),
            threadId: fam.GThread,
            callId: "r3"));
        var unassignedRes = await f.ExecutedListAsync(where.ListCall("card_dispatch", JsonSerializer.Serialize(new { card = "#2", board = board.Id.ToString() }), threadId: fam.GThread, callId: "r4"));
        unassignedRes.Outcome.ShouldBe(ToolOutcome.Failed);
        unassignedRes.Content.ShouldContain("Assign");

        // 3. Running card & 4. Self-dispatch
        await f.ExecutedListAsync(where.ListCall(
            "card_create",
            JsonSerializer.Serialize(new { title = "Running card", board = board.Id.ToString(), column = "Ready", assignee = "jules" }),
            threadId: fam.GThread,
            callId: "r5"));

        Guid runningCardId;
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var card = (await session.Query<WorkCard>().Where(c => c.BoardId == board.Id && c.Number == 3).ToListAsync()).Single();
            runningCardId = card.Id;
            card.DispatchStatus = CardDispatchStatus.Running;
            card.ActiveDispatchTurnId = Guid.NewGuid();
            session.Store(card);
            await session.SaveChangesAsync();
        }

        var runningRes = await f.ExecutedListAsync(where.ListCall("card_dispatch", JsonSerializer.Serialize(new { card = "#3", board = board.Id.ToString() }), threadId: fam.GThread, callId: "r6"));
        runningRes.Outcome.ShouldBe(ToolOutcome.Failed);
        runningRes.Content.ShouldContain("already running");

        var selfCall = where.ListCall("card_dispatch", JsonSerializer.Serialize(new { card = "#3", board = board.Id.ToString() }), threadId: fam.GThread, callId: "r7");
        selfCall = selfCall with { Context = selfCall.Context with { InitiatedBy = [Initiators.BoardCard(runningCardId)] } };
        var selfRes = await f.ExecutedListAsync(selfCall);
        selfRes.Outcome.ShouldBe(ToolOutcome.Failed);
        selfRes.Content.ShouldContain("cannot dispatch itself");
    }

    [Fact]
    public async Task card_create_with_dispatch_true_defaults_to_ready_validates_assignee_and_dispatches_once()
    {
        var fam = await f.FamilyAsync(tools: ["card_create", "card_dispatch"]);
        var org = await f.OrgOfAsync(fam.Jeff);
        var board = await CreateBoardAsync(fam.Jeff, "Create Dispatch Board");
        board.Settings.AutoDispatch.ShouldBeTrue();

        var where = new ListTestData.Where(org, fam.G, fam.Jeff, [fam.Jeff, fam.Amanda], Agent: "jules");

        // Refuses unassigned before creating card
        var badRes = await f.ExecutedListAsync(where.ListCall(
            "card_create",
            JsonSerializer.Serialize(new { title = "No assignee", board = board.Id.ToString(), dispatch = true }),
            threadId: fam.GThread,
            callId: "cd-bad"));
        badRes.Outcome.ShouldBe(ToolOutcome.Failed);
        badRes.Content.ShouldContain("Assign");

        await using (var q = f.Query())
        {
            (await q.Query<WorkCard>().Where(c => c.BoardId == board.Id).ToListAsync()).ShouldBeEmpty();
        }

        // Creates in Ready by default and dispatches exactly once
        IReadOnlyList<DispatchCard> dispatches = [];
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync(new Func<IMessageContext, Task>(async _ =>
        {
            var okRes = await f.InvokeListAsync(where.ListCall(
                "card_create",
                JsonSerializer.Serialize(new { title = "Auto-ready dispatch", board = board.Id.ToString(), assignee = "jules", dispatch = true }),
                threadId: fam.GThread,
                callId: "cd-ok"));
            okRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
            okRes.Content.ShouldContain("Column: Ready");
        }));

        dispatches = tracked.Executed.MessagesOf<DispatchCard>().ToList();
        dispatches.Count.ShouldBe(1);
        dispatches[0].Manual.ShouldBeTrue();

        var created = (await f.Query().Query<WorkCard>().Where(c => c.BoardId == board.Id).ToListAsync()).ShouldHaveSingleItem();
        created.Column.ShouldBe(CardColumn.InProgress);
        created.DispatchStatus.ShouldBe(CardDispatchStatus.Idle);
    }

    [Fact]
    public async Task api_tools_catalog_includes_card_dispatch_under_boards_group()
    {
        var fam = await f.FamilyAsync();
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/tools");
            s.StatusCodeShouldBe(200);
        });
        var rows = JsonSerializer.Deserialize<List<Meshstead.Web.Admin.ToolListing>>(await res.ReadAsTextAsync(), WebJson)!;
        var cardDispatch = rows.Single(r => r.Name == "card_dispatch");
        cardDispatch.Group.ShouldBe(ToolGroups.Boards);
    }
}
