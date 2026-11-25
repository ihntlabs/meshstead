# Memory Per Agent Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A memory from a private chat is used by the agent it was told to, alone with that person; the person may let all their agents use it.

**Owner (Jeff, 2026-11-25):** agents' memories are separate by default, as Hermes's profiles are.

**Architecture:** One flag on `Memory` that only its person sets, `AllAgents`, and one rule in `MemoryStore` for the prompt, search, duplicates and forgetting alike. `Memory.Agent`, stored already, becomes whose it is.

**Tech Stack:** Marten, Wolverine HTTP, Vue 3 with TanStack Query.

**Spec:** `docs/superpowers/specs/2026-11-09-porchlight-design.md` §7 (amended for the owner: one person's memory is separate per agent unless they widen it); `docs/superpowers/plans/2026-11-25-memory.md`.

## Not here: memory in shared rooms, and labels

The owner also wants a memory he says is fine to be used in a shared room, and memories labelled when they are saved. They go together as one design, because that flag holds nearly all the risk: it is the first place something private becomes a room's. What that design must answer (Codex and a research agent, 2026-11-25): what besides the reply it puts in the room (search results, step text, call arguments, approval cards, summaries); the flag turned off while a reply is being written or a call waits; listening turns (`BySpeaker` admits them); tags; who may widen (the person, never a model); and which is the default, saved narrow with an offer to widen, or labelled fine with an offer to make private.

**Other memory providers** (Hindsight, research of the same day): no conflict, if Postgres stays the one record and a provider only indexes it: it holds the core's one sentence under the memory's id and returns ids, and the core applies this rule to its own record and shows its own text. Extracted facts and summaries carry no memory's flags and are not used. No provider interface until there is one.

## Global Constraints

- **The rule.** In a person's private chat (`JobTools.InPrivateChat`): their memories that are this agent's, or have `AllAgents`. In a shared room: the room's own, for every agent in it, as today. Tags as today.
- False on every memory stored before: those narrow to the agent that saved them. A memory with no agent stored is no agent's until its person gives it to all; Settings shows it as `No agent` with the same switch.
- Only the person sets it, in Settings. No tool takes it as an argument.
- It separates what agents know; it is not a wall between a person's own agents, which share their lists and files. README and the page say so, and that narrowing stops new lookups: a chat that already holds the memory (a reply, a search result, a summary) keeps it.
- The limit of 300 stays the person's, all agents together. `memory_save`'s refusal in a private chat says where to make room: `There are too many memories here. Forget some in Settings, Memory.`
- Tests: what a person would write.

## Codex review (2026-11-25, verdict on the plan with rooms: revise)

Taken: rooms moved out (its findings 2 to 4 are the questions above); the lists caveat said (1); the upgrade said to narrow what is used from now on (5); provider design and mutation exercises out of the tasks (6).

Second round, on this smaller plan (five points, checked against the code, all taken): the switch sends no text; chats keep more than replies; the shared limit; `No agent`; the duplicate test. Not re-reviewed since.

## Review Focus

1. The prompt and `memory_search` disagreeing. (Task 1: one rule)
2. An agent forgetting, or matching as a duplicate, another agent's memory. (Task 1)
3. An edit that does not say the flag. (Task 2)

---

### Task 1: the rule

**Files:** `src/Meshstead.Core/Memories/{Memory,MemoryStore}.cs`, `src/Meshstead.Tools/Memories/MemoryToolset.cs`, `tests/Meshstead.Web.Tests/Memories/MemoryTests.cs`.

**Interfaces (produces):** `Memory.AllAgents` (`bool`, default false); the tests' turn context takes an agent id (`ListTestData.Where` always says `jules`); `MemoryStore.UsableAsync` applies the rule (a `person:` memory needs `AllAgents` or `Agent == ctx.Agent`), so save, search, forget and the prompt follow it.

- [ ] Failing tests: `an_agent_knows_what_it_was_told_and_another_of_the_persons_agents_does_not` (prompt and search; then with `AllAgents`; then off again, in a fresh chat; a job of the person with that agent knows it); `an_agent_forgets_only_what_it_may_use`; `two_agents_may_keep_the_same_words` (both saved while the first is narrow, `Already remembered.` once it is `AllAgents`); `a_full_memory_says_where_to_make_room`; a memory stored without the flag is its agent's alone.
- [ ] `memory_save`: "In a private chat it is kept for that person and this agent". Core and Web suites. Commit.

### Task 2: Settings

**Files:** `src/Meshstead.Web/Memories/{ListMyMemories,PutMyMemory}.cs`, `web/src/features/settings/{memoriesApi.ts,pages/MemoriesPage.vue}`, `README.md`, `docs/handoff/roadmap.md`; `MemoryTests.cs`, `web/tests/MemoriesPage.spec.ts`.

**Interfaces (produces):** `MemoryView.AllAgents`; `PUT /api/me/memories/{id}` takes `{ text?, allAgents? }`; each is left as it is when absent, and neither is 400. The switch sends no text, so a page that is out of date does not undo another tab's edit. The update stays as it is (`Memory` has optimistic concurrency already, and a forgotten memory does not come back).

- [ ] Failing tests: the flag is stored by its owner alone, an edit that does not say leaves it, the switch alone leaves the text. Web: each memory shows `Only {agent}` or `All my agents`, a switch changes it, a refusal shows why.
- [ ] Page description, README "Memory", roadmap. Core, Web and Vue suites. Commit.

Deploy: core only. Live today: one memory, Bill's; after it Scout no longer uses it until the owner says so.
