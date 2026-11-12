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
        // Each part length-prefixed, so no two sets of parts spell the same string. SHA-256 of
        // meshstead:standing:{len}:{owner:N}{len}:{tool}{len}:{target}{len}:{key}, shaped as TurnIds.ForTrigger shapes its ids.
        static string Part(string p) => $"{p.Length}:{p}";
        var target = $"person:{Jeff}";
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            "meshstead:standing:" + Part(Jeff.ToString("N")) + Part("terminal") + Part(target) + Part("danger:delete-all")));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        StandingApprovals.IdFor(Jeff, "terminal", target, "danger:delete-all").ShouldBe(new Guid(bytes));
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
            "composed-urls:host:a.example", "Fetch addresses the agent writes itself on a.example", Guid.NewGuid(), Guid.NewGuid(), "c1", at);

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
            "danger:reset-hard", "label", Guid.NewGuid(), Guid.NewGuid(), "c1", DateTimeOffset.UnixEpoch));

        rule.Covers(Jeff, "terminal", target, "danger:reset-hard").ShouldBeTrue("the control");
        // One part different at a time, so each check can fail on its own.
        rule.Covers(Amanda, "terminal", target, "danger:reset-hard").ShouldBeFalse("another owner");
        rule.Covers(Jeff, "execute_code", target, "danger:reset-hard").ShouldBeFalse("another tool");
        rule.Covers(Jeff, "terminal", $"room:{Amanda}", "danger:reset-hard").ShouldBeFalse("another target: another workspace");
        rule.Covers(Jeff, "terminal", target, "danger:delete-all").ShouldBeFalse("another key");
    }
}
