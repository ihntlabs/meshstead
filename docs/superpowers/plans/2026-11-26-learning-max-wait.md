# Learning max wait Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:executing-plans. Steps use checkbox (`- [ ]`) syntax.

**Goal:** A chat that never goes quiet for 10 minutes still learns: learning also runs once the oldest message it has not read is an hour old, never while a turn of the chat is running.

**Spec:** `docs/superpowers/specs/2026-11-25-agent-memory-design.md` (Learning, amended 2026-11-26).

**Reviewed:** Codex, first pass (2026-11-26): delivery starvation, the outside cutoff during an open turn, replayed envelopes and learner-only counting; all taken. Second pass: any open turn blocks the cap, whatever its age (taken); one retry per chat while capped and busy (taken: only the latest turn's delivery reschedules); an exact one-hour deadline needing its own wake-up (ruled out: the next delivery after the cap runs it, so learning can land up to about 10 minutes late, which the goal allows).

## Global Constraints

- `MaxWait` **1 hour** (`Meshstead:Memory:LearnMaxWaitMinutes`), `Quiet` stays **10 minutes**.
- The cap never runs learning while any turn of the chat is open (queued, started, awaiting approval), whatever its age (not limited by the 24 h `OpenTurnCounts` window, which still governs the quiet path as today): an open turn may still be reading outside content whose cutoff is stamped before it takes the chat's lock.
- No change to the claim, lease, attempt fencing, commit, cutoffs or backlog continuation.

---

### Task 1: the cap

**Files:**
- Modify: `src/Meshstead.Agent/Memories/LearnFromChat.cs` (`MemoryLearningSettings.MaxWait`), its binding beside `Quiet`
- Modify: `src/Meshstead.Agent/Memories/LearnFromChatHandler.cs`
- Modify: the spec's Learning line is already amended on this branch
- Test: `tests/Meshstead.Web.Tests/Memories/LearningTests.cs`

**Interfaces:**
- Produces: `MemoryLearningSettings.MaxWait: TimeSpan` (default 1 h).

- [ ] **Step 1: Write the failing test** `a_chat_that_never_goes_quiet_learns_after_an_hour`.
  Post a person message to `PJThread` and let its turn end; then every 5 minutes (test clock) post another and let its turn end, 13 times (65 minutes). After each, deliver every captured `LearnFromChat` envelope whose scheduled time has passed, as the scheduler would (the test's existing envelope helpers), so superseded deliveries are delivered too. Count learner calls only (calls whose offered tools include `memory_learned`), not turn calls.
  Assert: no learner call through minute 55; exactly one learner call by minute 75, and the fact it returns (`cites` the first message) is stored. Then, with a turn left awaiting approval (opened at minute 70, never decided) and messages continuing, no further learner call through minute 140, and at most one `LearnFromChat` envelope pending for the chat at any time.
- [ ] **Step 2: Run; expected FAIL** (today every delivery is either superseded or rescheduled to newest + 10 min, so the learner never runs). `dotnet test --project tests/Meshstead.Web.Tests --filter "FullyQualifiedName~a_chat_that_never_goes_quiet"`
- [ ] **Step 3: Implement.** In `Handle`, read the claim (`MemoryLearning.IdFor(thread, agent)`; none → cursor 0) and the oldest message after its cursor as the room's people read it (`ReadSinceAsync(thread, roomPeopleNow, org, cursor, 1, ct)`). `capped` = there is one and `oldest.At + MaxWait <= now`; `anyOpen` = any open turn of the chat, of any age. The superseded-delivery check (`HasNewerEligibleTurnAsync`) returns `[]` unless `capped && !anyOpen`. When `capped && !anyOpen`, run now. Otherwise the due time is as today (`busy ? now + Quiet : newest.At + Quiet`), lowered to `oldest.At + MaxWait` when no turn is open. Under the lock, repeat the same with the reloaded claim and a reader bounded by the stream version the lock read (`MartenConversationReader(session)`, `upToVersion: stream.StartingVersion`), and reuse that reloaded claim for the attempt rather than loading it again.
- [ ] **Step 4: Run; expected PASS**, then `dotnet test --project tests/Meshstead.Web.Tests --filter "FullyQualifiedName~Memories"` all pass.
- [ ] **Step 5: Commit** `fix: a busy chat learns after an hour`.

## Review Focus

1. A superseded delivery that arrives after the cap while the claim is `running`: it reschedules to the lease end (existing path) and then finds nothing new; it must not run twice or stack deliveries without bound.
2. A chat with an approval waiting for hours: no learning until it is decided, as today.
