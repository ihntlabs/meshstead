# Basic and private memories Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:executing-plans. Steps use checkbox (`- [ ]`) syntax.

**Goal:** Every new memory (a learned fact or a note an agent saves) is marked basic or private. A basic one is used by its agent in any room where its person is present; a private one stays as today. The chat shows a line as each memory is added, and its person can flip it there or in Settings.

**Architecture:** The learner and `memory_save` set a `Basic` flag (private chats only). Recall and note reading add, in a shared room under "Where it was said", the basic memories of the people present. A per-chat list feeds the "remembered" line; one PUT flips the flag.

**Tech Stack:** Marten, Wolverine, Vue 3.

**Spec:** `docs/superpowers/specs/2026-11-25-agent-memory-design.md`, "Basic facts follow a person" (owner, 2026-11-30). Sorting evidence: `docs/research/2026-11-30-basic-sorting-spike.md`.

**History:** replaces `2026-11-26-basic-facts-follow.md` (written 2026-11-26, refreshed and Codex-reviewed 2026-11-29). The owner cut it back on 2026-11-30 ("I don't want to over engineer a memory system here"). Dropped: the presence recheck before streaming or posting, the `ReadBasic` limits on `memory_save`, `KeptPrivate` and chain suppression, the 409 for a superseded id, and a sorting check in the repo (the spike is done). The sorting, plus the person seeing each memory and undoing it, is the protection.

## Global Constraints

