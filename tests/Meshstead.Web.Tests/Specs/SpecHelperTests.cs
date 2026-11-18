namespace Meshstead.Web.Tests.Specs;

/// <summary>
/// The steps <see cref="MeshsteadSpec"/> adds against Bobcat's traps (docs/testing.md, "Traps"), each shown failing on the case it
/// exists for, next to the trap itself. Plain xUnit tests, not specifications: outside a recording the steps throw on a wrong
/// claim, as Bobcat's own vocabulary does, so a plain test that uses them cannot pass a wrong claim either. The probe is a
/// <see cref="MeshsteadSpec"/> with no specs of its own.
/// </summary>
[Collection("meshstead")]
public class SpecHelperTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// Trap: a hand-written absence passes when the act threw before it could have caused anything. <see cref="MeshsteadSpec.ThenNone"/>
    /// fails then, and before any act; after an act that ran it passes on nothing and fails on something.
    /// </summary>
    [Fact]
    public async Task an_absence_is_refused_after_an_act_that_failed_and_before_any_act()
    {
        var probe = new SpecProbe(f);

        Should.Throw<ClaimFailedException>(() => probe.ThenNone("search requests", [])).Message.ShouldContain("no act has run");

        await probe.WhenTracked("an act that breaks before it sends anything", () => throw new InvalidOperationException("the act broke"));
        probe.LastAct.Error.ShouldNotBeNull("control: the act's failure was captured, not thrown");
        Should.Throw<ClaimFailedException>(() => probe.ThenNone("search requests", [])).Message.ShouldContain("the act broke");

        await probe.WhenTracked("an act that runs and sends nothing", () => Task.CompletedTask);
        probe.ThenNone("search requests", []);
        Should.Throw<ClaimFailedException>(() => probe.ThenNone("search requests", ["https://search.example/?q=x"]))
            .Message.ShouldContain("https://search.example/?q=x");
    }

    /// <summary>
    /// Trap: Bobcat's <c>WhenTracked</c> over Alba records no refusal, so a 403 is an act that succeeded. A request through
    /// <see cref="MeshsteadSpec.WhenRequested"/> states its answer, and any other answer fails that step itself: no later step has
    /// to read the act for the spec to fail.
    /// </summary>
    [Fact]
    public async Task a_request_answered_otherwise_than_it_states_fails_its_own_step()
    {
        var w = await f.SkillWorldAsync();
        await f.InsertJobsAsync(JobTestData.Weekly(w));
        var probe = new SpecProbe(f);

        // The trap: a member's read of the admin's list is refused (403), and the act still succeeds.
        await probe.WhenTracked("a member reads the admin's job list", async () =>
            await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Get.Url("/api/admin/jobs"); s.IgnoreStatusCode(); }));
        probe.LastAct.Error.ShouldBeNull("the 403 is not recorded as a failure");
        probe.ThenTheActSucceeded();

        // The step: stated 200, answered 403.
        var wrong = await Should.ThrowAsync<ClaimFailedException>(() =>
            probe.WhenRequested("a member reads the admin's job list", w.MemberA, s => s.Get.Url("/api/admin/jobs"), answers: 200));
        wrong.Message.ShouldContain("not answered 200");
        wrong.Message.ShouldContain("403");

        // Control: the answer it states.
        await probe.WhenRequested("a member reads the admin's job list", w.MemberA, s => s.Get.Url("/api/admin/jobs"), answers: 403);
        probe.ThenTheActSucceeded();
    }

    /// <summary>
    /// Trap: <c>ThenEmitted</c> and <c>ThenCaused</c> only say that some items are among the rest. <see cref="MeshsteadSpec.ThenExactly"/>
    /// fails on an extra item, a missing one, a reordered list and a list that would join into the same text, and passes on the
    /// same list.
    /// </summary>
    [Fact]
    public void exactly_refuses_an_extra_a_missing_a_reordered_and_a_differently_split_item()
    {
        var probe = new SpecProbe(f);

        probe.ThenExactly("answers", ["c1 Failed", "c2 Succeeded"], "c1 Failed", "c2 Succeeded");
        Should.Throw<ClaimFailedException>(() => probe.ThenExactly("answers", ["c1 Failed", "c2 Succeeded"], "c1 Failed"));
        Should.Throw<ClaimFailedException>(() => probe.ThenExactly("answers", ["c1 Failed"], "c1 Failed", "c2 Succeeded"));
        Should.Throw<ClaimFailedException>(() => probe.ThenExactly("answers", ["c2 Succeeded", "c1 Failed"], "c1 Failed", "c2 Succeeded"));
        Should.Throw<ClaimFailedException>(() => probe.ThenExactly("answers", [], "c1 Failed"));
        Should.Throw<ClaimFailedException>(() => probe.ThenExactly("answers", ["a | b"], "a", "b"));
    }

    /// <summary>
    /// Trap: outside a recording, Bobcat's <c>SpecAssert</c> records nothing and throws nothing, so a plain test whose claims go
    /// through it passes whatever it claims. The base's claims throw there, whether or not anything reads them.
    /// </summary>
    [Fact]
    public void a_wrong_claim_in_a_plain_test_throws()
    {
        var probe = new SpecProbe(f);

        Should.Throw<ClaimFailedException>(() => probe.ThenExactly("answers", ["c1 Succeeded"], "c1 Failed"));
        Should.Throw<ClaimFailedException>(() => SpecProbe.Equal("search requests", 3, 0)).Message.ShouldContain("expected 0, got 3");
        SpecProbe.Equal("search requests", 0, 0);
    }
}

/// <summary>A <see cref="MeshsteadSpec"/> to drive its steps from a plain test. Reset by the test, not by itself.</summary>
public sealed class SpecProbe : MeshsteadSpec
{
    public SpecProbe(MeshsteadFixture f) : base(f) => Timeout = TurnTestData.TrackingTimeout;

    /// <summary><see cref="MeshsteadSpec.ClaimEqual{T}"/>, for a plain test.</summary>
    public static void Equal<T>(string name, T actual, T expected) => ClaimEqual(name, actual, expected);
}
