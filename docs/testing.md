# Testing

Meshstead's .NET tests are xUnit v3 tests on Microsoft.Testing.Platform. The Web tests (`tests/Meshstead.Web.Tests`) start
the real host once per run with Alba, against a real Postgres (Testcontainers, or `MESHSTEAD_TEST_PG`), and every test goes
through the real endpoints, the real Wolverine handlers and the real Marten store. The only stand-ins are at the edges: the
model (`FakeChatClient`), the search service (`TestSearch`), the web (`TestWebFetch`), the sandbox (`FakeSandbox`) and the
clock (`TestClock`). Nothing stands in for Wolverine or Marten.

A test that states a rule is written as a **specification**: a test that reads as Given / When / Then and is named by the
behaviour it proves, rendered by [Bobcat](https://wolverinefx.net/guide/testing-with-bobcat). A Bobcat spec is still an ordinary xUnit
test in the same project, on the same fixture, run by the same `dotnet test`.

## Spec or plain fact

| Write a Bobcat spec when | Keep a plain xUnit `[Fact]` when |
|---|---|
| it states a business rule: who may do what, what an answer holds, what is stored, what is sent | it pins a mechanism with no rule a reader would say aloud: a parser's edge, a wire name, a route count, a registration |
| it goes through an endpoint or a handler | it is a unit test in `Meshstead.Core.Tests` of a pure function |
| a reviewer should be able to read the rule without reading the code | it is a guard over the test suite itself (`SpecWiringTests`) |

New tests that state a rule are written as specs; an existing test becomes a spec only when it is changed for a behaviour
reason; existing tests are not decorated.

## The shape

```csharp
[BobcatFeature("A web search")]
public class WebSearchSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    [BobcatSpec]
    public async Task an_org_with_no_search_setting_of_its_own_cannot_search_with_another_orgs()
    {
        // Given an org with no search setting, whose agent may search
        await AnOrgWhoseAgentMaySearch();
        // And another org that searches with Brave under a key of its own, whose service answers
        await AnotherOrgSearchesWithAKeyOfItsOwn();
        F.Search.Serve(TestSearch.BraveFixture);
        TheAgentWillSearchFor(Query);

        // When the admin asks the agent in their private chat
        await TheAdminAsksInTheirPrivateChat("Find me some deals.");

        // Then the search says it is not set up, and nothing was sent anywhere
        await TheSearchAnswers($"c1 Failed: {NotSetUp}");
        NoRequestReachedASearchService();
    }
}
```

- **A class is a feature.** `[BobcatFeature("…")]` names the situation; the class derives from `MeshsteadSpec`, which puts
  it in the `meshstead` collection and resets the fixture before each spec.
- **A method is one rule.** `[BobcatSpec]` (or `[BobcatTheory]` with a `[BobcatExamples]` pipe table, one row per example, when one rule has
  several examples). A rule with two outcomes is two specs: the exemplar above and its sibling
  `an_org_with_its_own_search_setting_searches_its_own_service_and_never_with_another_orgs_key` were one two-row theory.
- **The name states the behaviour**: a subject and a verb in the present tense, the precondition that matters, and a refusal
  read as the refusal (*cannot*, *is not … again*, *is refused*). No *test*, *should*, *verify*, `when_` or `then_`.
- **Given / When / Then are marker comments** (`// Given …`, `// When …`, `// Then …`, `// And …`); the step helpers called
  under each nest beneath it in the rendered spec. Act once: the last act is what every `Then` judges.
- **Step helpers are named after the business fact**, not the mechanism: `[Given("another org searches with Brave under a
  key of its own")]`, not "insert a SearchSetting". They are `public` (Bobcat's interceptor cannot reach a `protected` or
  `private` helper, BOBCAT039). Mechanics with no rule in them (loading a document, reading a stream) stay private.
- **Claims go through `MeshsteadSpec`**: its steps, or `Claim(holds, because)` and `ClaimEqual(name, actual, expected)` in a
  step helper. Inside a recording a wrong is gathered on its step, so a red spec reports every disagreement; outside one it
  throws. Bobcat's `SpecAssert` is not called directly: outside a recording it records nothing and throws nothing. A claim
  belongs in a step helper: one made in the test body, outside every step, still fails the test, but the rendered spec shows
  `OK` for it. A Shouldly call in a step helper still works (it throws and ends the spec), but reports only the first wrong.

## Through the real endpoint and the real store

`MeshsteadSpec` (in `tests/Meshstead.Web.Tests/Specs/`) is a `WolverineSpec` from WolverineFx.Bobcat over the fixture's
`IAlbaHost`. Its acts run inside a Wolverine tracked session, which waits for everything the act set going (cascaded
messages, tool calls, the turn's steps).

- **An HTTP act is `WhenRequested(description, person, request, answers: 202)`**: an Alba scenario as that person through
  the real route. Any other status fails the When step itself, so the spec fails whatever its Thens read. WolverineFx.Bobcat.Http (`WhenPosted`, `WhenPut`, …)
  is not used: it needs Alba 9, a release candidate, and the suite is on Alba 8.5.3.
- **A message act is `WhenReceived(message)`** (Bobcat's): the message goes through Wolverine as the app would send it.
- **A Given arranges state the act starts from**, through the same code a person would use where that is cheap (the
  fixture's `FamilyAsync`, `SkillWorldAsync`) or by storing the document directly where that is the state (a search
  setting). It never calls the handler under test.
- **A Then reads the real outcome**: the chat's own event stream, the stored document, the requests the search stand-in
  received. Never a mock of Wolverine, a handler or a session.

## A spec must be able to fail

Tests are proportionate (owner, 2026-11-24): one or two cases per rule, for what could really break. A spec that guards secrets,
privacy, authorization, persistence or concurrency is seen red before it counts:

- Break the rule it names in a scratch copy, see the spec fail, restore it. The rendered spec in the failure output shows which step
  failed and why. For other specs, trying one or two is enough; a weak one is tightened or deleted, not joined by more.
- Rendering is not evidence. A spec that renders every step green has proved nothing until it has been seen red.
- A data-driven spec is red on the rows the mutation breaks: the outside-mark theory is red on the succeeded row alone when
  `web_search` stops declaring outside content, and on the service-down row alone when the handler marks a failed result
  as well.

## Traps (Bobcat 1.0.3, WolverineFx.Bobcat 6.64.0)

Each trap below passes a spec that should fail, or breaks the build. Each has a step or a guard in the suite, with a test
that shows it failing on the case it exists for (`SpecHelperTests`, `SpecWiringTests`).

| Trap | What goes wrong | Mitigation |
|---|---|---|
| A hand-written absence passes when the act threw | "no request was sent" (a stand-in's list is empty) is true of an act that failed before it could send. Bobcat's own absence steps (`ThenNotEmitted`, `ThenNoEvents`) do fail after an act that threw | `ThenNone(what, found)`: fails unless an act ran and did not fail. Every hand-written absence in a spec goes through it |
| `WhenTracked` records no refusal | over Alba, a 403 or a 400 is an act that **succeeded**: `ThenTheActSucceeded`, Bobcat's absence steps and every hand-written absence after it pass | `WhenRequested(…, answers: n)`: any other status fails that When step. A spec never acts over HTTP with `WhenTracked` directly |
| `ThenEmitted` and `ThenCaused` are only "contains" | they pass while the handler emits more, or the same thing twice | for the act's own events, Bobcat's `ThenEvents(…)`: exactly these, in order. For cascaded events (which `ThenEvents` reads as missing) and for lists that are not events (a chat's tool answers, a stand-in's requests), `ThenExactly(what, actual, expected…)`: the same items, as many, in order |
| `SpecAssert` is silent outside a recording | a plain test, or a class that is never recorded, passes whatever its `SpecAssert` claims say | `MeshsteadSpec`'s claims throw outside a recording; `SpecWiringTests.nothing_but_the_spec_base_calls_spec_assert` |
| A missing generator gives an empty spec that passes | without `Bobcat.Generators` nothing is intercepted: no steps render and passing checks record nothing | `SpecWiringTests.every_specification_in_the_suite_has_steps_to_render`: every test of every feature class has steps the generator registered |
| A spec class that is not a feature renders nothing | a `[Fact]` on `MeshsteadSpec` without `[BobcatFeature]` is never recorded | `SpecWiringTests.every_class_of_specs_is_a_feature` |
| Projected assertions break the build, then the host | `BobcatProjectAssertions` (Shouldly calls rendered as steps) fails with CS9159 on nullable Shouldly parameters (`ShouldBeEmpty`, `ShouldHaveSingleItem`, `ShouldStartWith`); with the warning suppressed, the generated interceptor recurses until the test host overflows its stack | the property stays off; claims go through `MeshsteadSpec` |

Two more from Bobcat's own documentation, which the suite does not hit today: an act whose message is only **scheduled**
runs no handler (WolverineFx.Bobcat's only-scheduled guard fails the absence steps; run it with
`WhenScheduledMessagesAreExecuted`), and an un-awaited `Task` step runs unobserved (BOBCAT043, an error under
`TreatWarningsAsErrors`).

## Reviewer checklist for specs

A reviewer of a spec checks, besides everything a test is checked for:

1. **The name states the behaviour** and the method proves one rule; a feature class names the situation.
2. **It goes through the real endpoint** (`WhenRequested`) or the real message (`WhenReceived`), and reads the real store or
   stream. No mock of Wolverine, a handler or a session; no `WhenTracked` over HTTP.
3. **Every HTTP act states its answer** (`answers:`), and the answer is the one the rule expects.
4. **Every hand-written absence goes through `ThenNone`**, after the act; a bare `ShouldBeEmpty` or `Count == 0` is a finding.
5. **No "contains" claim stands for a list the rule pins**: `ThenEmitted`, `ThenCaused` and `ShouldContain` are paired with
   `ThenEvents` (the act's own events) or `ThenExactly` (anything else), or replaced by them.
6. **The class is a `[BobcatFeature]`**, each spec renders steps, and claims go through `MeshsteadSpec`, never `SpecAssert`
   directly (`SpecWiringTests` is green).
7. **A spec on secrets, privacy, authorization, persistence or concurrency was seen red** when its rule was broken.
8. **Given / When / Then read as the rule**, in the order the code runs, and no comment that is prose starts with a marker
   word (`Given`, `When`, `Then`, `And`, `But`), which would turn it into a step.
9. **A theory's rows each say what they arrange and what they expect**, as a `[BobcatExamples]` table whose columns name
   the parameters (`setUp`, `requests`), so no row can pass by testing nothing.

## Wiring

- `Directory.Packages.props` pins `Bobcat`, `Bobcat.Xunit` and `Bobcat.Generators` at **1.0.3**, and `WolverineFx.Bobcat` at
  `$(WolverineVersion)` (6.64.0), with the other WolverineFx packages. Not `WolverineFx.Bobcat.Http` (Alba 9 only).
- `tests/Meshstead.Web.Tests` references all four. `BobcatSuppressTestSdkWarning` is set because the suite runs from the
  command line and carries no `Microsoft.NET.Test.Sdk` (BOBCAT033). `BobcatProjectAssertions` is off (Traps).
- `Bobcat.Xunit` records every test in a `[BobcatFeature]` class through an assembly attribute its package adds; nothing in
  the fixture changes. `global.json` already puts `dotnet test` on Microsoft.Testing.Platform.
- `Meshstead.Core.Tests` does not reference Bobcat: its tests are unit tests of pure functions.
- **Upgrading**: the three Bobcat packages move together. An upgrade re-runs the full Web suite, including the trap tests
  (`SpecHelperTests`, `SpecWiringTests`); a trap test that goes red after an upgrade means Bobcat changed the behaviour it
  guards, and the mitigation is revisited. Projected assertions are tried again then.

## Running

Specs run with the rest of the suite (`dotnet test --project tests/Meshstead.Web.Tests`, or one class with
`--filter-class "*WebSearchSpecs"`). A failing spec prints its rendered specification under the test's output: each step
helper with `✓` or `✗`, the failed cell's expected and actual value, and the steps that did not run (`○ … — not run`). A marker
comment prints as the heading of the steps under it; one with no step under it prints as `· … — declared`, with no verdict of
its own. A passing spec prints nothing; `BOBCAT_VERBOSE_REPORTS=1` prints passing ones too.
