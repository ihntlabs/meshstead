using JasperFx.Events;
using Meshstead.Rooms;

namespace Meshstead.Core.Tests.Rooms;

public class MessageRedactionTests
{
    private static readonly Guid Org = Guid.NewGuid();
    private static readonly Guid Room = Guid.NewGuid();
    private static readonly Guid Thread = Guid.NewGuid();
    private static readonly DateTimeOffset T0 = new(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void mask_message_posted_clears_only_text_and_preserves_attachments_and_all_metadata()
    {
        var messageId = Guid.NewGuid();
        var turnId = Guid.NewGuid();
        var replyId = Guid.NewGuid();
        var actsFor = Guid.NewGuid();
        var boardCardId = Guid.NewGuid();
        var job = new JobPost(JobPart.Output, actsFor, "Daily Digest", Gated: true, SharedRoom: true);
        var process = new ProcessPost("proc-1", "build", "dotnet build", 0, "exited", actsFor);
        var subagent = new SubagentPost(Guid.NewGuid(), "helper", "Helper", "completed", 1, 3, "Inspect logs", actsFor);
        var attachments = new List<MessageAttachment>
        {
            new("att-1", "secret-diagram.png", "image/png", AttachmentKind.Image, 1024, "abc123", ".png"),
        };

        var posted = new MessagePosted(
            MessageId: messageId,
            ThreadId: Thread,
            RoomId: Room,
            OrgId: Org,
            AuthorKind: AuthorKind.Person,
            AuthorId: actsFor.ToString(),
            Text: "Sensitive message body",
            Scope: $"room:{Room}",
            At: T0,
            TurnId: turnId,
            InReplyTo: replyId,
            Job: job,
            OffRecord: true,
            Fallback: "Answered by backup model",
            Process: process,
            Subagent: subagent,
            Attachments: attachments,
            BoardCardId: boardCardId,
            ActsFor: actsFor,
            AgentHop: 2,
            RoutingNote: "routed");

        var masked = MessageRedaction.Mask(posted);

        masked.Text.ShouldBe("");
        masked.ShouldBe(posted with { Text = "" });
        masked.Attachments.ShouldBeSameAs(attachments);
    }

    [Fact]
    public void mask_message_edited_clears_only_text_and_preserves_metadata()
    {
        var messageId = Guid.NewGuid();
        var edited = new MessageEdited(messageId, Thread, Room, Org, "Superseded draft", T0.AddMinutes(2));

        var masked = MessageRedaction.Mask(edited);

        masked.Text.ShouldBe("");
        masked.MessageId.ShouldBe(messageId);
        masked.ThreadId.ShouldBe(Thread);
        masked.RoomId.ShouldBe(Room);
        masked.OrgId.ShouldBe(Org);
        masked.EditedAt.ShouldBe(T0.AddMinutes(2));
    }

    [Fact]
    public void plan_returns_empty_when_message_was_neither_edited_nor_deleted()
    {
        var messageId = Guid.NewGuid();
        IEvent[] stream =
        [
            new Event<MessagePosted>(Posted(messageId, "Original")) { Sequence = 10, Version = 1 },
        ];

        var plan = MessageRedaction.Plan(stream, messageId);

        plan.IsDeleted.ShouldBeFalse();
        plan.SequencesToMask.ShouldBeEmpty();
        plan.LatestEditedText.ShouldBeNull();
    }

    [Fact]
    public void plan_for_single_edit_masks_posted_and_preserves_latest_edit()
    {
        var messageId = Guid.NewGuid();
        IEvent[] stream =
        [
            new Event<MessagePosted>(Posted(messageId, "Draft v0")) { Sequence = 10, Version = 1 },
            new Event<MessageEdited>(Edited(messageId, "Published v1", 1)) { Sequence = 15, Version = 2 },
        ];

        var plan = MessageRedaction.Plan(stream, messageId);

        plan.IsDeleted.ShouldBeFalse();
        plan.SequencesToMask.ShouldBe([10L]);
        plan.LatestEditedText.ShouldBe("Published v1");
    }

    [Fact]
    public void plan_for_multiple_edits_masks_posted_and_older_edits_while_ignoring_other_messages()
    {
        var targetId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        IEvent[] stream =
        [
            new Event<MessagePosted>(Posted(targetId, "Draft v0")) { Sequence = 10, Version = 1 },
            new Event<MessagePosted>(Posted(otherId, "Other v0")) { Sequence = 11, Version = 2 },
            new Event<MessageEdited>(Edited(otherId, "Other v1", 1)) { Sequence = 12, Version = 3 },
            new Event<MessageEdited>(Edited(targetId, "Draft v1", 2)) { Sequence = 20, Version = 4 },
            new Event<MessageEdited>(Edited(targetId, "Final v2", 3)) { Sequence = 30, Version = 5 },
        ];

        var plan = MessageRedaction.Plan(stream, targetId);

        plan.IsDeleted.ShouldBeFalse();
        plan.SequencesToMask.Order().ShouldBe([10L, 20L]);
        plan.LatestEditedText.ShouldBe("Final v2");
    }

    [Fact]
    public void plan_when_deleted_masks_posted_and_all_edits_for_that_message()
    {
        var targetId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        IEvent[] stream =
        [
            new Event<MessagePosted>(Posted(targetId, "Secret v0")) { Sequence = 10, Version = 1 },
            new Event<MessageEdited>(Edited(targetId, "Secret v1", 1)) { Sequence = 20, Version = 2 },
            new Event<MessagePosted>(Posted(otherId, "Keep me")) { Sequence = 25, Version = 3 },
            new Event<MessageDeleted>(new MessageDeleted(targetId, Thread, Room, Org, Guid.NewGuid(), T0.AddMinutes(5))) { Sequence = 30, Version = 4 },
        ];

        var plan = MessageRedaction.Plan(stream, targetId);

        plan.IsDeleted.ShouldBeTrue();
        plan.SequencesToMask.Order().ShouldBe([10L, 20L]);
        plan.LatestEditedText.ShouldBeNull();
    }

    [Fact]
    public void plan_is_idempotent_when_prior_events_are_already_masked()
    {
        var editedId = Guid.NewGuid();
        var deletedId = Guid.NewGuid();
        IEvent[] stream =
        [
            new Event<MessagePosted>(Posted(editedId, "")) { Sequence = 10, Version = 1 },
            new Event<MessageEdited>(Edited(editedId, "", 1)) { Sequence = 20, Version = 2 },
            new Event<MessageEdited>(Edited(editedId, "Final v2", 2)) { Sequence = 30, Version = 3 },
            new Event<MessagePosted>(Posted(deletedId, "")) { Sequence = 40, Version = 4 },
            new Event<MessageEdited>(Edited(deletedId, "", 3)) { Sequence = 50, Version = 5 },
            new Event<MessageDeleted>(new MessageDeleted(deletedId, Thread, Room, Org, Guid.NewGuid(), T0.AddMinutes(4))) { Sequence = 60, Version = 6 },
        ];

        var editPlan = MessageRedaction.Plan(stream, editedId);
        editPlan.IsDeleted.ShouldBeFalse();
        editPlan.SequencesToMask.ShouldBeEmpty();
        editPlan.LatestEditedText.ShouldBe("Final v2");

        var deletePlan = MessageRedaction.Plan(stream, deletedId);
        deletePlan.IsDeleted.ShouldBeTrue();
        deletePlan.SequencesToMask.ShouldBeEmpty();
        deletePlan.LatestEditedText.ShouldBeNull();
    }

    [Fact]
    public void plan_handles_legacy_null_text_without_throwing()
    {
        var editedId = Guid.NewGuid();
        var deletedId = Guid.NewGuid();
        IEvent[] stream =
        [
            new Event<MessagePosted>(Posted(editedId, null!)) { Sequence = 10, Version = 1 },
            new Event<MessageEdited>(Edited(editedId, null!, 1)) { Sequence = 20, Version = 2 },
            new Event<MessageEdited>(Edited(editedId, "Final v2", 2)) { Sequence = 30, Version = 3 },
            new Event<MessagePosted>(Posted(deletedId, null!)) { Sequence = 40, Version = 4 },
            new Event<MessageEdited>(Edited(deletedId, null!, 3)) { Sequence = 50, Version = 5 },
            new Event<MessageDeleted>(new MessageDeleted(deletedId, Thread, Room, Org, Guid.NewGuid(), T0.AddMinutes(4))) { Sequence = 60, Version = 6 },
        ];

        var editPlan = MessageRedaction.Plan(stream, editedId);
        editPlan.SequencesToMask.ShouldBeEmpty();
        editPlan.LatestEditedText.ShouldBe("Final v2");

        var deletePlan = MessageRedaction.Plan(stream, deletedId);
        deletePlan.IsDeleted.ShouldBeTrue();
        deletePlan.SequencesToMask.ShouldBeEmpty();
    }

    private static MessagePosted Posted(Guid messageId, string text) =>
        new(messageId, Thread, Room, Org, AuthorKind.Person, Guid.NewGuid().ToString(), text, $"room:{Room}", T0, null);

    private static MessageEdited Edited(Guid messageId, string text, int minutesAfter) =>
        new(messageId, Thread, Room, Org, text, T0.AddMinutes(minutesAfter));
}
