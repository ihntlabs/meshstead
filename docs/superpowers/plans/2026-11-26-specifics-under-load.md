# Specifics Under Load Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A skill's specifics findings depend only on its text, never on how busy the server is.

**Architecture:** Each specifics pattern has a match timeout that counts as **found** when hit (fail closed). It is 500 ms per pattern per text, but a file may be up to 2 MB (`SkillLimits.MaxFilesBytes`) and the slowest pattern (`UserAtHostColonPattern`) takes about 115 ms on a 1.9 MB file warm, and over 500 ms on its first, unoptimised run. Under load it crosses the timeout and a clean file gets a stored `HostName` or `Id` finding that is not there, which keeps the skill in its chat. The timeout's job is to stop a pattern that has run away (catastrophic backtracking), not to bound ordinary work, so the fixed patterns' timeout is raised to a value no linear pattern on a 2 MB text reaches, even on a busy machine. The name patterns keep 500 ms: they are escaped literals, and the skills digest re-checks them for every listed skill on each view (`SkillStore.KindsNowAsync`, up to `SkillLimits.MaxSkills` = 200), where a long runaway would hold the page.

**Tech Stack:** .NET 10, `System.Text.RegularExpressions` (`[GeneratedRegex]`), xUnit v3, Shouldly.

**Spec:** this plan. Jeff, 2026-11-26: the flaky `one_text_many_times_over_is_one_match_soon` is to be fixed, not noted. The failure seen in five full runs: `Matches` returned `[Email bob@example.com, HostName <null>, Id <null>]` on a clean 1.9 MB file (the timed-out patterns' fail-closed entries).

## Global Constraints

- `SkillSpecifics.TimeoutMilliseconds` = `10_000`, used by the ten fixed `[GeneratedRegex]` patterns.
- New `SkillSpecifics.NameTimeoutMilliseconds` = `500`, used by `NamePattern` (unchanged value).
- A timeout still counts as found and never throws (unchanged).
- No pattern changes, no new options, no retry layer.

## Review Focus

- No backfill: a version's stored findings are only recomputed on its next write, so a finding a busy host added before this change stays until then (judged rare: it needs a file near 2 MB written under load).
- A real runaway fixed pattern now holds a write or the detail view for up to 10 s per pattern per place instead of 0.5 s. This is accepted: the patterns are linear by test (`ten_thousand_lines_are_checked_inside_five_seconds`), and a slow write beats a wrong stored finding.
- `ten_thousand_lines_are_checked_inside_five_seconds` must still catch a nested-quantifier pattern: with a 10 s timeout it goes red on its 5 s clock instead of on a timeout finding. Still red, so still a guard.
- `a_pattern_that_times_out_*` tests pass their own 10 ms regexes and are unaffected.

## Rulings from the plan review (Codex, 2026-11-26)

- Root cause confirmed. Folded in: the name patterns keep 500 ms (the digest loop); the look cap is tested by behaviour, not by a 30 s clock; the write path (`Check`) is tested on the large file; each group's timeout is asserted exactly; no backfill of stored findings, stated above.

---

### Task 1: The timeout guards against runaways, not load

**Files:**
- Modify: `src/Meshstead.Core/Skills/SkillSpecifics.cs:9-19` (the remarks and `TimeoutMilliseconds`)
- Modify: `src/Meshstead.Core/Skills/SkillSpecifics.cs` the `Check(..., patterns, ...)` overload's summary line "The timeout is fail-closed in both directions of load: a busy host can only flag more…"
- Test: `tests/Meshstead.Core.Tests/Skills/SkillSpecificsTests.cs:258-264` and `:429-441`

**Interfaces:** none shared.

- [ ] **Step 1: Change the tests to the new rule.**

Rename `every_pattern_of_the_check_has_a_short_match_timeout` → `every_pattern_of_the_check_has_a_match_timeout_for_runaways_only`; replace its loop's upper-bound line with one assertion per group:

```csharp
pattern.MatchTimeout.ShouldBe(kind == SpecificKind.PersonName ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(10),
    $"a {kind} pattern: names are literals re-checked per listed skill, the fixed patterns must outlast a busy host on a 2 MB file");
```

Replace `one_text_many_times_over_is_one_match_soon` with `one_text_many_times_over_is_one_match_and_no_more_are_looked_at`: the file is 120,000 lines of `bob@example.com` followed by one `eve@example.com`; `Matches` (no `CompleteIn`) is exactly `[new SpecificMatch(SpecificKind.Email, "references/log.md", "bob@example.com")]`, since `eve` lies past the `MaxLooks` (50) cap. This guards the cap by behaviour instead of by a clock.

Add `a_large_clean_file_has_only_its_real_findings`: the same 120,000-line file through `Check("", "", "", [file], ["Other Member"])` is exactly `[new SpecificFinding(SpecificKind.Email, "references/log.md")]`, so the write path (name patterns included) is covered too.

- [ ] **Step 2: Run and watch it fail.**
Run: `dotnet test --project tests/Meshstead.Core.Tests -- --filter-method "*every_pattern_of_the_check_has_a_match_timeout_for_runaways_only"`
Expected: FAIL on the first fixed pattern, `should be 00:00:10 but was 00:00:00.5000000`. The two file tests pass on an idle machine (their failure needs load; Step 4 is their proof).

- [ ] **Step 3: Set `TimeoutMilliseconds = 10_000`, add `NameTimeoutMilliseconds = 500` for `NamePattern`,** and rewrite the remarks: the timeout stops a pattern that has run away; the patterns are linear, and the timeout is set well above what any of them takes on the largest text a skill may hold (2 MB) on a busy host, so a clean skill's findings do not depend on load; a name pattern is a literal and keeps a short timeout because the digest re-checks it per listed skill. Its `<summary>`: "The longest one pattern may spend on one text before it counts as found: far above a linear pattern's time on the largest text a skill may hold, so only a runaway reaches it." Fix the internal `Check` overload's summary to drop the "a busy host can only flag more" sentence.

- [ ] **Step 4: Run the class, then a stress run.**
Run: `dotnet test --project tests/Meshstead.Core.Tests -- --filter-class "*SkillSpecificsTests"` → all pass.
Then the whole Core suite three times while a second Core suite runs alongside (the load that produced the flake): both file tests pass every time.

- [ ] **Step 5: Commit**

```bash
git add src/Meshstead.Core/Skills/SkillSpecifics.cs tests/Meshstead.Core.Tests/Skills/SkillSpecificsTests.cs docs/superpowers/plans/2026-11-26-specifics-under-load.md
git commit -m "fix(skills): a busy host no longer adds specifics findings to a large clean file"
```
