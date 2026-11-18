# Testing

Meshstead's .NET tests are xUnit v3 tests on Microsoft.Testing.Platform. The Web tests (`tests/Meshstead.Web.Tests`) start
the real host once per run with Alba, against a real Postgres (Testcontainers, or `MESHSTEAD_TEST_PG`), and every test goes
through the real endpoints, the real Wolverine handlers and the real Marten store. The only stand-ins are at the edges: the
model (`FakeChatClient`), the search service (`TestSearch`), the web (`TestWebFetch`), the sandbox (`FakeSandbox`) and the
clock (`TestClock`). Nothing stands in for Wolverine or Marten.

New behaviour is written as a **specification**: a test that reads as Given / When / Then and is named by the behaviour it
proves, rendered by [Bobcat](https://wolverinefx.net/guide/testing-with-bobcat). A Bobcat spec is still an ordinary xUnit
test in the same project, on the same fixture, run by the same `dotnet test`.

## Spec or plain fact

| Write a Bobcat spec when | Keep a plain xUnit `[Fact]` when |
|---|---|
| it states a business rule: who may do what, what an answer holds, what is stored, what is sent | it pins a mechanism with no rule a reader would say aloud: a parser's edge, a wire name, a route count, a registration |
| it goes through an endpoint or a handler | it is a unit test in `Meshstead.Core.Tests` of a pure function |
| a reviewer should be able to read the rule without reading the code | it is a guard over the test suite itself (`SpecWiringTests`) |

Every new test in `Meshstead.Web.Tests` that states a rule is a spec. Existing tests are not rewritten; they can be
decorated (below).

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
- **A method is one rule.** `[BobcatSpec]` (or `[BobcatTheory]` with `[BobcatExample("label", …)]` rows when one rule has
  several examples). A rule with two outcomes is two specs: the exemplar above and its sibling
  `an_org_with_its_own_search_setting_searches_its_own_service_and_never_with_another_orgs_key` were one two-row theory.
- **The name states the behaviour**: a subject and a verb in the present tense, the precondition that matters, and a refusal
  read as the refusal (*cannot*, *is not … again*, *is refused*). No *test*, *should*, *verify*, `when_` or `then_`.
- **Given / When / Then are marker comments** (`// Given …`, `// When …`, `// Then …`, `// And …`); the step helpers called
  under each nest beneath it in the rendered spec. Act once: the last act is what every `Then` judges.
- **Step helpers are named after the business fact**, not the mechanism: `[Given("another org searches with Brave under a
  key of its own")]`, not "insert a SearchSetting". They are `public` (Bobcat's interceptor cannot reach a `protected` or
  `private` helper, BOBCAT039). Mechanics with no rule in them (loading a document, reading a stream) stay private.
- **Claims go through `SpecAssert` or a `MeshsteadSpec` step**, so a red spec reports every disagreement, each on its step.
  A Shouldly call in a step helper still works (it throws and ends the spec), but reports only the first wrong.

## Through the real endpoint and the real store

`MeshsteadSpec` (in `tests/Meshstead.Web.Tests/Specs/`) is a `WolverineSpec` from WolverineFx.Bobcat over the fixture's
`IAlbaHost`. Its acts run inside a Wolverine tracked session, which waits for everything the act set going (cascaded
messages, tool calls, the turn's steps).

- **An HTTP act is `WhenRequested(description, person, request, answers: 202)`**: an Alba scenario as that person through
  the real route, and the status it is answered with is part of the act. WolverineFx.Bobcat.Http (`WhenPosted`, `WhenPut`, …)
  is not used: it needs Alba 9, a release candidate, and the suite is on Alba 8.5.3.
- **A message act is `WhenReceived(message)`** (Bobcat's): the message goes through Wolverine as the app would send it.
- **A Given arranges state the act starts from**, through the same code a person would use where that is cheap (the
  fixture's `FamilyAsync`, `SkillWorldAsync`) or by storing the document directly where that is the state (a search
  setting). It never calls the handler under test.
- **A Then reads the real outcome**: the chat's own event stream, the stored document, the requests the search stand-in
  received. Never a mock of Wolverine, a handler or a session.

## A spec must be able to fail

The rule for every test applies to specs unchanged: **a test that cannot fail on the bug it is named for is a finding, not a
nit.** For a spec that means:

- Each spec is seen red under the mutation of the rule it names (in a scratch copy, never the worktree), and the mutation
  and the red are recorded with the work. The rendered spec in the failure output shows which step failed and why.
- Rendering is not evidence. A spec that renders every step green has proved nothing until it has been seen red.
- A data-driven spec is red on the rows the mutation breaks: the outside-mark theory is red on all four rows when
  `web_search` stops declaring outside content, and on the refused-query row alone when the handler stops stamping an
  answer given before the tool ran.

## Traps (Bobcat 1.0.3, WolverineFx.Bobcat 6.64.0)

Each trap below passes a spec that should fail, or breaks the build. Each has a step or a guard in the suite, with a test
that shows it failing on the case it exists for (`SpecHelperTests`, `SpecWiringTests`).

| Trap | What goes wrong | Mitigation |
|---|---|---|
| An absence passes when the act threw | "nothing was sent" is true of an act that failed before it could send | `ThenNone(what, found)`: fails unless an act ran and did not fail. Every absence claim in a spec goes through it |
| `WhenTracked` records no refusal | over Alba, a 403 or a 400 is an act that **succeeded**: `ThenTheActSucceeded` and every absence after it pass | `WhenRequested(…, answers: n)`: any other status fails the act. A spec never acts over HTTP with `WhenTracked` directly |
| `ThenEmitted` and `ThenCaused` are only "contains" | they pass while the handler emits more, or the same thing twice | `ThenExactly(what, actual, expected…)`: the same items, as many, in order. A list the rule pins is claimed with it |
| A missing generator gives an empty spec that passes | without `Bobcat.Generators` nothing is intercepted: no steps render and passing checks record nothing | `SpecWiringTests.every_specification_in_the_suite_has_steps_to_render`: every test of every feature class has steps the generator registered |
| A spec class that is not a feature passes whatever it claims | a `[Fact]` on `MeshsteadSpec` without `[BobcatFeature]` is never recorded, and outside a recording `SpecAssert` records nothing and throws nothing | `SpecWiringTests.every_class_of_specs_is_a_feature` |
| Projected assertions break the build, then the host | `BobcatProjectAssertions` (Shouldly calls rendered as steps) fails with CS9159 on nullable Shouldly parameters (`ShouldBeEmpty`, `ShouldHaveSingleItem`, `ShouldStartWith`); with the warning suppressed, the generated interceptor recurses until the test host overflows its stack | the property stays off. A decorated test renders its marker comments; its Shouldly calls throw as before |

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
4. **Every absence goes through `ThenNone`**, after the act; a bare `ShouldBeEmpty`, `Count == 0` or `ThenNotEmitted` alone is
   a finding.
5. **No "contains" claim stands for a list the rule pins**: `ThenEmitted`, `ThenCaused` and `ShouldContain` are paired with
   `ThenExactly` or replaced by it.
6. **The class is a `[BobcatFeature]`** and each spec renders steps (`SpecWiringTests` is green).
7. **The spec was seen red** under the mutation of its rule, and the mutation is recorded with the work.
8. **Given / When / Then read as the rule**, in the order the code runs, and no comment that is prose starts with a marker
   word (`Given`, `When`, `Then`, `And`, `But`), which would turn it into a step.
9. **A theory's rows each say what they arrange and what they expect** (`requests: 0`), so no row can pass by testing
   nothing.

## Wiring

- `Directory.Packages.props` pins `Bobcat`, `Bobcat.Xunit` and `Bobcat.Generators` at **1.0.3**, and `WolverineFx.Bobcat` at
  `$(WolverineVersion)` (6.64.0), with the other WolverineFx packages. Not `WolverineFx.Bobcat.Http` (Alba 9 only).
- `tests/Meshstead.Web.Tests` references all four. `BobcatSuppressTestSdkWarning` is set because the suite runs from the
  command line and carries no `Microsoft.NET.Test.Sdk` (BOBCAT033). `BobcatProjectAssertions` is off (Traps).
- `Bobcat.Xunit` records every test in a `[BobcatFeature]` class through an assembly attribute its package adds; nothing in
  the fixture changes. `global.json` already puts `dotnet test` on Microsoft.Testing.Platform.
- `Meshstead.Core.Tests` does not reference Bobcat: its tests are unit tests of pure functions.

## Running

Specs run with the rest of the suite (`dotnet test --project tests/Meshstead.Web.Tests`, or one class with
`--filter-class "*WebSearchSpecs"`). A failing spec prints its rendered specification under the test's output: each step
with `✓` or `✗`, the failed cell's expected and actual value, and the steps that did not run. A passing spec prints nothing;
`BOBCAT_VERBOSE_REPORTS=1` prints passing ones too.

## Decorating the existing tests (planned, not done)

The other Web test files can become specs without being rewritten, by **decoration**: `[BobcatFeature("…")]` on the class
and Given / When / Then marker comments in each test, with every assertion left exactly as it is.
`AdminJobTests` is the decorated example (25 tests).

What a script can do, per file:

1. Add `using Bobcat;` and `[BobcatFeature("<the class summary's first sentence>")]` above the class's `[Collection]`.
2. In each `[Fact]` / `[Theory]`, insert `// Given TODO`, `// When TODO` and `// Then TODO` at the arrange / act / assert
   blocks, which the suite separates with blank lines (the act is the block with the first request, `PostAndWaitAsync`,
   `TrackActivity` or `InvokeAsync`).
3. Refuse the file, and list the lines, when an existing comment starts with a marker word, or a test has no blank-line
   blocks to place the markers at.
4. Run the file's class on APPSVR2, then the full suite once per batch of about twenty files.

What a script cannot do: write the sentences. Each `TODO` is replaced by the rule the block states, which takes reading the
test. A review checks the sentences against the code, `grep -rn "// \(Given\|When\|Then\) TODO"` finds any left, and
`SpecWiringTests` fails any test left with no marker.

**Estimate.** `AdminJobTests` (25 tests, 870 lines) took about 12 minutes to narrate after reading it, about half a minute a
test. The 153 test files in the project (about 150 left to decorate) hold 1,852 test attributes; the median file has 9 tests (44 files have 5 or fewer,
72 have 6 to 15, 37 have more). At about 1.5 minutes a file for the mechanics and half a minute a test for the sentences,
that is 2 to 5 minutes a file for the smallest third, about 6 minutes for the median file, 15 to 25 minutes for the largest,
and about 19 agent-hours in all, plus a review pass and the suite runs.

**Risks.**

- **Prose that becomes a step**: a comment directly under a marker joins its sentence, and a comment starting with a marker
  word becomes a step (step 3 refuses those).
- **Identity collisions** (BOBCAT036): two specs reading as the same `{Feature}/{Scenario}`, for example two classes given
  the same feature title. The build refuses them.
- **Theories with `[MemberData]`** get row identities only when they run.
- **Narration that disagrees with the code** reads as a rule the test does not prove. Only a review catches it.
- **Bobcat upgrades**: one maintainer, frequent releases, two breaking redesigns in its first months. Each upgrade re-runs the full suite
  and the trap tests; a trap test going red after an upgrade means a trap moved, and the mitigation is revisited.
- **Projected assertions** stay off until Bobcat writes nullable Shouldly interceptors correctly; turning them on changes what
  a decorated test body means (a run of failed assertions is gathered, not thrown), so it is a separate decision.
