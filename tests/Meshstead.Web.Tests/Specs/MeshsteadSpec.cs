using System.Text.Json;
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
/// an HTTP act states the answer it expects (<see cref="WhenRequested"/>), a hand-written absence is claimed only after an act
/// that ran (<see cref="ThenNone"/>), and a list the rule pins is claimed whole (<see cref="ThenExactly"/>).
/// </para>
/// <para>
/// Every claim goes through <see cref="Claim"/> or <see cref="ClaimEqual{T}"/>: inside a recording it is a gathered wrong on the
/// open step, and outside one (a plain test) it throws. Bobcat's own <see cref="SpecAssert"/> records nothing and throws nothing
/// outside a recording, so nothing else in the suite calls it (<c>SpecWiringTests</c>).
/// </para>
/// </summary>
[Collection("meshstead")]
public abstract class MeshsteadSpec(MeshsteadFixture f) : WolverineSpec(f.Host), IAsyncLifetime
{
    protected MeshsteadFixture F { get; } = f;

    public async ValueTask InitializeAsync()
    {
        await F.ResetAsync();
        // A turn calls the model and its tools through several handlers; the 5 s default is too short under load.
        Timeout = TurnTestData.TrackingTimeout;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// An HTTP request as <paramref name="person"/>, through the real endpoint, inside the act's tracked session, which waits for
    /// everything the request set going. The request states the status it <paramref name="answers"/>, and any other status fails
    /// this step, so the spec fails. (Bobcat's own <c>WhenTracked</c> records no refusal: a 403 there is an act that succeeded.)
    /// </summary>
    [When("{description} (answered {answers})")]
    public async Task WhenRequested(string description, Guid person, Action<Scenario> request, int answers)
    {
        Answered = null;
        await WhenTracked(description, async () => Answered = await F.Host.Scenario(s =>
        {
            s.AsPerson(person);
            request(s);
            s.StatusCodeShouldBe(answers);
        }));
        Claim(LastAct.Error is null, $"not answered {answers}: {LastAct.Error?.Message}");
    }

    /// <summary>The answer to the last <see cref="WhenRequested"/>, for a Then that reads its body; null before one, or when it failed.</summary>
    protected IScenarioResult? Answered { get; private set; }

    /// <summary>
    /// Nothing of <paramref name="what"/> was <paramref name="found"/>, after an act that ran and did not fail. A hand-written
    /// absence passes on its own whenever the act threw before it could have caused anything, so the act's success is part of the
    /// claim. (Bobcat's own absence steps, such as <c>ThenNotEmitted</c>, already fail after an act that threw.)
    /// </summary>
    [Then("no {what}")]
    public void ThenNone(string what, IEnumerable<string> found)
    {
        TheActRan();
        var items = found.ToList();
        Claim(items.Count == 0, $"{what}: expected none, found {items.Count}: {Show(items)}");
    }

    /// <summary>
    /// <paramref name="actual"/> is exactly <paramref name="expected"/>: the same items, as many, in the same order. For a list that
    /// is not the act's own events (a tool's answers in a chat, the requests a stand-in received); the act's own events are
    /// Bobcat's <c>ThenEvents</c>. <c>ThenEmitted</c> and <c>ThenCaused</c> only say that some items are among the rest.
    /// </summary>
    [Then("the {what} are exactly the expected ones")]
    public void ThenExactly(string what, IEnumerable<string> actual, params string[] expected)
    {
        var found = actual.ToList();
        var at = Enumerable.Range(0, Math.Max(found.Count, expected.Length))
            .FirstOrDefault(i => i >= found.Count || i >= expected.Length || found[i] != expected[i], -1);
        Claim(at < 0, $"{what}: expected {Show(expected)}, got {Show(found)}; they differ at item {at + 1}");
    }

    /// <summary>A claim: a gathered wrong on the open step inside a recording, an exception outside one.</summary>
    protected static void Claim(bool holds, string because)
    {
        if (ScenarioRecorder.Current is null)
        {
            if (!holds) throw new ClaimFailedException(because);
            return;
        }
        SpecAssert.Fact(holds, because);
    }

    /// <summary>A claim that <paramref name="actual"/> equals <paramref name="expected"/>, shown as a cell named <paramref name="name"/>.</summary>
    protected static void ClaimEqual<T>(string name, T actual, T expected)
    {
        if (ScenarioRecorder.Current is null)
        {
            if (!EqualityComparer<T>.Default.Equals(actual, expected)) throw new ClaimFailedException($"{name}: expected {expected}, got {actual}");
            return;
        }
        SpecAssert.Check<T>(name, actual, expected);
    }

    /// <summary>An act has run in this spec and did not fail.</summary>
    private void TheActRan()
    {
        var act = LastAct;
        if (act is null || ReferenceEquals(act, ActOutcome.None))
            Claim(false, "no act has run, so an absence proves nothing");
        else if (act.Error is { } e)
            Claim(false, $"the act failed, so an absence proves nothing: {e.GetType().Name}: {e.Message}");
    }

    private static string Show(IEnumerable<string> items) => JsonSerializer.Serialize(items);
}

/// <summary>A claim of a <see cref="MeshsteadSpec"/> that failed outside a recording, where there is no step to record it on.</summary>
public sealed class ClaimFailedException(string message) : Exception(message);
