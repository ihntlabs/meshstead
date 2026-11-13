using JasperFx;
using Marten;
using Meshstead.Orgs;
using Meshstead.Web.Lifecycle;

namespace Meshstead.Web.Tests.Rooms;

/// <summary>
/// Who hears a delete that was asked for again, when it may send its erase again, and which failed commits are a lost race. Plain
/// functions: no host.
/// </summary>
public class DeletionAnswerTests
{
    private static Person Caller(Guid org, OrgRole role = OrgRole.Member) => new() { Id = Guid.NewGuid(), OrgId = org, Role = role };

    [Fact]
    public void may_hear_is_the_asker_or_an_admin_of_that_org()
    {
        var org = Guid.NewGuid();
        var asker = Caller(org);

        DeletionAnswer.MayHear(asker, asker.Id, org).ShouldBeTrue("the person who asked");
        DeletionAnswer.MayHear(Caller(org, OrgRole.Admin), asker.Id, org).ShouldBeTrue("an admin of the record's org");
        DeletionAnswer.MayHear(Caller(org), asker.Id, org).ShouldBeFalse("another member, even of the same org");
        DeletionAnswer.MayHear(Caller(Guid.NewGuid(), OrgRole.Admin), asker.Id, org).ShouldBeFalse("another org's admin");
    }

    [Fact]
    public void a_lost_race_is_only_a_conflict()
    {
        var conflict = new ConcurrencyException("lost", null);
        var exists = new DocumentAlreadyExistsException(new InvalidOperationException("taken"), typeof(string), "id");

        DeletionAnswer.IsLostRace(conflict).ShouldBeTrue();
        DeletionAnswer.IsLostRace(exists).ShouldBeTrue();
        DeletionAnswer.IsLostRace(new AggregateException(conflict, exists)).ShouldBeTrue("only conflicts, however many");
        DeletionAnswer.IsLostRace(new InvalidOperationException("the store refused")).ShouldBeFalse();
        DeletionAnswer.IsLostRace(new AggregateException(conflict, new InvalidOperationException("the store refused"))).ShouldBeFalse("a mixed one");
        DeletionAnswer.IsLostRace(new InvalidOperationException("outer", conflict)).ShouldBeFalse("wrapped, not one itself");
    }

    [Fact]
    public void the_retry_budget_is_every_wait_of_the_erases_retries()
    {
        DeletionAnswer.ResendAfter.ShouldBe(TimeSpan.FromTicks(WorkspaceRemoval.Retries.Sum(w => w.Ticks)));
        DeletionAnswer.ResendAfter.ShouldBe(TimeSpan.FromHours(24) + TimeSpan.FromMinutes(11));
    }

    [Fact]
    public void an_unfinished_erase_is_sent_again_only_once_its_last_send_is_more_than_the_budget_ago()
    {
        var budget = DeletionAnswer.ResendAfter;
        var asked = new DateTimeOffset(2026, 11, 13, 9, 0, 0, TimeSpan.Zero);
        var tick = TimeSpan.FromTicks(1);

        DeletionAnswer.MayResend(asked, null, asked.AddMinutes(5)).ShouldBeFalse("just after the first ask");
        DeletionAnswer.MayResend(asked, null, asked + budget).ShouldBeFalse("at the end of the budget, not yet");
        DeletionAnswer.MayResend(asked, null, asked + budget + tick).ShouldBeTrue("past it");

        // Once it has been sent again, the budget runs from that send, not from the first ask.
        var resent = asked + budget + TimeSpan.FromHours(3);
        DeletionAnswer.MayResend(asked, resent, resent + tick).ShouldBeFalse("just after a re-send, although the first ask is long past");
        DeletionAnswer.MayResend(asked, resent, resent + budget).ShouldBeFalse("at the end of the budget from the re-send");
        DeletionAnswer.MayResend(asked, resent, resent + budget + tick).ShouldBeTrue("past it: a rate limit, not a cap");
    }
}
