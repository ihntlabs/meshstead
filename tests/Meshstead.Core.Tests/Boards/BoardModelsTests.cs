using Meshstead.Boards;
using Shouldly;

namespace Meshstead.Core.Tests.Boards;

public class BoardModelsTests
{
    [Fact]
    public void column_and_priority_parsing_handles_variants()
    {
        BoardStore.TryParseColumn("backlog", out var c1).ShouldBeTrue();
        c1.ShouldBe(CardColumn.Backlog);

        BoardStore.TryParseColumn("in_progress", out var c2).ShouldBeTrue();
        c2.ShouldBe(CardColumn.InProgress);

        BoardStore.TryParseColumn("in-review", out var c3).ShouldBeTrue();
        c3.ShouldBe(CardColumn.InReview);

        BoardStore.TryParseColumn("blocked", out var c4).ShouldBeTrue();
        c4.ShouldBe(CardColumn.Blocked);

        BoardStore.TryParseColumn("Done", out var c5).ShouldBeTrue();
        c5.ShouldBe(CardColumn.Done);

        BoardStore.TryParseColumn("unknown", out _).ShouldBeFalse();

        BoardStore.TryParsePriority("urgent", out var p1).ShouldBeTrue();
        p1.ShouldBe(CardPriority.Urgent);
        BoardStore.TryParsePriority("nope", out _).ShouldBeFalse();
    }

    [Fact]
    public void labels_are_trimmed_and_deduplicated_case_insensitively()
    {
        var (labels, err) = BoardStore.NormalizeLabels(["  Backend ", "backend", "", "QA"]);
        err.ShouldBeNull();
        labels.ShouldBe(["Backend", "QA"]);

        var (_, tooLong) = BoardStore.NormalizeLabels([new string('x', WorkCard.MaxLabelChars + 1)]);
        tooLong.ShouldNotBeNull();
    }

    [Fact]
    public void card_mutations_record_audit_trail_and_toggle_criteria()
    {
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var jules = CardActor.Agent("jules", "Jules");
        var coder = CardActor.Agent("coder", "Coder");

        var card = new WorkCard
        {
            Id = Guid.NewGuid(),
            Number = 1,
            Title = "Initial",
            Column = CardColumn.Backlog,
            AcceptanceCriteria =
            [
                new AcceptanceCriterion { Id = Guid.NewGuid(), Text = "Unit tests pass", Checked = false },
                new AcceptanceCriterion { Id = Guid.NewGuid(), Text = "QA signoff", Checked = false },
            ],
        };

        BoardStore.ApplyUpdate(card, new CardUpdateSpec(
            Title: "Build Kanban",
            Priority: CardPriority.High,
            Labels: ["wave-3"],
            CheckCriteria: ["1"]), jules, now).ShouldBeNull();

        card.Title.ShouldBe("Build Kanban");
        card.Priority.ShouldBe(CardPriority.High);
        card.Labels.ShouldBe(["wave-3"]);
        card.AcceptanceCriteria[0].Checked.ShouldBeTrue();
        card.AcceptanceCriteria[1].Checked.ShouldBeFalse();

        BoardStore.ApplyAssign(card, new CardAssignee(AssigneeKind.Agent, "coder", "Coder"), jules, now.AddMinutes(1));
        BoardStore.ApplyMove(card, CardColumn.Blocked, null, "Waiting on API schema", coder, now.AddMinutes(2)).ShouldBeNull();
        card.Column.ShouldBe(CardColumn.Blocked);
        card.BlockedReason.ShouldBe("Waiting on API schema");

        BoardStore.ApplyMove(card, CardColumn.InReview, null, "Schema ready", coder, now.AddMinutes(3)).ShouldBeNull();
        card.Column.ShouldBe(CardColumn.InReview);
        card.BlockedReason.ShouldBeNull();

        var (comment, commentErr) = BoardStore.CreateComment(card, "Ready for QA verification", coder, now.AddMinutes(4));
        commentErr.ShouldBeNull();
        comment.ShouldNotBeNull().Body.ShouldBe("Ready for QA verification");
        comment.CardId.ShouldBe(card.Id);
        card.CommentCount.ShouldBe(1);
        card.Comments.ShouldBeEmpty();

        card.AuditTrail.Select(a => a.Action).ShouldBe(["updated", "assigned", "moved", "moved", "commented"]);
    }

