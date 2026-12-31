using Meshstead.Rooms;

namespace Meshstead.Core.Tests.Rooms;

/// <summary>The audit and notice a change to a room leaves (<see cref="RoomRecords.For"/>).</summary>
public class RoomRecordsTests
{
    private static readonly DateTimeOffset At = new(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);

    private static readonly RoomEventKind[] Announced =
        [RoomEventKind.OwnerChanged, RoomEventKind.Archived, RoomEventKind.Restored, RoomEventKind.AdminJoined, RoomEventKind.MachineReset, RoomEventKind.RetentionChanged];

    public static TheoryData<RoomEventKind> Kinds() => [.. Enum.GetValues<RoomEventKind>()];

    private static Room RoomOf() => new() { Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), Kind = RoomKind.Shared, Name = "Family" };

    [Theory]
    [MemberData(nameof(Kinds))]
    public void every_kind_is_audited_and_only_the_announced_kinds_are_noticed(RoomEventKind kind)
    {
        var (audit, notice) = RoomRecords.For(RoomOf(), kind, Guid.NewGuid(), null, At);

        audit.Kind.ShouldBe(kind);
        if (Announced.Contains(kind))
        {
            notice.ShouldNotBeNull();
            notice.Kind.ShouldBe(kind);
        }
        else
            notice.ShouldBeNull();
    }

    [Fact]
    public void the_records_hold_ids_and_the_time_given()
    {
        var room = RoomOf();
        var (actor, subject) = (Guid.NewGuid(), Guid.NewGuid());

        var (audit, notice) = RoomRecords.For(room, RoomEventKind.OwnerChanged, actor, subject, At);

        audit.OrgId.ShouldBe(room.OrgId);
        audit.RoomId.ShouldBe(room.Id);
        (audit.Actor, audit.Subject, audit.At).ShouldBe((actor, subject, At));
        audit.Id.ShouldNotBe(Guid.Empty);
        notice.ShouldNotBeNull();
        notice.RoomId.ShouldBe(room.Id);
        (notice.Actor, notice.Subject, notice.At).ShouldBe((actor, subject, At));
        notice.Id.ShouldNotBe(Guid.Empty);
        notice.Id.ShouldNotBe(audit.Id);
        notice.RetentionDays.ShouldBeNull();
    }

    [Fact]
    public void retention_changed_records_days_on_notice_only()
    {
        var room = RoomOf();
        var actor = Guid.NewGuid();

        var (audit, notice) = RoomRecords.For(room, RoomEventKind.RetentionChanged, actor, subject: null, At, retentionDays: 30);

        audit.Kind.ShouldBe(RoomEventKind.RetentionChanged);
        typeof(RoomAudit).GetProperty("RetentionDays").ShouldBeNull();
        notice.ShouldNotBeNull();
        notice.Kind.ShouldBe(RoomEventKind.RetentionChanged);
        notice.RetentionDays.ShouldBe(30);
    }
}
