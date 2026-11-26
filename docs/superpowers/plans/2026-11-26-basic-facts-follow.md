# Basic facts follow a person Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:executing-plans. Steps use checkbox (`- [ ]`) syntax.

**Goal:** A basic fact a person told an agent privately about themselves ("my son Finn turns 4") is used by that agent in any chat where that person is listening, without letting anything else from private chats into rooms.

**Architecture:** The learner marks such facts `Basic` at learning time (private chats only, about the speaker, from their own words). Recall adds, for each listener, their own basic facts as candidates, admitted when every source still reads back for that person alone. The person sees and flips the mark in Settings.

**Tech Stack:** Marten, Wolverine, Vue 3.

**Spec:** `docs/superpowers/specs/2026-11-25-agent-memory-design.md` ("The one rule" exception; "Basic facts follow a person"), amended 2026-11-26. Depends on `2026-11-26-one-memory-page.md` (Settings list) being merged first.

**Reviewed:** Codex (2026-11-26), all taken: the person must be in the room now (fresh membership), not only in the turn's pinned audience; "Keep private" covers every earlier version in that chat and replacement uses the same admission as recall; `memory_forget` of a basic fact only by its person; a test where the person is present but a source no longer reads back.

## Global Constraints

- `Basic` is true only when **all** hold at learning: the chat's home is `person:{P}`; `About == P`; every cited message is P's own; the model said `basic: true`. Otherwise false, whatever the model said. A room-learned fact is never basic.
- A basic fact is a candidate for a turn only when its `About` person is in `ctx.Audience` **and** in the room now by the snapshot read for this step (`org.RoomMembers[ctx.Room]`), `Agent == ctx.Agent`, `OrgId == ctx.Org`; it is admitted only when `ReadByIdsAsync(sources, {About}, org)` returns every source. It never reaches a private chat of anyone else (that person is not in its audience).
- Replacement: a replacer hides its predecessor wherever the replacer itself is admitted (by the same rule: ordinary, or basic for a listener). "Keep private" clears `Basic` on the fact and on every earlier version in the same chat (its `ReplacedBy` chain back); "Share in my rooms" sets it on that one fact.
- `memory_forget` (and its under-lock recheck) accepts a basic fact admitted by the basic rule only when the speaker is its person; for anyone else it answers "There is no memory with that id here."
- Using a basic fact does not set `readPrivate`.
- The hidden-source promise holds for everything else: a listener's turn changes only when a source of a basic fact of a person who is also listening changes.
- Learner prompt, added line, exact: "Set \"basic\" to true only for a fact about the speaker, in their own words, of the kind they would tell anyone: family and the people in their life, their work, where they live, likes and dislikes, plans they have stated. Never for anything about someone else, opinions of others, complaints, health, money, legal or intimate matters, or anything said as a secret."
- Copy, exact: badge "Known in your rooms"; buttons "Keep private", "Share in my rooms".

---

### Task 1: learning marks basic facts

**Files:**
- Modify: `src/Meshstead.Core/Memories/LearnedMemory.cs` (`bool Basic`), `src/Meshstead.Agent/Memories/LearningPrompt.cs` (schema `basic: boolean`, required; the prompt line), `src/Meshstead.Agent/Memories/MemoryLearner.cs` (`ParseAndValidate` and the insert)
- Test: `tests/Meshstead.Web.Tests/Memories/LearningTests.cs`

- [ ] **Step 1: Write the failing test** `basic_is_kept_only_for_the_speakers_own_fact_in_a_private_chat`: in `PJThread` the model returns three facts with `basic: true`: one about Jeff citing Jeff (kept `Basic`), one about Ella citing Jeff (`About` null, so not `Basic`), and in a room thread one about Jeff citing Jeff (not `Basic`).
- [ ] **Step 2: Run; expected FAIL.**
- [ ] **Step 3: Implement** the Global Constraints rule; a missing or non-boolean `basic` is false.
- [ ] **Step 4: Run; expected PASS.**
- [ ] **Step 5: Commit** `feat: the learner marks a person's basic facts`.

### Task 2: recall uses them where their person listens