- **Marking.** A learned fact is `Basic` only when the model says `basic: true`, the chat's room is private (`MemoryLearnCase.Room.Kind == RoomKind.Private`), and `About` is that room's person. A note is `Basic` only when the model passes `basic: true` to `memory_save` and the note is saved in a private chat (scope `person:{speaker}`). Otherwise false. Existing rows read as false, so no migration is needed.
- **Prompt wording, exact (from the spike).** Learner line, after the `about_speaker` line: "Set \"basic\" to true only when the fact is about the speaker, comes only from their own words, and is the kind of thing they would happily say to anyone: their family and the people in their life, their work, where they live, likes and dislikes, hobbies, plans they have stated. Never basic: anything about someone else, opinions of others, complaints, health, money, legal or intimate matters, anything said as a secret or that they asked to keep private, or anything they might not want their family or housemates to hear. If you are unsure, set \"basic\" to false." The `memory_save` `basic` parameter's description is the same sentence.
- **Use.** Only under "Where it was said", and only in a shared room (`!JobTools.InPrivateChat(ctx)` and `org.PrivateRooms?.Contains(ctx.Room) != true`). A basic memory of person P is a candidate when P is in `ctx.Audience` and in `org.RoomMembers[ctx.Room]` of the step's snapshot, and the memory belongs to `ctx.Agent`. A learned one also needs `Home == person:{P}`, `KnownTo == null` and at least one source, and `reader.ReadByIdsAsync(m.Sources, {P}, org)` must return every source. A note needs `Scope == person:{P}`, `Agent == ctx.Agent`, and `VisibilityPolicy.CanSee(P, VisibilityOf(note), org)`. It is never a candidate in a private chat, so it never reaches someone else's.
- **No narrowing.** Using a basic memory does not set `readPrivate`, and it does not make a `memory_search` result the speaker's alone (`Narrows` is false for it). `memory_forget` and `FindUsableForTurnAsync` are unchanged, so a room turn cannot forget someone's basic memory. Its person forgets it in their own chat or in Settings. (My call: this is the smallest choice, and it keeps the memory its person's.)
- **"Everyone here" is unchanged.** There are no basic candidates and no toggle there, and the flag is kept for a switch back.
- **Copy, exact.** The line: "{Agent} remembered: {text} (shared in your rooms)" or "(private)". The buttons: "Keep private" and "Share in my rooms", shown only to the memory's person while its memory reach is "Where it was said". The Settings page description: "something you said in private stays in your private chats." becomes "something you said in private stays in your private chats, unless it is shared in your rooms: a basic fact about you that the agent you told may use where you are."

---

### Task 1: every new memory is marked

**Files:**
- Modify: `src/Meshstead.Core/Memories/LearnedMemory.cs` and `src/Meshstead.Core/Memories/Memory.cs` (`public bool Basic`; `Memory` also gets `public Guid? ThreadId`, the chat it was saved in, which feeds Task 3's line).
- Modify: `src/Meshstead.Agent/Memories/LearningPrompt.cs` (add `basic: boolean` to `ToolSchema` `properties` and `required`, plus the prompt line).
- Modify: `src/Meshstead.Agent/Memories/MemoryLearner.cs` (`CandidateFact` gains `Basic`, read as `ValueKind == JsonValueKind.True`; the insert loop at about line 365 applies the marking rule using `fresh.Room`).
- Modify: `src/Meshstead.Tools/Memories/MemoryToolset.cs` (`MemorySaveTool`: an optional `basic` boolean in the schema) and `src/Meshstead.Core/Memories/MemoryStore.cs` (`SaveAsync(…, bool basic, …)` stores `Basic = basic && scope.Kind == ScopeKind.Person` and `ThreadId = ctx.Thread`).
- Test: `tests/Meshstead.Web.Tests/Memories/LearningTests.cs`, `MemoryTests.cs`

- [ ] **Step 1: Write the failing tests.**
  - `LearningTests.basic_is_kept_only_in_a_private_chat_for_the_speaker`: every fact from the fake model has `basic: true`. In `PJThread`, a fact about Jeff with `about_speaker: true` is stored with `Basic == true`, and a fact about Ella is stored with `Basic == false`. In `GThread`, a fact about Jeff is stored with `Basic == false`.
  - `MemoryTests.memory_save_marks_basic_only_in_a_private_chat`: `memory_save` with `basic: true` in Jeff's private chat stores `Basic == true`. In room G it stores `Basic == false`.
- [ ] **Step 2: Run; expected FAIL.** **Step 3: Implement.** **Step 4: Run; expected PASS.**
- [ ] **Step 5: Commit** `feat: every new memory is basic or private`.

### Task 2: a basic memory is used where its person is

**Files:**
- Modify: `src/Meshstead.Core/Memories/LearnedStore.cs`:
  - `BasicPeople(ctx, org)`: empty under "Everyone here" or outside a shared room; otherwise `ctx.Audience` ∩ `org.RoomMembers[ctx.Room]`.
  - The five candidate `where` clauses (`SearchCandidatesAsync` x3, `RecallCardsAsync` x2) gain `or (data->>'Basic' = 'true' and data->>'KnownTo' is null and data->>'Home' = any(?))`, with the `person:` homes of `BasicPeople`, written once as a shared fragment.
  - Admission runs in two passes: first `UsableAsync(ctx.Audience, …)` as today, then the Use rule for every remaining basic row. This replaces the `UsableAsync` call before each `SuppressReplacedAsync` in recall and cards; `SuppressReplacedAsync` uses the same admission for replacers.
  - `IsBasicFor(m, ctx)`. `Narrows(m, ctx, everyone)` returns false when it holds.
- Modify: `src/Meshstead.Core/Memories/MemoryStore.cs` (`UsableAsync` for a shared room adds the basic notes of `BasicPeople` under the Use rule; `Narrows(note.Scope…)` at its call sites in `DecideNextHandler.cs` lines 265-268 and `MemoryToolset.cs` line 122 skips basic notes of present people, through one `MemoryStore.IsBasicFor(note, ctx)`).
- Test: `tests/Meshstead.Web.Tests/Memories/RecallTests.cs`, `LearnedRuleTests.cs`

- [ ] **Step 1: Write the failing tests.**
  - `RecallTests.a_basic_memory_follows_its_person_into_their_rooms`: jules learned from Jeff in private a basic fact ("Finn turns 4 in December") and a private one ("Jeff is tired of his boss"), and saved a basic note ("Jeff's dog is Biscuit").
    - A turn in room G (Jeff and Amanda) is given the basic fact (on Jeff's card) and the note, but not the private fact, and `ReadPrivate` is false.
    - With Jeff removed from G, and the audience still pinned to both, none of them is given.
    - In Amanda's private chat with jules, none of them is given.
  - `LearnedRuleTests.a_hidden_memory_changes_nothing_a_listener_is_given` gains one case: a basic fact of Jeff's kept from his deleted private chat (`KnownTo == [Jeff]`) changes nothing room G is given.
  - `RecallTests.what_was_said_in_a_room_stays_for_someone_added_later` pins the owner's rule: a fact learned in G, then Gus is added to G, and a turn in G with Gus listening is given it.
- [ ] **Step 2: Run; expected FAIL.** (The newcomer test should already pass: it pins today's behaviour.) **Step 3: Implement.** **Step 4: Run; expected PASS**, then `--filter "FullyQualifiedName~Memories"`.
- [ ] **Step 5: Commit** `feat: a basic memory is known where its person is`.

### Task 3: the line in the chat, and the toggle

**Files:**
- Create: `src/Meshstead.Web/Memories/ListRemembered.cs`, serving `GET /api/threads/{threadId}/remembered`.
  - The room member gate (`RoomAccess.MemberAsync`) applies, so a private chat's list is its person's alone.
  - It returns what was added in this chat that the caller may read, oldest first, at most 50: learned facts with `ThreadId == threadId`, admitted by `UsableAsync({caller})`, and notes with `ThreadId == threadId` that the caller `CanSee`.
  - Each item is `{kind, id, agent, text, basic, at, canMark}`.
- Create: `src/Meshstead.Web/Memories/SetMemoryBasic.cs`, serving `PUT /api/me/known/{id}/basic` with body `{"basic": bool}`, answering 204.
  - Markable means:
    - a learned fact with `Home == person:{caller}`, `About == caller` and `KnownTo == null`;
    - or a note whose scope is `person:{caller}` (`MemoryStore.FindForAsync`);
    - in both cases only while memory reach is "Where it was said".
  - Anything else answers 404, including for an admin.
  - The write is `session.Patch<…>(id).Set(m => m.Basic, basic)`, which does nothing to a row forgotten meanwhile.
- Modify: `src/Meshstead.Messages/` (a new `MemoryAdded(Guid RoomId, Guid ThreadId)` message), `MemoryLearner` (cascades it after a commit that kept at least one fact), `MemorySaveTool` (cascades it after `Saved`), and `src/Meshstead.Web/Chat/LiveMessages.cs` (a handler that sends the existing `LifecycleNotice.ThreadChanged(room, threadId)` to the room's people). This adds no new hub event.
- Modify: `src/Meshstead.Web/Memories/ListMyKnown.cs` (`KnownView` gains `bool? Basic`: null when the caller can't mark the item, else the flag).
- Modify: `tests/Meshstead.Web.Tests/Api/WireSurfaceTests.cs` (`Routes`) and `tests/Meshstead.Web.Tests/Architecture/EndpointAuthorizationTests.cs`: the two routes are `Audience.InlineGate`.
- Modify: `web/src/features/chat/api.ts`, `web/src/features/chat/store.ts` (`onThreadChanged` also invalidates the open chat's remembered query), and a new `web/src/features/chat/components/RememberedLines.vue`.
  - `RememberedLines.vue` shows one muted line per item under the conversation in `ChatPage.vue`, beside `RoomNotices`, using the copy above.
  - The button appears when `canMark`.
- Modify: `web/src/features/settings/memoriesApi.ts` and `pages/MemoriesPage.vue` (the same two buttons when `basic !== null`, plus the description copy).
- Test: `tests/Meshstead.Web.Tests/Memories/KnownListTests.cs`, `web/tests/RememberedLines.spec.ts`

- [ ] **Step 1: Write the failing tests.**
  - `KnownListTests.the_remembered_line_is_for_the_people_of_that_chat`:
    - After jules learns a basic fact in Jeff's private chat, Jeff's list for that chat holds it with `basic: true, canMark: true`.
    - Amanda gets 404 for that chat.
    - In room G, a fact learned there is listed for both Jeff and Amanda, with `canMark: false`.
  - `KnownListTests.only_its_person_flips_a_memory`:
    - Jeff PUTs `false` (204), and a turn in G is no longer given the fact. He PUTs `true` (204), and it is given again.
    - Amanda, and an admin who is not Jeff, get 404, and the row is unchanged.
    - Jeff gets 404 on a fact learned in G.
  - Vue `RememberedLines.spec.ts`:
    - It shows "Jules remembered: Finn turns 4 (shared in your rooms)" with "Keep private", which sends `{ basic: false }`.
    - A private item reads "(private)" with "Share in my rooms".
    - With `canMark: false` there is no button.
- [ ] **Step 2: Run; expected FAIL.** **Step 3: Implement.** **Step 4: Run; expected PASS**, then the full Web, Core and Vue suites on appsvr2 (`ssh jeff@10.0.0.11`, never on the laptop).
- [ ] **Step 5: Commit** `feat: say what was remembered, and let its person keep it private`.

## Review Focus

1. A basic memory never in a private chat, never for a person who isn't in the room by this step's snapshot, never from `KnownTo`, and never without every source reading back for its person.
2. The line's list goes through the member gate and the usual admission, so it shows nobody anything they couldn't already read.
3. A note's `Basic` takes the model's word: a note has no cited messages to check `About` against. It is still limited to the speaker's own private chat.

## Codex (2026-11-30), all taken

1. Forgetting: a basic memory admitted for someone other than the speaker is not forgettable by the speaker. `memory_forget` (notes via `MemoryStore.ForgetAsync`, learned via `LearnedStore` at :57/:408) uses the admission **without** the basic pass; only the memory's own person forgets it (their chat, or Settings). Test: in G, Amanda's `memory_forget` of Jeff's basic note answers "There is no memory with that id here." and the note stays.
2. The remembered route's gate is `RoomAccess.MemberOfThreadAsync` (it resolves the thread's room and refuses closed chats), not `MemberAsync`.
3. The per-thread reads are new methods on `LearnedStore` and `MemoryStore` (`AddedInThreadAsync`), not endpoint queries (`ReadPathTests`).
4. The list is the **newest** 50, shown oldest first.
