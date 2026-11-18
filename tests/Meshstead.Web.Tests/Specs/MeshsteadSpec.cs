using Bobcat;
using Wolverine.Bobcat;

namespace Meshstead.Web.Tests.Specs;

/// <summary>
/// The base of a Bobcat specification in this suite (docs/testing.md): the same host and Postgres as every other test (the
/// <c>meshstead</c> collection), reset before each spec by <see cref="MeshsteadFixture.ResetAsync"/> (Bobcat's own reset wipes
/// only the Marten store; the fixture's also settles held work, disarms the gates, resets the fakes and truncates the EF tables).
/// Acts go through the real endpoints and handlers inside a Wolverine tracked session; nothing here is a mock of Wolverine.
/// <para>
/// The three steps below exist because of traps in Bobcat 1.0.3 (docs/testing.md, "Traps"), and a reviewer checks they are used:
/// an HTTP act states the answer it expects (<see cref="WhenRequested"/>), an absence is claimed only after an act that ran
/// (<see cref="ThenNone"/>), and a list the rule pins is claimed whole (<see cref="ThenExactly"/>).
/// </para>
/// </summary>
[Collection("meshstead")]
public abstract class MeshsteadSpec(MeshsteadFixture f) : WolverineSpec(f.Host), IAsyncLifetime
{
    protected MeshsteadFixture F { get; } = f;

    /// <summary>What the last <see cref="WhenRequested"/> was answered, or null when it failed (a wrong status included).</summary>
    public HttpAnswer? Answer { get; private set; }

    public sealed record HttpAnswer(int Status, string Body);

    public async ValueTask InitializeAsync()
    {
        await F.ResetAsync();
        // A turn calls the model and its tools through several handlers; the 5 s default is too short under load.
        Timeout = TurnTestData.TrackingTimeout;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// An HTTP request as <paramref name="person"/>, through the real endpoint, inside the act's tracked session, which waits for
    /// everything the request set going. The request states the status it <paramref name="answers"/>: any other status fails the
    /// act (Alba throws inside it, and the act records the failure), so a refused request can never pass for a successful one.
    /// Bobcat's own <c>WhenTracked</c> records no refusal: a 403 there is an act that succeeded.
    /// </summary>
    [When("{description} (answered {answers})")]
    public Task WhenRequested(string description, Guid person, Action<Scenario> request, int answers)
    {
        Answer = null;
        return WhenTracked(description, async () =>
        {
            var r = await F.Host.Scenario(s =>
            {
                s.AsPerson(person);
                request(s);
                s.StatusCodeShouldBe(answers);
            });
            Answer = new HttpAnswer(r.Context.Response.StatusCode, await r.ReadAsTextAsync());
        });
    }

    /// <summary>
    /// Nothing of <paramref name="what"/> was <paramref name="found"/>, after an act that ran and did not fail. An absence passes
    /// on its own whenever the act threw before it could have caused anything, so the act's success is part of the claim.
    /// Returns the verdict (a step's <c>bool</c> is its verdict), which is also what a plain test reads: outside a recording,
    /// <see cref="SpecAssert"/> records nothing and throws nothing.
    /// </summary>
    [Then("no {what}")]
    public bool ThenNone(string what, IEnumerable<string> found)
    {
        var ran = TheActRan();
        var items = found.ToList();
        return SpecAssert.Fact(items.Count == 0, $"{what}: expected none, found {items.Count}: {string.Join(" | ", items)}") && ran;
    }

    /// <summary>
    /// <paramref name="actual"/> is exactly <paramref name="expected"/>: the same items, as many, in the same order. Bobcat's
    /// <c>ThenEmitted</c> and <c>ThenCaused</c> only say that some items are among the rest; a rule that pins a list says it here.
    /// Returns the verdict, as <see cref="ThenNone"/> does.
    /// </summary>
    [Then("the {what} are exactly the expected ones")]
    public bool ThenExactly(string what, IEnumerable<string> actual, params string[] expected) =>
        SpecAssert.Check<string>(what, string.Join(" | ", actual), string.Join(" | ", expected));

    /// <summary>An act has run in this spec and did not fail.</summary>
    private bool TheActRan()
    {
        var act = LastAct;
        if (act is null || ReferenceEquals(act, ActOutcome.None))
            return SpecAssert.Fact(false, "no act has run, so an absence proves nothing");
        if (act.Error is { } e)
            return SpecAssert.Fact(false, $"the act failed, so an absence proves nothing: {e.GetType().Name}: {e.Message}");
        return true;
    }
}
