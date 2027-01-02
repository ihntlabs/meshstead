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

    [Fact]
    public void plan_masks_edit_resend_superseded_and_leaves_regenerate_intact()
    {
        var regenId = Guid.NewGuid();
        var editResendId = Guid.NewGuid();
        var actor = Guid.NewGuid();
        IEvent[] stream =
        [
            new Event<MessagePosted>(Posted(regenId, "Attempt 1")) { Sequence = 10, Version = 1 },
            new Event<MessageSuperseded>(new MessageSuperseded(regenId, Thread, Room, Org, actor, T0.AddMinutes(1), SupersedeKind.Regenerate)) { Sequence = 11, Version = 2 },
            new Event<MessagePosted>(Posted(editResendId, "Old reply")) { Sequence = 20, Version = 3 },
            new Event<MessageEdited>(Edited(editResendId, "Old reply edited", 2)) { Sequence = 21, Version = 4 },
            new Event<MessageSuperseded>(new MessageSuperseded(editResendId, Thread, Room, Org, actor, T0.AddMinutes(3), SupersedeKind.EditResend)) { Sequence = 22, Version = 5 },
        ];

        var regenPlan = MessageRedaction.Plan(stream, regenId);
        regenPlan.IsDeleted.ShouldBeFalse();
        regenPlan.SequencesToMask.ShouldBeEmpty();
        regenPlan.LatestEditedText.ShouldBeNull();

        var editResendPlan = MessageRedaction.Plan(stream, editResendId);
        editResendPlan.IsDeleted.ShouldBeTrue();
        editResendPlan.SequencesToMask.Order().ShouldBe([20L, 21L]);
        editResendPlan.LatestEditedText.ShouldBeNull();
    }

    [Fact]
    public void message_record_projection_matches_rebuild_after_masking_for_regenerate_and_edit_resend()
    {
        var projection = new MessageRecordProjection();
        var actor = Guid.NewGuid();
        var regenId = Guid.NewGuid();
        var editResendId = Guid.NewGuid();

        var regenEvents = new IEvent[]
        {
            new Event<MessagePosted>(Posted(regenId, "Kept attempt") with { ReasoningEffort = Meshstead.Agents.ReasoningEffort.High }) { Sequence = 1, Version = 1 },
            new Event<MessageSuperseded>(new MessageSuperseded(regenId, Thread, Room, Org, actor, T0.AddMinutes(1), SupersedeKind.Regenerate)) { Sequence = 2, Version = 2 },
        };

        var regenLive = EvolveAll(projection, regenId, regenEvents);
        var regenPlan = MessageRedaction.Plan(regenEvents, regenId);
        regenPlan.SequencesToMask.ShouldBeEmpty();
        var regenRebuilt = EvolveAll(projection, regenId, ApplyMask(regenEvents, regenPlan));

        regenLive.ShouldNotBeNull();
        regenLive.Text.ShouldBe("Kept attempt");
        regenLive.ReasoningEffort.ShouldBe(Meshstead.Agents.ReasoningEffort.High);
        regenLive.SupersededKind.ShouldBe(SupersedeKind.Regenerate);
        regenLive.SupersededAt.ShouldBe(T0.AddMinutes(1));
        regenRebuilt.ShouldBeEquivalentTo(regenLive);

        var editResendEvents = new IEvent[]
        {
            new Event<MessagePosted>(Posted(editResendId, "Secret reply")) { Sequence = 10, Version = 3 },
            new Event<MessageEdited>(Edited(editResendId, "Secret reply v2", 2)) { Sequence = 11, Version = 4 },
            new Event<MessageSuperseded>(new MessageSuperseded(editResendId, Thread, Room, Org, actor, T0.AddMinutes(3), SupersedeKind.EditResend)) { Sequence = 12, Version = 5 },
            // Out-of-order Regenerate must not downgrade EditResend, and subsequent edit must not restore text.
            new Event<MessageSuperseded>(new MessageSuperseded(editResendId, Thread, Room, Org, actor, T0.AddMinutes(4), SupersedeKind.Regenerate)) { Sequence = 13, Version = 6 },
            new Event<MessageEdited>(Edited(editResendId, "Must not reappear", 5)) { Sequence = 14, Version = 7 },
        };

        var editResendLive = EvolveAll(projection, editResendId, editResendEvents);
        var editResendPlan = MessageRedaction.Plan(editResendEvents, editResendId);
        var editResendRebuilt = EvolveAll(projection, editResendId, ApplyMask(editResendEvents, editResendPlan));

        editResendLive.ShouldNotBeNull();
        editResendLive.Text.ShouldBe("");
        editResendLive.SupersededKind.ShouldBe(SupersedeKind.EditResend);
        editResendLive.SupersededAt.ShouldBe(T0.AddMinutes(3));
        editResendRebuilt.ShouldBeEquivalentTo(editResendLive);
    }

    [Fact]
    public void turn_record_projection_sets_superseded_at_idempotently()
    {
        var projection = new TurnRecordProjection();
        var turnId = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var first = T0.AddMinutes(1);
        var second = T0.AddMinutes(5);

        TurnRecord? snap = null;
        snap = projection.Evolve(snap, turnId, new Event<TurnQueued>(new TurnQueued(turnId, "sage", Guid.NewGuid(), TurnMode.Required)) { StreamId = Thread });
        snap = projection.Evolve(snap, turnId, new Event<TurnSuperseded>(new TurnSuperseded(turnId, Thread, Room, Org, actor, first, SupersedeKind.Regenerate)) { StreamId = Thread });
        snap = projection.Evolve(snap, turnId, new Event<TurnSuperseded>(new TurnSuperseded(turnId, Thread, Room, Org, actor, second, SupersedeKind.EditResend)) { StreamId = Thread });

        snap.SupersededAt.ShouldBe(first);
    }

    private static MessageRecord? EvolveAll(MessageRecordProjection projection, Guid id, IEnumerable<IEvent> events)
    {
        MessageRecord? snap = null;
        foreach (var ev in events)
            snap = projection.Evolve(snap, id, ev);
        return snap;
    }

    private static IEvent[] ApplyMask(IReadOnlyList<IEvent> events, MessageRedactionPlan plan) =>
    [
        .. events.Select(ev =>
        {
            if (!plan.SequencesToMask.Contains(ev.Sequence)) return ev;
            return ev.Data switch
            {
                MessagePosted p => new Event<MessagePosted>(MessageRedaction.Mask(p)) { Sequence = ev.Sequence, Version = ev.Version, Timestamp = ev.Timestamp },
                MessageEdited ed => new Event<MessageEdited>(MessageRedaction.Mask(ed)) { Sequence = ev.Sequence, Version = ev.Version, Timestamp = ev.Timestamp },
                _ => ev,
            };
        }),
    ];

    private static MessagePosted Posted(Guid messageId, string text) =>
        new(messageId, Thread, Room, Org, AuthorKind.Person, Guid.NewGuid().ToString(), text, $"room:{Room}", T0, null);

    private static MessageEdited Edited(Guid messageId, string text, int minutesAfter) =>
        new(messageId, Thread, Room, Org, text, T0.AddMinutes(minutesAfter));
}
