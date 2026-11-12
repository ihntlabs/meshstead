using Meshstead.Rooms;

namespace Meshstead.Core.Tests;

/// <summary>A standing rule's identity and its snapshot (Task 19).</summary>
public class StandingApprovalRuleTests
{
    private static readonly Guid Jeff = Guid.Parse("8f0a6a64-0c39-4a8e-9d55-3c0b1c1e6a01");
    private static readonly Guid Amanda = Guid.Parse("1b9e3d1c-5f0e-4b8a-a7a2-7d2c4e9f0b02");

    [Fact]
    public void the_id_is_stable_and_differs_by_owner_tool_target_and_key()
    {
        var target = $"person:{Jeff}";
        var id = StandingApprovals.IdFor(Jeff, "web_fetch", target, "composed-urls:host:a.example");
        StandingApprovals.IdFor(Jeff, "web_fetch", target, "composed-urls:host:a.example").ShouldBe(id);
        id.ToString()[14].ShouldBe('8', "version 8, shaped as turn ids are");

        Guid[] others =
        [
            StandingApprovals.IdFor(Amanda, "web_fetch", target, "composed-urls:host:a.example"),
            StandingApprovals.IdFor(Jeff, "list_add", target, "composed-urls:host:a.example"),
            StandingApprovals.IdFor(Jeff, "web_fetch", $"room:{Amanda}", "composed-urls:host:a.example"),
            StandingApprovals.IdFor(Jeff, "web_fetch", target, "composed-urls:host:b.example"),
        ];
        others.ShouldNotContain(id);
        others.Distinct().Count().ShouldBe(4);
    }

    [Fact]
    public void the_id_is_the_hash_of_its_parts()
    {
        // Pinned to a literal, since a stored rule's stream id must never change: SHA-256 of
        // meshstead:standing:{len}:{owner:N}{len}:{tool}{len}:{target}{len}:{key}, shaped as TurnIds.ForTrigger shapes its ids.
        StandingApprovals.IdFor(Jeff, "terminal", $"person:{Jeff}", "danger:delete-all")
            .ShouldBe(Guid.Parse("6fe914e6-2c10-8dc9-a2a1-bef19cba40c6"));
    }

    [Fact]
    public void parts_that_would_run_together_name_different_rules()
    {
        // Joined on ':' these two spell the same string; their parts are not the same.
        StandingApprovals.IdFor(Jeff, "web_fetch", "person:x", "k")
            .ShouldNotBe(StandingApprovals.IdFor(Jeff, "web_fetch:person", "x", "k"));
        StandingApprovals.IdFor(Jeff, "list_add", $"room:{Amanda}", "list:1:2")
            .ShouldNotBe(StandingApprovals.IdFor(Jeff, "list_add", $"room:{Amanda}:list", "1:2"));
    }

    [Fact]
    public void a_rule_created_again_after_a_revoke_is_active_with_the_new_date()
    {
        var first = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var revokedAt = first.AddDays(2);
        var again = first.AddDays(9);
        var id = StandingApprovals.IdFor(Jeff, "web_fetch", $"person:{Jeff}", "composed-urls:host:a.example");
        StandingApprovalCreated Created(DateTimeOffset at) => new(id, Guid.NewGuid(), Jeff, "web_fetch", $"person:{Jeff}",
            "composed-urls:host:a.example", "Fetch addresses the agent writes itself on a.example", Guid.NewGuid(), Guid.NewGuid(), "c1", at, Guid.NewGuid());

        var rule = StandingApprovalRule.Create(Created(first));
        (rule.Id, rule.Owner, rule.Active, rule.CreatedAt).ShouldBe((id, Jeff, true, first));

        rule.Apply(new StandingApprovalRevoked(id, Amanda, revokedAt));
        (rule.Active, rule.RevokedAt, rule.RevokedBy).ShouldBe((false, (DateTimeOffset?)revokedAt, (Guid?)Amanda));
        rule.Covers(Jeff, "web_fetch", $"person:{Jeff}", "composed-urls:host:a.example").ShouldBeFalse();

        rule.Apply(Created(again));
        (rule.Active, rule.CreatedAt, rule.RevokedAt, rule.RevokedBy).ShouldBe((true, again, (DateTimeOffset?)null, (Guid?)null));
        rule.Covers(Jeff, "web_fetch", $"person:{Jeff}", "composed-urls:host:a.example").ShouldBeTrue();
        rule.Covers(Amanda, "web_fetch", $"person:{Jeff}", "composed-urls:host:a.example").ShouldBeFalse();
    }

    [Fact]
    public void a_rule_covers_only_its_own_owner_tool_target_and_key()
    {
        var target = $"person:{Jeff}";
        var rule = StandingApprovalRule.Create(new StandingApprovalCreated(Guid.NewGuid(), Guid.NewGuid(), Jeff, "terminal", target,
            "danger:reset-hard", "label", Guid.NewGuid(), Guid.NewGuid(), "c1", DateTimeOffset.UnixEpoch, Guid.NewGuid()));

        rule.Covers(Jeff, "terminal", target, "danger:reset-hard").ShouldBeTrue("the control");
        // One part different at a time, so each check can fail on its own.
        rule.Covers(Amanda, "terminal", target, "danger:reset-hard").ShouldBeFalse("another owner");
        rule.Covers(Jeff, "execute_code", target, "danger:reset-hard").ShouldBeFalse("another tool");
        rule.Covers(Jeff, "terminal", $"room:{Amanda}", "danger:reset-hard").ShouldBeFalse("another target: another workspace");
        rule.Covers(Jeff, "terminal", target, "danger:delete-all").ShouldBeFalse("another key");
    }

    [Fact]
    public void a_rule_made_again_gets_its_new_handle()
    {
        var id = StandingApprovals.IdFor(Jeff, "terminal", $"person:{Jeff}", "danger:clean");
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        StandingApprovalCreated Created(Guid handle) => new(id, Guid.NewGuid(), Jeff, "terminal", $"person:{Jeff}", "danger:clean", "label",
            Guid.NewGuid(), Guid.NewGuid(), "c1", DateTimeOffset.UnixEpoch, handle);

        var rule = StandingApprovalRule.Create(Created(first));
        (rule.Id, rule.Handle).ShouldBe((id, first));
        rule.Apply(new StandingApprovalRevoked(id, Amanda, DateTimeOffset.UnixEpoch.AddDays(1)));
        rule.Handle.ShouldBe(first, "a revoke keeps the handle it was shown under");

        rule.Apply(Created(second));
        (rule.Id, rule.Handle).ShouldBe((id, second));
    }
}
