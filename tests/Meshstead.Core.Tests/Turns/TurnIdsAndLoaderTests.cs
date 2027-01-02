using Meshstead.Rooms;
using Meshstead.Turns;

namespace Meshstead.Core.Tests.Turns;

public class TurnIdsAndLoaderTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void turn_ids_for_regenerate_and_edit_resend_are_deterministic_and_distinct()
    {
        var triggerId = Guid.NewGuid();
        var t1 = TurnIds.ForTrigger(triggerId, "sage");
        var retry = TurnIds.ForRetry(t1.Value);
        var esc = TurnIds.ForEscalation(t1.Value);
        var regen1 = TurnIds.ForRegenerate(t1.Value);
        var regen2 = TurnIds.ForRegenerate(regen1.Value);
        var regen3 = TurnIds.ForRegenerate(regen2.Value);

        TurnIds.ForRegenerate(t1.Value).ShouldBe(regen1);
        new[] { t1, retry, esc, regen1, regen2, regen3 }.Distinct().Count().ShouldBe(6);

        var resend1Sage = TurnIds.ForEditResend(triggerId, "sage", 1);
        var resend2Sage = TurnIds.ForEditResend(triggerId, "sage", 2);
        var resend1Jules = TurnIds.ForEditResend(triggerId, "jules", 1);

        TurnIds.ForEditResend(triggerId, "sage", 1).ShouldBe(resend1Sage);
        new[] { t1, regen1, resend1Sage, resend2Sage, resend1Jules }.Distinct().Count().ShouldBe(5);
    }

    [Fact]
    public void pick_latest_on_trigger_prefers_queued_retry_and_skips_superseded_and_outsiders()
    {
        var roomAgents = new HashSet<string>(StringComparer.Ordinal) { "sage", "jules", "milo" };
        var turns = new[]
        {
            // sage: older Failed turn vs never-started Queued retry (StartedAt == null) -> Queued must win!
            new TurnRecord { Id = Guid.NewGuid(), Agent = "sage", Status = TurnStatus.Failed, StartedAt = T0.AddMinutes(5), LastActivityAt = T0.AddMinutes(6) },
            new TurnRecord { Id = Guid.NewGuid(), Agent = "sage", Status = TurnStatus.Queued, StartedAt = null, LastActivityAt = null },
            // jules: newer turn is superseded, older non-superseded Completed must win
            new TurnRecord { Id = Guid.NewGuid(), Agent = "jules", Status = TurnStatus.Completed, StartedAt = T0.AddMinutes(1) },
            new TurnRecord { Id = Guid.NewGuid(), Agent = "jules", Status = TurnStatus.Queued, SupersededAt = T0.AddMinutes(10) },
            // milo: both active non-queued -> newest StartedAt / LastActivityAt wins
            new TurnRecord { Id = Guid.NewGuid(), Agent = "milo", Status = TurnStatus.Failed, StartedAt = T0.AddMinutes(1) },
            new TurnRecord { Id = Guid.NewGuid(), Agent = "milo", Status = TurnStatus.Completed, StartedAt = T0.AddMinutes(2) },
            // outsider: excluded
            new TurnRecord { Id = Guid.NewGuid(), Agent = "other", Status = TurnStatus.Queued },
        };

        var picked = TurnLoader.PickLatestOnTrigger(turns, roomAgents);

        picked.Count.ShouldBe(3);
        picked["sage"].ShouldBe(TurnStatus.Queued);
        picked["jules"].ShouldBe(TurnStatus.Completed);
        picked["milo"].ShouldBe(TurnStatus.Completed);
        picked.ContainsKey("other").ShouldBeFalse();
    }
}
