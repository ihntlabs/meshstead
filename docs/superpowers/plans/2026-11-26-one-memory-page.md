# One memory page Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:executing-plans. Steps use checkbox (`- [ ]`) syntax.

**Goal:** Settings, Memory, is one searchable, paged list of what agents know that the caller may read (notes and learned facts together), and an agent that learns from chats saves a note only when asked.

**Architecture:** One read endpoint replaces the two lists: it pages each source newest first behind an `(At, Id)` cursor, keeps the existing usability checks per page, merges, and returns 50. The page is one list with a search box, two filters and "Show more". The `memory_save` description and the platform prompt say "only when asked" for agents that learn.

**Tech Stack:** Wolverine.HTTP, Marten, Vue 3 + TanStack Query, Vitest.

**Spec:** `docs/superpowers/specs/2026-11-25-agent-memory-design.md` (What is kept: Notes; Forgetting: Settings), amended 2026-11-26.

**Reviewed:** Codex (2026-11-26): keep `MemoryView`/`LearnedFromView` and give edit and forget a by-id lookup (taken); room notes and note links are not in the spec's reach because notes record no chat (spec narrowed: the caller's own notes, as today); the paging test must hit a readable home with an unreadable source (taken); the notes-when-asked test checks the description under the learner's real eligibility rule (`memory_search` and learning on), since asking is a prompt rule, not a write rule; forgetting restarts the list from the first page, so a revealed older fact is not skipped.

## Global Constraints

- Page size **50**, newest first, ties by `Id`. Cursor is opaque to the page: `next` from the last response.
- Search `q` (at most 200 characters): a row matches when English `websearch_to_tsquery` matches its text, or its text contains `q` case-insensitively. Empty `q` lists all. No embedding call from Settings.
- Filters: `agent` (an agent id) and `from` (`private`, or `room:{roomId}`). A note's `from` is `private` (notes listed are the caller's own, as today).
- Visibility is unchanged: notes exactly as `MemoryStore.ListForAsync` admits them; learned facts exactly as `LearnedStore.ListForAsync` (usable for the caller alone, replaced ones hidden). Paging must not change what is visible, only how much is returned.
- Copy, exact: heading "What agents know", badges "Pinned" (note) and "Learned", search placeholder "Search what agents know", filter labels "All agents" / "Everywhere" / "Private chats", button "Show more", empty "Nothing yet. Agents learn from your chats after they go quiet."
- `memory_save`, when the agent learns from chats (not `MemoryLearningOff`): "Pin one note that someone asks you to remember (\"remember that…\"), in one short sentence that names who it is about. Everything else people say is learned after the chat goes quiet, so do not save facts on your own." The current text stays for agents with learning off.

---

### Task 1: the read endpoint

**Files:**
- Create: `src/Meshstead.Web/Memories/ListMyKnown.cs` (`GET /api/me/known`)
- Modify: `src/Meshstead.Core/Memories/MemoryStore.cs` (`ListForAsync` gains the page arguments), `src/Meshstead.Core/Memories/LearnedStore.cs` (`ListForAsync` likewise)
- Modify: `src/Meshstead.Web/Memories/ListMyMemories.cs`, `ListMyLearned.cs`: remove the two GET routes; keep `MemoryView` and `LearnedFromView` (PUT returns `MemoryView`; the new endpoint uses `LearnedFromView`); their list tests move to the new endpoint
- Modify: `src/Meshstead.Web/Memories/PutMyMemory.cs`, `DeleteMyMemory.cs`: find the note by id (`MemoryStore.FindForAsync(OrgId, PersonId, Guid id, ct)`, the same admission as the list) instead of through the list, so a note beyond the first page can be edited and forgotten
- Test: `tests/Meshstead.Web.Tests/Memories/KnownListTests.cs`; `EndpointAuthorizationTests` and `WireSurfaceTests` updated for the route

**Interfaces:**
- Produces: `GET /api/me/known?q=&agent=&from=&after=` → `KnownPage(IReadOnlyList<KnownView> Items, string? Next)`; `KnownView(string Kind /* "note"|"learned" */, Guid Id, string Text, string Agent, bool AllAgents, DateTimeOffset At, LearnedFromView? From)`; `From` null for a note.
- `MemoryStore.ListForAsync(OrgId, PersonId, KnownQuery, CancellationToken)` and `LearnedStore.ListForAsync(OrgId, PersonId, KnownQuery, CancellationToken)`, each returning at most `KnownQuery.Take` items older than the cursor, already filtered; `record KnownQuery(string? Q, string? Agent, string? From, DateTimeOffset? BeforeAt, Guid? BeforeId, int Take)` in Core.

