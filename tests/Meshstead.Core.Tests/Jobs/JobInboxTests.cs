using Meshstead.Jobs;
using Shouldly;

namespace Meshstead.Core.Tests.Jobs;

public class JobInboxTests
{
    private static JobRunRecord Run(string outcome, DateTimeOffset endedAt, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), endedAt.AddMinutes(-1), endedAt.AddSeconds(-30), endedAt, outcome, Guid.NewGuid(), Guid.NewGuid(), null, Guid.NewGuid(), 100, null);

    [Theory]
    [InlineData(JobOutcomes.Posted, true)]
    [InlineData(JobOutcomes.Failed, true)]
    [InlineData(JobOutcomes.OverBudget, true)]
    [InlineData(JobOutcomes.NothingNew, false)]
    [InlineData(JobOutcomes.SkippedBusy, false)]
    public void only_posted_failed_and_over_budget_are_actionable(string outcome, bool expected)
    {
        JobInbox.IsActionable(Run(outcome, DateTimeOffset.UtcNow)).ShouldBe(expected);
    }

    [Fact]
    public void is_unread_respects_mark_all_read_before_and_read_run_ids()
    {
        var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var older = Run(JobOutcomes.Posted, t0);
        var readIndividually = Run(JobOutcomes.Failed, t0.AddMinutes(5));
        var newerUnread = Run(JobOutcomes.Posted, t0.AddMinutes(10));
        var nothingNew = Run(JobOutcomes.NothingNew, t0.AddMinutes(12));

        var state = new JobInboxState
        {
            Id = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            MarkAllReadBefore = t0.AddMinutes(1),
            ReadRunIds = [readIndividually.RunId],
        };

        JobInbox.IsUnread(older, state).ShouldBeFalse();
        JobInbox.IsUnread(readIndividually, state).ShouldBeFalse();
        JobInbox.IsUnread(newerUnread, state).ShouldBeTrue();
        JobInbox.IsUnread(nothingNew, state).ShouldBeFalse();
    }

    [Fact]
    public void excerpt_of_trims_and_truncates_cleanly()
    {
        JobInbox.ExcerptOf("   ").ShouldBeNull();
        JobInbox.ExcerptOf("  Morning brief ready  ").ShouldBe("Morning brief ready");
        var longText = new string('x', 400);
        var excerpt = JobInbox.ExcerptOf(longText, 50);
        excerpt.ShouldNotBeNull();
        excerpt!.Length.ShouldBeLessThanOrEqualTo(50);
        excerpt.ShouldEndWith("…");
    }
}
