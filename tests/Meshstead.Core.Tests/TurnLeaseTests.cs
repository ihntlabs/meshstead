using Meshstead.Rooms;
using Meshstead.Turns;

namespace Meshstead.Core.Tests;

/// <summary>When a turn's lease ends: a minute past its timeout from its last activity, or the end of the calls it runs, whichever is later.</summary>
public class TurnLeaseTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
    // Timeout 120 s, so the lease from activity is 180 s.
    private static readonly TurnSettings Settings = new();

    private static DateTimeOffset At(int seconds) => T0 + TimeSpan.FromSeconds(seconds);

    [Fact]
    public void with_no_calls_the_lease_is_the_timeout_plus_a_minute()
    {
        TurnLease.End(new TurnRecord { StartedAt = At(0) }, Settings).ShouldBe(At(180));
        TurnLease.End(new TurnRecord { StartedAt = At(0), LastActivityAt = At(40) }, Settings).ShouldBe(At(220));
    }

    [Fact]
    public void a_long_call_moves_the_lease_to_its_end() =>
        TurnLease.End(new TurnRecord { StartedAt = At(0), LastActivityAt = At(0), CallsEndBy = At(300) }, Settings).ShouldBe(At(300));

    [Fact]
    public void the_later_of_the_two_wins()
    {
        // Calls ending inside the lease from activity change nothing (an ordinary step: at most 150 s after its decision).
        TurnLease.End(new TurnRecord { StartedAt = At(0), LastActivityAt = At(0), CallsEndBy = At(150) }, Settings).ShouldBe(At(180));
        // Activity after the calls' end runs the lease past it.
        TurnLease.End(new TurnRecord { StartedAt = At(0), LastActivityAt = At(200), CallsEndBy = At(300) }, Settings).ShouldBe(At(380));
        TurnLease.End(new TurnRecord { StartedAt = At(0), LastActivityAt = At(100), CallsEndBy = At(300) }, Settings).ShouldBe(At(300));
    }

    [Fact]
    public void a_record_with_no_time_has_no_lease()
    {
        TurnLease.End(null, Settings).ShouldBeNull();
        TurnLease.End(new TurnRecord(), Settings).ShouldBeNull();
        TurnLease.End(new TurnRecord(), Settings, new TurnLeaseRecord()).ShouldBeNull();
    }

    [Fact]
    public void lease_record_advances_expiry_without_ever_rolling_back_newer_turn_record_timestamps()
    {
        var record = new TurnRecord { StartedAt = At(0), LastActivityAt = At(40) };
        var newerHeartbeat = new TurnLeaseRecord { LastActivityAt = At(100), UpdatedAt = At(100) };
        TurnLease.End(record, Settings, newerHeartbeat).ShouldBe(At(280));

        // If a real turn event (e.g. checklist/approval) advanced TurnRecord.LastActivityAt past the last heartbeat, Later wins.
        var newerEventRecord = new TurnRecord { StartedAt = At(0), LastActivityAt = At(150) };
        TurnLease.End(newerEventRecord, Settings, newerHeartbeat).ShouldBe(At(330));

        // Longer on-stream TurnRecord.CallsEndBy still wins over heartbeat activity + Lease.
        var longerRecordCall = new TurnRecord { StartedAt = At(0), LastActivityAt = At(40), CallsEndBy = At(500) };
        TurnLease.End(longerRecordCall, Settings, newerHeartbeat).ShouldBe(At(500));
    }
}