- [ ] **Step 1: Write the failing tests** (`KnownListTests`):
  - `the_list_is_notes_and_learned_newest_first_in_pages_of_fifty`: seed 40 notes and 40 learned facts for Jeff at distinct times; first page has 50 items newest first, mixed kinds, `Next` set; the second has 30, `Next` null; no id twice.
  - `search_and_filters_narrow_it`: `q=horses` finds "Mia loves horses" (word) and "horse-riding lessons" (contains); `agent=scout` only scout's; `from=room:{G}` only facts learned in room G.
  - `paging_never_shows_what_the_caller_cannot_read`: 60 facts learned in room G (Jeff's room) each citing a message tagged so Jeff cannot read it, newer than Jeff's 10 readable ones; Jeff's first page is his 10, `Next` null (hidden rows are skipped, not counted). Fails if the source check is removed.
  - `a_note_beyond_the_first_page_can_be_edited_and_forgotten`: 60 notes; PUT and DELETE on the oldest succeed.
- [ ] **Step 2: Run; expected FAIL** (404). `dotnet test --project tests/Meshstead.Web.Tests --filter "FullyQualifiedName~KnownListTests"`
- [ ] **Step 3: Implement.** Each store queries newest first with the cursor, `agent`, `from` and `q` in SQL, fetching `Take` rows at a time and applying its existing admission (and, for learned, replacement suppression) per batch until `Take` admitted or rows run out. The endpoint asks each for 51, merges by `(At desc, Id)`, returns 50 and `Next` = base64 of the 50th's `At|Id` when there is a 51st.
- [ ] **Step 4: Run; expected PASS**, then `--filter "FullyQualifiedName~Memories"`.
- [ ] **Step 5: Commit** `feat: one paged, searchable list of what agents know`.

### Task 2: the page

**Files:**
- Modify: `web/src/features/settings/memoriesApi.ts` (`listKnown(params)`; remove `listMemories`, `listLearned`), `web/src/features/settings/pages/MemoriesPage.vue`, the query keys
- Test: `web/tests/MemoriesPage.spec.ts`

- [ ] **Step 1: Write the failing tests:** one list with "Pinned" and "Learned" badges; a note row keeps Edit, the all-agents switch and Forget, a learned row has Forget and its chat link; typing in the search box (debounced 300 ms) refetches with `q`; "Show more" appends the next page; the empty copy shows when there is nothing.
- [ ] **Step 2: Run; expected FAIL.** In `web`: `pnpm exec vitest run tests/MemoriesPage.spec.ts`
- [ ] **Step 3: Implement** with `useInfiniteQuery` keyed on `(q, agent, from)`; the agent filter lists the agents present in loaded items plus "All agents"; the where filter "Everywhere", "Private chats" and each room seen. Forget and edit invalidate the list.
- [ ] **Step 4: Run; expected PASS**, then the whole Vue suite.
- [ ] **Step 5: Commit** `feat: the memory page is one list`.

### Task 3: notes only when asked

**Files:**
- Modify: `src/Meshstead.Tools/Memories/MemoryToolset.cs` (`MemorySaveTool` description by the agent's learning setting), and where the offered tool definitions are built if the description cannot see the agent
- Test: `tests/Meshstead.Web.Tests/Memories/MemoryTests.cs` (one case)

- [ ] **Step 1: Write the failing test** `an_agent_that_learns_is_told_to_pin_only_when_asked`: the `memory_save` description offered to an agent that learns (has `memory_search`, learning not off: the same rule `MemoryLearnCase.LoadAsync` uses, shared as one method) is the Global Constraints copy; to one with learning off, today's.
- [ ] **Step 2: Run; expected FAIL.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run; expected PASS**, then the full Web and Core suites.
- [ ] **Step 5: Commit** `feat: an agent that learns pins a note only when asked`.

## Review Focus

1. A search term with tsquery syntax (`"`, `-`, `or`) or only stop words: no 500, contains-match still works.
2. A cursor from an old page after a fact is forgotten: no duplicate, no skipped visible row.
3. Thousands of rows the caller cannot read (a big shared org): one page must not load them all; batches stop at `Take` admitted.
