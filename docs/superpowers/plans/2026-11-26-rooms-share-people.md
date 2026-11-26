# Rooms that share people Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:executing-plans. Steps use checkbox (`- [ ]`) syntax.

**Goal:** In a shared room, an agent also recalls what it learned or noted in any other room whose people include everyone in this room now, so the same people meeting in a new room are not starting from nothing.

**Architecture:** Only the set of candidate homes for a shared-room turn widens (`LearnedStore.HomesFor`, and the notes' scope list in `MemoryStore`). The one rule still admits each memory by its sources (learned) or its visibility (notes), so nothing a listener may not read gets in.

**Spec:** `docs/superpowers/specs/2026-11-25-agent-memory-design.md`, Recall (amended 2026-11-26: "in a shared room: that room's and those of every other shared room whose people include all of this room's people now; when this room's only person is P, also P's own").

## Global Constraints

- Candidate homes for a shared-room turn in room R with people `Pr = org.RoomMembers[R]` (from the step's snapshot): `room:R`; `room:S` for every other room S in `org.RoomMembers` that is not private and whose people ⊇ `Pr`; and `person:P` when `Pr == {P}`. Private chats: unchanged. Always `Agent == ctx.Agent`.
- `readPrivate`: a memory from another shared room S (people ⊇ R's) does not make the turn private; a `person:` memory used in a room does, as today (the reply is narrowed to that person), so a later joiner of R never reads a reply built from someone's private chat.
- Accepted and stated in the spec: a reply in R built from S's memory stays in R's history for a later joiner who was never in S, as anything said in R does.
- Each agent's memories stay its own.

---

### Task 1: wider homes for shared rooms

**Files:**
- Modify: `src/Meshstead.Core/Memories/LearnedStore.cs` (`HomesFor`), `src/Meshstead.Core/Memories/MemoryStore.cs` (`UsableAsync` reads the same list of scopes for a shared-room turn, not only `ScopeOf(ctx)`; saving stays in `ScopeOf(ctx)`), `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (the `readPrivate` rule above, for notes and learned)
- Test: `tests/Meshstead.Web.Tests/Memories/RecallTests.cs`

**Interfaces:**
- Produces: `LearnedStore.HomesFor(TurnContext, OrgSnapshot)` returns the list above; `MemoryStore` uses it for a shared room's notes.

- [ ] **Step 1: Write the failing test** `a_room_recalls_what_its_people_shared_in_another_room`: rooms A {Jeff, Amanda} and B {Jeff} and C {Jeff, Bob}, all with jules. jules learned "The team ships on Fridays" in A and noted "Standup is at 9" in A. A turn in B is given both and is not narrowed; a turn in C is given neither; a turn in A is given none of B's. Jeff's private fact is given in B (B's only person is Jeff) and that reply is narrowed to Jeff.
- [ ] **Step 2: Run; expected FAIL.** `dotnet test --project tests/Meshstead.Web.Tests --filter "FullyQualifiedName~a_room_recalls_what_its_people_shared"`
- [ ] **Step 3: Implement** the Global Constraints.
- [ ] **Step 4: Run; expected PASS**, then `--filter "FullyQualifiedName~Memories"` (the hidden-source test must still pass unchanged).
- [ ] **Step 5: Commit** `feat: a room recalls what its people shared elsewhere`.

## Review Focus

1. Someone joins room A after B used A's fact: nothing changes for B (B's people ⊆ A's still); someone joins B who is not in A: B stops seeing A's memories at once (fresh snapshot each step).
2. A room with no people (all left): no homes beyond itself.