    [Fact]
    public void apply_settings_validates_bounds_and_normalizes_agents()
    {
        var now = new DateTimeOffset(2026, 12, 4, 4, 0, 0, TimeSpan.Zero);
        var board = new WorkBoard { Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), Name = "Ops" };

        board.AutoDispatch.ShouldBeTrue();
        board.MaxConcurrentDispatches.ShouldBe(2);
        board.MaxHandoffsPerCard.ShouldBe(6);

        BoardStore.ApplySettings(board, false, "  qa  ", " ", 0, 6, true, now).ShouldNotBeNull().ShouldContain("between 1 and 10");
        BoardStore.ApplySettings(board, false, "  qa  ", " ", 2, 0, true, now).ShouldNotBeNull().ShouldContain("between 1 and 20");
        BoardStore.ApplySettings(board, false, "  qa  ", " ", 2, 21, true, now).ShouldNotBeNull().ShouldContain("between 1 and 20");

        BoardStore.ApplySettings(board, false, "  qa  ", "   ", 4, 8, true, now).ShouldBeNull();
        board.AutoDispatch.ShouldBeFalse();
        board.ReviewerAgentId.ShouldBe("qa");
        board.CoordinatorAgentId.ShouldBeNull();
        board.MaxConcurrentDispatches.ShouldBe(4);
        board.MaxHandoffsPerCard.ShouldBe(8);
        board.DenyAndCarryOn.ShouldBeTrue();
        board.UpdatedAt.ShouldBe(now);
    }

    [Fact]
    public void workspace_override_respects_room_and_single_person_boundaries()
    {
        var org = new OrgId(Guid.NewGuid());
        var room = new RoomId(Guid.NewGuid());
        var otherRoom = new RoomId(Guid.NewGuid());
        var thread = new ThreadId(Guid.NewGuid());
        var jeff = new PersonId(Guid.NewGuid());
        var amanda = new PersonId(Guid.NewGuid());
        var turn = new TurnId(Guid.NewGuid());

        var billRoomKey = Meshstead.Sandbox.Protocol.WorkspaceKey.ForRoom(room.Value, "bill");
        var otherRoomKey = Meshstead.Sandbox.Protocol.WorkspaceKey.ForRoom(otherRoom.Value, "bill");
        var jeffPersonKey = Meshstead.Sandbox.Protocol.WorkspaceKey.ForPerson(jeff.Value, "bill");
        var amandaPersonKey = Meshstead.Sandbox.Protocol.WorkspaceKey.ForPerson(amanda.Value, "bill");

        Meshstead.Sandbox.Protocol.WorkspaceKey.PersonOf(jeffPersonKey).ShouldBe(jeff.Value);
        Meshstead.Sandbox.Protocol.WorkspaceKey.PersonOf(billRoomKey).ShouldBeNull();

        // Shared room override allowed when room matches
        var sharedCtx = new TurnContext(org, room, thread, jeff, new HashSet<PersonId> { jeff, amanda },
            new AgentId("scout"), null, [Initiators.Person(jeff)], turn, billRoomKey);
        Meshstead.Tools.Workspaces.For(sharedCtx).Key.ShouldBe(billRoomKey);

        // Cross-room override rejected -> falls back to shared room workspace
        var crossRoomCtx = sharedCtx with { WorkspaceKeyOverride = otherRoomKey };
        Meshstead.Tools.Workspaces.For(crossRoomCtx).Key.ShouldBe(Meshstead.Sandbox.Protocol.WorkspaceKey.ForRoom(room.Value));

        // Single-person private override allowed when speaker matches
        var privateCtx = new TurnContext(org, room, thread, jeff, new HashSet<PersonId> { jeff },
            new AgentId("scout"), null, [Initiators.Person(jeff)], turn, jeffPersonKey);
        Meshstead.Tools.Workspaces.For(privateCtx).Key.ShouldBe(jeffPersonKey);

        // Another person's private workspace rejected
        var otherPersonCtx = privateCtx with { WorkspaceKeyOverride = amandaPersonKey };
        Meshstead.Tools.Workspaces.For(otherPersonCtx).Key.ShouldBe(Meshstead.Sandbox.Protocol.WorkspaceKey.ForPerson(jeff.Value, "scout"));

        // Multi-person audience cannot mount a personal workspace override
        var multiAudienceCtx = sharedCtx with { WorkspaceKeyOverride = jeffPersonKey };
        Meshstead.Tools.Workspaces.For(multiAudienceCtx).Key.ShouldBe(Meshstead.Sandbox.Protocol.WorkspaceKey.ForRoom(room.Value));
    }
}