**Files:**
- Modify: `src/Meshstead.Core/Memories/LearnedStore.cs` (`RecallAsync` candidates and admission, cards, `SuppressReplacedAsync`, `FindUsableForTurnAsync`; the ranking SQL's `where` gains `or (data->>'Basic' = 'true' and data->>'Home' = any(?) and data->>'About' = home's person)` with the present listeners' `person:` homes), `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (`readPrivate` ignores used basic facts), `src/Meshstead.Tools/Memories/MemoryToolset.cs` (forget rule)
- Test: `tests/Meshstead.Web.Tests/Memories/LearnedRuleTests.cs`, `RecallTests.cs`

**Interfaces:**
- Consumes: `LearnedMemory.Basic` (Task 1).
- Produces: `LearnedStore.IsBasicFor(LearnedMemory m, TurnContext ctx) : bool` (basic, `About` in audience, home `person:{About}`), used by admission and by `DecideNextHandler`.

- [ ] **Step 1: Write the failing tests.**
  - `RecallTests.a_persons_basic_facts_follow_them_into_their_rooms`: Jeff has a basic fact ("Finn turns 4 in December") and a private non-basic one ("Jeff is tired of his boss"), both learned privately by jules. A turn in room G (Jeff and Amanda) is given the basic one, on Jeff's card, and not the other; the reply is not narrowed. In Amanda's private chat with jules, neither. In room G with Jeff removed, neither.
  - `LearnedRuleTests.a_hidden_memory_changes_nothing_a_listener_is_given` gains two cases: a basic fact of Bob (not in the room) that would rank first changes nothing the room's turn is given; a basic fact of Jeff (in the room) whose source chat was deleted is not given.
  - `RecallTests.keeping_a_basic_fact_private_hides_its_earlier_versions_too`: "Finn is 3" (basic) replaced by "Finn is 4" (basic); Jeff keeps the newer private; room G is given neither.
  - `MemoryTests.only_its_person_forgets_a_basic_fact_in_a_room`: in room G, Amanda's turn `memory_forget` on Jeff's basic fact fails; Jeff's succeeds.
- [ ] **Step 2: Run; expected FAIL.**
- [ ] **Step 3: Implement.** Basic candidates are admitted per person (`UsableAsync({About}, …)`), the rest as today; one ranked page mixes both, so ranking stays per memory.
- [ ] **Step 4: Run; expected PASS**, then `--filter "FullyQualifiedName~Memories"`.
- [ ] **Step 5: Commit** `feat: a person's basic facts are known where they are`.

### Task 3: the person sees and flips it

**Files:**
- Create: `src/Meshstead.Web/Memories/SetLearnedBasic.cs` (`PUT /api/me/learned/{id}/basic {"basic": bool}` → 204)
- Modify: `KnownView` (`bool Basic`, `bool CanShare`), `web/src/features/settings/memoriesApi.ts`, `MemoriesPage.vue`
- Test: `tests/Meshstead.Web.Tests/Memories/KnownListTests.cs`, `web/tests/MemoriesPage.spec.ts`, `EndpointAuthorizationTests`

- [ ] **Step 1: Write the failing tests:** Jeff flips his own fact both ways (204, then recall in room G follows); Amanda flipping Jeff's gets 404, as does Jeff on a room-learned fact or one not about him; Vue: a basic row shows "Known in your rooms" and "Keep private", a shareable row "Share in my rooms".
- [ ] **Step 2: Run; expected FAIL.**
- [ ] **Step 3: Implement.** Allowed only when `Home == person:{caller}`, `About == caller`, and usable for the caller; under the source chat's lock (`FetchForExclusiveWriting<ConversationThread>`), rechecked there, as forgetting does.
- [ ] **Step 4: Run; expected PASS**, then the full Web, Core and Vue suites.
- [ ] **Step 5: Commit** `feat: keep a basic fact private, or share one`.

### Task 4: check the sorting before it is turned on

- [ ] Run the learning prompt with `deepseek-flash` (the live agents' model) over 20 written examples: 10 that should be basic (family, work, home town, food likes, a stated plan) and 10 that should not (a complaint about a co-worker, a health worry, money trouble, "don't tell anyone", a fact about someone else). Record each verdict in `docs/research/2026-11-26-basic-sorting-check.md`. Any should-not marked basic → stop and tell the owner before deploying.

## Review Focus

1. A basic fact replaced in the same chat by a non-basic one: in a room the old basic one may still show (its replacer is hidden there). Acceptable (stale, never private); say so in the tests' comment.
2. The person leaves the org or is deleted: their basic facts are no longer candidates anywhere (they are in no audience).
3. Off the record: stamped messages are never sources, so never basic.
