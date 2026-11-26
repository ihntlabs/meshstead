# Rooms that share people Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:executing-plans. Steps use checkbox (`- [ ]`) syntax.

**Goal:** In a shared room, an agent also recalls what it learned or noted in any other room whose people include everyone in this room now, so the same people meeting in a new room are not starting from nothing.

**Architecture:** Only the set of candidate homes for a shared-room turn widens (`LearnedStore.HomesFor`, and the notes' scope list in `MemoryStore`). The one rule still admits each memory by its sources (learned) or its visibility (notes), so nothing a listener may not read gets in.

**Spec:** `docs/superpowers/specs/2026-11-25-agent-memory-design.md`, Recall (amended 2026-11-26: "in a shared room: that room's and those of every other shared room whose people include all of this room's people now; when this room's only person is P, also P's own").

**Reviewed:** Codex (2026-11-26), all taken: `memory_search` results holding a `person:` memory are scoped to that person (else a later joiner reads them); notes are read after the embedding wait, with the refreshed snapshot, as learned facts are; `OrgSnapshot` gains which rooms are private; a widened home's notes are this agent's only (exact agent, not the room-notes-are-everyone's rule); the reverse assertion seeds a matching fact in B.

## Global Constraints

- Candidate homes for a shared-room turn in room R with people `Pr = org.RoomMembers[R]` (from the step's snapshot): `room:R`; `room:S` for every other room S in `org.RoomMembers` that is not private and whose people ⊇ `Pr`; and `person:P` when `Pr == {P}`. Private chats: unchanged. Always `Agent == ctx.Agent`.
- `readPrivate`: a memory from another shared room S (people ⊇ R's) does not make the turn private; a `person:` memory used in a room does, as today (the reply is narrowed to that person), so a later joiner of R never reads a reply built from someone's private chat.
- Accepted and stated in the spec: a reply in R built from S's memory stays in R's history for a later joiner who was never in S, as anything said in R does.
- Each agent's memories stay its own: for a home other than this room, notes count only when `Agent == ctx.Agent` (this room's own notes keep today's rule).
- `memory_search` in a shared room: a result that holds any `person:` memory gets that person's scope (narrowed, as a private read), never the room's.
- `DecideNextHandler` reads notes after the embedding call, with the same refreshed snapshot recall uses.
- `OrgSnapshot` gains `IReadOnlySet<RoomId> PrivateRooms` (filled where the snapshot is built) so `HomesFor` can skip private rooms.

---

### Task 1: wider homes for shared rooms

**Files:**
- Modify: `src/Meshstead.Core/Orgs/OrgSnapshot.cs` and `MartenOrgSnapshotSource.cs` (`PrivateRooms`), `src/Meshstead.Core/Memories/LearnedStore.cs` (`HomesFor`), `src/Meshstead.Core/Memories/MemoryStore.cs` (`UsableAsync` reads the same list of scopes for a shared-room turn, not only `ScopeOf(ctx)`; saving and its duplicate check stay in `ScopeOf(ctx)`), `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (the `readPrivate` rule above; notes read after embedding), `src/Meshstead.Tools/Memories/MemoryToolset.cs` (search result scope)
- Test: `tests/Meshstead.Web.Tests/Memories/RecallTests.cs`

**Interfaces:**
- Produces: `LearnedStore.HomesFor(TurnContext, OrgSnapshot)` returns the list above; `MemoryStore` uses it for a shared room's notes.

- [ ] **Step 1: Write the failing test** `a_room_recalls_what_its_people_shared_in_another_room`: rooms A {Jeff, Amanda} and B {Jeff} and C {Jeff, Bob}, all with jules. jules learned "The team ships on Fridays" in A and noted "Standup is at 9" in A. jules also learned "Jeff waters the plants" in B. A turn in B is given A's two and is not narrowed; a turn in C is given neither; a turn in A asking about plants is not given B's fact. Jeff's private fact is given in B (B's only person is Jeff), and that reply, and a `memory_search` result in B that finds it, are narrowed to Jeff. scout's notes in A are not given to jules in B.
- [ ] **Step 2: Run; expected FAIL.** `dotnet test --project tests/Meshstead.Web.Tests --filter "FullyQualifiedName~a_room_recalls_what_its_people_shared"`
- [ ] **Step 3: Implement** the Global Constraints.
- [ ] **Step 4: Run; expected PASS**, then `--filter "FullyQualifiedName~Memories"` (the hidden-source test must still pass unchanged).
- [ ] **Step 5: Commit** `feat: a room recalls what its people shared elsewhere`.

## Review Focus

1. Someone joins room A after B used A's fact: nothing changes for B (B's people ⊆ A's still); someone joins B who is not in A: B stops seeing A's memories at once (fresh snapshot each step).
2. A room with no people (all left): no homes beyond itself.
