namespace Meshstead.Web.Tests.Specs;

/// <summary>
/// The steps <see cref="MeshsteadSpec"/> adds against Bobcat's traps (docs/testing.md, "Traps"), each shown failing on the case it
/// exists for, next to the trap itself. Plain xUnit tests, not specifications, so they read each step's verdict (its <c>bool</c>):
/// outside a recording, Bobcat's <c>SpecAssert</c> records nothing and throws nothing, while Bobcat's own vocabulary throws on its
/// first wrong. That a failed verdict also fails a recorded specification is shown by the exemplars' mutations (the
/// implementer report). The probe is a <see cref="MeshsteadSpec"/> with no specs of its own.
/// </summary>
[Collection("meshstead")]
public class SpecHelperTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// Trap: an absence passes when the act threw before it could have caused anything. <see cref="MeshsteadSpec.ThenNone"/> fails
    /// then, and before any act; after an act that ran it passes on nothing and fails on something.
    /// </summary>
    [Fact]
    public async Task an_absence_is_refused_after_an_act_that_failed_and_before_any_act()
    {
        var probe = new SpecProbe(f);

        probe.ThenNone("search requests", []).ShouldBeFalse("no act has run");

        await probe.WhenTracked("an act that breaks before it sends anything", () => throw new InvalidOperationException("the act broke"));
        probe.LastAct.Error.ShouldNotBeNull("control: the act's failure was captured, not thrown");
        probe.ThenNone("search requests", []).ShouldBeFalse("the act failed");

        await probe.WhenTracked("an act that runs and sends nothing", () => Task.CompletedTask);
        probe.ThenNone("search requests", []).ShouldBeTrue("control: an act that ran, and nothing was found");
        probe.ThenNone("search requests", ["https://search.example/?q=x"]).ShouldBeFalse("something was found");
    }

    /// <summary>
    /// Trap: Bobcat's <c>WhenTracked</c> over Alba records no refusal, so a 403 is an act that succeeded. A request through
    /// <see cref="MeshsteadSpec.WhenRequested"/> states its answer, and any other answer fails the act, so the act's success and
    /// every absence after it are refused.
    /// </summary>
    [Fact]
    public async Task a_request_answered_otherwise_than_it_states_fails_its_act()
    {
        var w = await f.SkillWorldAsync();
        var probe = new SpecProbe(f);

        // The trap: a member's read of the admin's list is refused (403), and the act still succeeds.
        await probe.WhenTracked("a member reads the admin's job list", async () =>
            await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Get.Url("/api/admin/jobs"); s.IgnoreStatusCode(); }));
        probe.LastAct.Error.ShouldBeNull("the 403 is not recorded as a failure");
        probe.ThenTheActSucceeded();
        probe.ThenNone("rows", []).ShouldBeTrue("an absence after the refused request passes");

        await probe.WhenRequested("a member reads the admin's job list", w.MemberA, s => s.Get.Url("/api/admin/jobs"), answers: 200);
        probe.LastAct.Error.ShouldNotBeNull("a 403 where 200 was stated fails the act");
        probe.Answer.ShouldBeNull();
        Should.Throw<Exception>(() => probe.ThenTheActSucceeded());
        probe.ThenNone("rows", []).ShouldBeFalse("the act failed");

        // Control: the answer it states.
        await probe.WhenRequested("a member reads the admin's job list", w.MemberA, s => s.Get.Url("/api/admin/jobs"), answers: 403);
        probe.ThenTheActSucceeded();
        probe.Answer.ShouldNotBeNull().Status.ShouldBe(403);
        probe.ThenNone("rows", []).ShouldBeTrue();
    }

    /// <summary>
    /// Trap: <c>ThenEmitted</c> and <c>ThenCaused</c> only say that some items are among the rest. <see cref="MeshsteadSpec.ThenExactly"/>
    /// fails on an extra item, a missing one and a reordered list, and passes on the same list.
    /// </summary>
    [Fact]
    public void exactly_refuses_an_extra_a_missing_and_a_reordered_item()
    {
        var probe = new SpecProbe(f);

        probe.ThenExactly("answers", ["c1 Failed", "c2 Succeeded"], "c1 Failed", "c2 Succeeded").ShouldBeTrue("control: the same list");
        probe.ThenExactly("answers", ["c1 Failed", "c2 Succeeded"], "c1 Failed").ShouldBeFalse("an extra item");
        probe.ThenExactly("answers", ["c1 Failed"], "c1 Failed", "c2 Succeeded").ShouldBeFalse("a missing item");
        probe.ThenExactly("answers", ["c2 Succeeded", "c1 Failed"], "c1 Failed", "c2 Succeeded").ShouldBeFalse("another order");
        probe.ThenExactly("answers", [], "c1 Failed").ShouldBeFalse("nothing at all");
    }
}

/// <summary>A <see cref="MeshsteadSpec"/> to drive its steps from a plain test. Reset by the test, not by itself.</summary>
public sealed class SpecProbe : MeshsteadSpec
{
    public SpecProbe(MeshsteadFixture f) : base(f) => Timeout = TurnTestData.TrackingTimeout;
}
