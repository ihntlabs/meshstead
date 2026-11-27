# Core Tests Under Load Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Four Core tests that fail only on a busy machine pass there, and each still fails on the regression it guards.

**Architecture:** The failures came from full runs alongside other suites (load average 12–55 on 12 cores, WSL2), and none reproduces alone. There are three findings, each with its own fix:

1. **The wall clock went backwards.** `an_idle_connection_is_closed_after_the_idle_limit` measured `DateTime.UtcNow - quietFrom` and got **−0.867 s**. A WSL2 clock resync is the likely cause. Fix: `Stopwatch`, which is monotonic.
2. **One measurement stalled.** `a_long_hostile_command_is_checked_quickly` took 1.16 s, against a 1 s limit, on a call that takes 0–3 ms idle. That fits a transient stall: GC or a descheduled thread are both plausible. Fix: up to three tries inside `AssertFast`, so a stall on one try passes while an input that is slow every time still fails. The limit stays 1 s, because the measured regression is 11.7 s.
3. **Sustained load outgrew two fixed-input speed checks.** HTML was seen at 2.52 s against a 1 s limit; the key mask at 10.9 s against 5 s. Fix: raise each limit, checked against a measured regression where one exists.

Measured on this machine, idle, Debug build (2026-11-27). "Mutation" means `RegexOptions.NonBacktracking` removed from the patterns under test:

| Test | Idle | Seen under load | Mutation | Old limit | New limit |
|---|---|---|---|---|---|
| HtmlText unclosed anchors (1,500,000 chars) | 0.9–2.4 s cold, 0.09–0.15 s warm | 2.52 s | 0.28 s: the backtracking `StartTag` passed the old 1 s limit, so this is a plain speed check, not a guard on that option | 1 s | 10 s |
| KeyShapes hostile megabyte (10 kinds) | 31–574 ms per kind | 10.9 s ("field names with no value") | the first kind alone ("a long sk- body") ran past 140 s (killed at 150 s, no kind finished) | 5 s | 30 s |
| DangerousCommands long hostile command (32,000 chars) | 0–3 ms | 1.16 s | 11.7 s (the `rm -r` command, DeleteAllPattern only) | 1 s | 1 s, best of 3 |

**Tech Stack:** .NET 10, xUnit v3, Shouldly.

**Spec:** this plan. Jeff, 2026-11-26/27: fix the tests that fail under load; don't note them for later.

**Out of scope:** the Vue specs get their own investigation. Their failures are mostly timeouts at load 55, plus one real race where a form's submit is sometimes dropped under load.

## Global Constraints

- No production code changes.
- No test is skipped or retried as a whole. Only `AssertFast` retries, at most 3 tries, stopping at the first one within 1 s.
- No shared timing helper.

## Review Focus

- `AssertFast`'s retry lets through a first call that is slow because it is cold, followed by a fast warm one. That is accepted: the 1 s limit is about 333× the cold 3 ms call, and the measured regression is slow on every try.
- The HTML check guards no regex option (see the table). It stays as a coarse speed check at 10 s, with its comment saying so.
- Two Web tests (`ExecuteToolTests` with 4 s ceilings, `WebFetchTests` with a 20 s ceiling) also read the wall clock. They are left alone: those ceilings dwarf a 2 s jump, and neither has failed.

## Rulings from the branch review (Codex, 2026-11-27)

Fix first, then folded in: the masking evidence is per input (the first kind alone passed 140 s); the test is renamed `a_megabyte_of_hostile_text_is_masked_quickly`; `AssertFast` stops its watch before comparing and shows a short command whole; comments state measured times.

## Rulings from the plan review (Codex, 2026-11-27)

Approve with changes. Folded in:
- The mutation proofs were measured before the limits were set (the table above). No step-count estimates or "hours" claims.
- The retry lives only in `AssertFast`, with no shared helper and no sleep-based helper tests.
- The HTML and masking tests are described as fixed-input speed checks.
- The evidence is worded as what it shows: the clock went backwards; a resync is the likely cause.
- The HTML fixture is 1.5 M characters, not 2 M (comment fixed).

---

### Task 1: The idle-limit test reads a clock that only goes forward

**Files:** Modify `tests/Meshstead.Core.Tests/Egress/EgressGateTests.cs:624-638` (add `using System.Diagnostics;` if missing)

- [ ] **Step 1:** Replace `var quietFrom = DateTime.UtcNow;` with `var quiet = Stopwatch.StartNew();` (same place, same comment), and the assertion with `quiet.Elapsed.ShouldBeGreaterThan(TimeSpan.FromSeconds(0.9));`.
- [ ] **Step 2:** Run `dotnet test --project tests/Meshstead.Core.Tests -- --filter-method "*an_idle_connection_is_closed_after_the_idle_limit"`. Expected: PASS. A clock jump can't be staged, so the code change is the evidence.

### Task 2: The speed checks allow a busy machine

**Files:** Modify `tests/Meshstead.Core.Tests/HtmlTextTests.cs:71-81`, `tests/Meshstead.Core.Tests/KeyShapeMaskTests.cs:210-226`, `tests/Meshstead.Core.Tests/DangerousCommandTests.cs:145-170`

- [ ] **Step 1: DangerousCommands.** `AssertFast(string command)` times up to 3 calls of `DangerousCommands.Check(command)` with `Stopwatch` and returns at the first one under 1 s. Otherwise it fails with `"{command[..20]}…: {t1} ms, {t2} ms, {t3} ms; limit 1 s"`. Its comment says why: a stall can hit one call, and a regression is slow on every call (measured 11.7 s).
- [ ] **Step 2: Prove the retry still fails a slow check.** Temporarily add `Thread.Sleep(1100);` before the `Check` call inside `AssertFast` and run `--filter-method "*a_long_hostile_command_is_checked_quickly"`. Expected: FAIL with three timings over 1,100 ms. Remove the sleep.
- [ ] **Step 3: Prove it still catches the regex regression.** Temporarily drop `RegexOptions.NonBacktracking` from `[GeneratedRegex(DeleteAllPattern, …)]` and run the same filter. Expected: FAIL with three timings over 1 s. Restore it and expect PASS.
- [ ] **Step 4: HtmlText.** Use `Stopwatch`, one measurement, limit 10 s. Fix the comment to "1,500,000 characters". Its comment says it is a coarse speed check on a hostile page, with no specific regression measured against it.
- [ ] **Step 5: KeyShapes.** Keep one measurement per kind, limit 30 s. Rewrite the `<summary>`: idle runs take well under a second per kind; with `NonBacktracking` removed the first kind alone ran past 140 s; 30 s allows a busy machine and still fails that.
- [ ] **Step 6:** Run the three classes plus `EgressGateTests`. Expected: all pass.
- [ ] **Step 7: Under load.** Run the full Core suite twice with the Web suite alongside (`--no-build`, both prebuilt). Expected: none of the four tests fails. Record any other failure by name in the PR, with its message.
- [ ] **Step 8:** Commit `test: four Core timing tests allow a busy machine and still catch their regressions`.
