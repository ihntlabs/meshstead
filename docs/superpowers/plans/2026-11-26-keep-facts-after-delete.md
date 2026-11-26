# Keep what was learned when a chat is deleted Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:executing-plans. Steps use checkbox (`- [ ]`) syntax.

**Goal:** Deleting a chat (or a room) keeps what agents learned from it by default, usable only among the people who could read it when it went; "Also forget what agents learned here" deletes them as today.

**Architecture:** A learned memory gains `KnownTo` (null while its chat exists). On erasure without "forget", each of the chat's learned memories gets `KnownTo` = the people who could read all its sources at that moment, and is kept; its `ForgottenSource` and claim rows go as today. Admission: a memory with `KnownTo` is usable when every listener is in `KnownTo` (and, under "Everyone here", always).

**Spec:** `docs/superpowers/specs/2026-11-25-agent-memory-design.md`, Forgetting (amended 2026-11-26).

**Reviewed:** Codex (2026-11-26), all taken: the frozen audience holds in both reach modes; it is captured when access closes (in the transaction that closes the chat, or marks the room gone), not at erasure; the "also forget" choice is stored on the deletion record so a resend or room continuation keeps it; Settings lists rows whose chat is gone and forgets them without a chat lock, authorized by the frozen audience; a frozen fact from a private chat narrows the turn and a `memory_search` result as a `person:` memory does; the negative test adds Bob to the original room after the delete, and room deletion's default is tested.

## Global Constraints

- `KnownTo` = for a `person:{P}` home, `[P]`; for a `room:{R}` home, R's people when access closed: captured in the transaction that closes the chat (`DeleteThreadEndpoint`) or marks the room gone (`DeleteRoomEndpoint`), stored on that deletion record with `ForgetLearned`, and applied by the eraser from the record (never from a later snapshot). Set once; never widened. Sources stay as ids (no longer readable). Holds under both memory reach settings.
- A memory with `KnownTo` is a candidate where its home would be today, and also wherever every listener is in `KnownTo` (a deleted room's home is in no snapshot): candidate query adds `data->'KnownTo' @> audience` for the turn's agent and org. It is admitted when `audience ⊆ KnownTo` (the person-alone check for Settings). A frozen fact from a `person:` home sets `readPrivate` and scopes a `memory_search` result to that person, as a live `person:` memory does; one from a room home does as another room's memory does (rooms plan).
- Delete requests carry `forgetLearned: bool` (default false): `DELETE /api/threads/{id}?forgetLearned=true`, `DELETE /api/rooms/{id}?forgetLearned=true`; the choice is persisted on the deletion record (the first request's choice wins), and `ThreadEraser` and `DeleteRoomHandler` read it from there.
- Settings (`ListForAsync` and the list endpoint) includes rows whose chat is gone, with no link; forgetting one (Settings, `memory_forget`) needs no chat lock: a transactional delete authorized by `KnownTo` containing the caller (or the turn's whole audience).
- Copy, exact: confirm dialogs gain a checkbox "Also forget what agents learned here" (unchecked) and the line "Agents keep what they learned from it, for the people who could read it." Settings shows "From a deleted chat" where the chat link was.
- Learning never resumes on a deleted chat (its claim is erased as today); a kept memory cannot be replaced (no chat to learn from) but can be forgotten by anyone in `KnownTo`.

---

### Task 1: keep and freeze on erasure

**Files:**
- Modify: `src/Meshstead.Core/Memories/LearnedMemory.cs` (`List<Guid>? KnownTo`), `src/Meshstead.Core/Memories/LearnedStore.cs` (`EraseThread(session, thread, keep: bool, snapshot)`, `EraseHome` likewise, admission, candidates, `ListForAsync`), `src/Meshstead.Web/Lifecycle/ThreadEraser.cs`, `DeleteRoomHandler.cs`, `DeleteThreadEndpoint.cs`, `DeleteRoomEndpoint.cs` and the erase messages
- Test: `tests/Meshstead.Web.Tests/Memories/LearnedRuleTests.cs` (`deleting_a_chat_or_room_deletes_what_was_learned_from_it` becomes the "forget" case)

- [ ] **Step 1: Write the failing tests:**
  - `a_deleted_chat_keeps_what_was_learned_for_those_who_could_read_it`: jules learned "The team ships on Fridays" in room G {Jeff, Amanda}; G's chat is deleted without forgetting; a turn in room B {Jeff} and Jeff's private chat are given it; a room with Bob is not; Amanda still has it in Settings with no link and can forget it there. Then Bob is added to room G itself: a turn in G is not given it. Room G2 {Jeff, Amanda} is deleted with the default: its facts are kept, frozen to Jeff and Amanda.
  - The existing delete test passes `forgetLearned=true` and still finds nothing left.
- [ ] **Step 2: Run; expected FAIL.**
- [ ] **Step 3: Implement** the Global Constraints, in the erasing transaction (the thread lock the delete takes today).
- [ ] **Step 4: Run; expected PASS**, then `--filter "FullyQualifiedName~Memories"`.
- [ ] **Step 5: Commit** `feat: deleting a chat keeps what was learned, unless asked to forget`.

### Task 2: the dialogs and Settings

**Files:**
- Modify: the delete-chat and delete-room confirm dialogs in `web/src/features/chat/`, the Settings memory row, their api calls
- Test: the dialogs' specs, `web/tests/MemoriesPage.spec.ts`

- [ ] **Step 1: Write the failing tests:** the checkbox and line show; checked sends `forgetLearned=true`, unchecked does not; a kept memory's row says "From a deleted chat".
- [ ] **Step 2: Run; expected FAIL.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run; expected PASS**, then the full Web, Core and Vue suites.
- [ ] **Step 5: Commit** `feat: say what deleting keeps`.

## Review Focus

1. A chat deleted while a learning run is mid-call: the run keeps nothing (closed under the lock, as today); the memories already kept are frozen.
2. Deleting a whole room with several chats: every chat's memories frozen to the room's people at that moment, in the one transaction.
3. A private chat deleted: its facts stay the person's own (`KnownTo = [P]`), and basic facts (later plan) may still follow them only if that plan admits `KnownTo == [About]`.
