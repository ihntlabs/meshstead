# Memory Levels Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A memory from a private chat is used by the agent it was told to, alone with that person, until the person says otherwise: by all their agents, in front of others, or both.

**Owner (Jeff, 2026-11-25):** agents' memories are separate by default, as Hermes's profiles are; a memory he says is fine may be used in a shared room, so an agent is one and the same there. Labelling memories automatically when they are saved, with a line in the chat, is piece 2 and not here.

**Architecture:** Two flags on `Memory` that only a person sets, `AllAgents` and `InRooms` (a scale of three could not say "all my agents, rooms too": an allergy). One rule in `MemoryStore` decides what a turn may use, for the prompt, search, duplicates and forgetting alike. Postgres stays the one record of what is remembered; no provider interface yet.

**Tech Stack:** Marten, Wolverine HTTP, Vue 3 with TanStack Query.

**Spec:** `docs/superpowers/specs/2026-11-09-porchlight-design.md` §4, §7; `docs/superpowers/plans/2026-11-25-memory.md`. Two amendments to §7, for the owner: a person's memory is separate per agent unless they widen it (the spec has one bank per person), and a later provider (Hindsight) only indexes the core's records: it stores the core's one sentence under the memory's id, returns ids, and the core reads its own record, applies the rule below and shows its own text. Its extracted facts and summaries are not used, since they carry no memory's flags (research of 2026-11-25: providers fit as an index and break as the owner of the text).

## Global Constraints

- Only the person widens, in Settings. No tool, agent or model sets a flag. (Spec §4: promotion is explicit; an agent may not.)
- Both flags are false on every memory stored before them: those narrow to the agent that saved them (`Memory.Agent`, already stored). Nothing is widened by the upgrade.
- A shared room's own memories (`room:`) are as they are today: every agent in the room uses them; the flags are never set on one.
- **The rule.** In a person's private chat (`JobTools.InPrivateChat`): their memories with `AllAgents` or this agent's. In a shared room: the room's own, and the speaker's own with `InRooms` and (`AllAgents` or this agent's), only when the turn is the speaker's own message (`Initiators.BySpeaker`; never a job, an agent's turn or several initiators) and they are in the room. Tags as today: everyone in the audience must be allowed them.
- A personal memory used in a room counts as the room's there: its visibility is the room's with its own tags, and it does not make the turn "read private" (which would narrow the reply to its speaker and refuse the room's saves). It is the person's declassification, by that flag, and the only place it happens.
- A room's turn never saves over, matches as a duplicate, or forgets a personal memory.
- A memory that carries tags cannot be made `InRooms` (400 with a sentence).
- Once an agent has said something in a room, the room has it: turning a flag off stops later use and takes nothing back. Settings says so.
- Tests: what a person would write; a mutation each for the rule's three privacy lines (agent, speaker, flag).

## Review Focus

1. One person's memory used for another member's message in the same room, or for a listening or job turn. (Task 1)
2. A reply in the room that used one: seen by the whole room, and not dropped from what others' turns read. (Task 1)
3. The flag turned off, the person leaving the room, a tag rule added after. (Task 1)
4. `memory_search` and the prompt disagreeing about what may be used. (Task 1: one rule)
5. Someone else's memory id in Settings. (Task 2)

---

### Task 1: the rule

**Files:** `src/Meshstead.Core/Memories/{Memory,MemoryStore}.cs`, `src/Meshstead.Tools/Memories/MemoryToolset.cs`, `src/Meshstead.Agent/Turns/DecideNextHandler.cs`, `tests/Meshstead.Web.Tests/Memories/MemoryTests.cs`.

**Interfaces (produces):** `Memory.AllAgents`, `Memory.InRooms`; `MemoryStore.VisibilityIn(Memory, TurnContext)` (a personal one used in a room: the room's scope with its tags; else `VisibilityOf`), which `DecideNextHandler` uses in place of `m.Scope` for `readPrivate`; `SaveAsync`'s duplicate check and `ForgetAsync` look only at the turn's own scope (and, in a private chat, at what this agent may use).

- [ ] Failing tests: `an_agent_knows_what_it_was_told_and_another_of_the_persons_agents_does_not` (then with `AllAgents`); `a_memory_fine_in_front_of_others_is_used_in_a_room_only_for_its_persons_own_message` (the person's message, another member's, a job's; without the flag; another agent without `AllAgents`); `a_reply_that_used_one_is_the_rooms` (the other member reads it, and it is in the prompt of their next turn); `a_rooms_turn_changes_no_personal_memory`; `a_tag_rule_added_later_keeps_it_out`; a memory stored without the flags is its agent's alone.
- [ ] `memory_save`'s description: in a private chat it is kept for that person and this agent.
- [ ] Core and Web suites. Commit.

### Task 2: Settings

**Files:** `src/Meshstead.Web/Memories/{ListMyMemories,PutMyMemory}.cs`, `web/src/features/settings/{memoriesApi.ts,pages/MemoriesPage.vue}`, `README.md`, `docs/handoff/roadmap.md`; `tests/.../MemoryTests.cs`, `web/tests/MemoriesPage.spec.ts`.

**Interfaces (produces):** `MemoryView` gains `AllAgents`, `InRooms`, `Tagged`; `PUT /api/me/memories/{id}` takes `{ text, allAgents?, inRooms? }`, each flag left as it is when absent; a person's own only (404 otherwise, as today).

- [ ] Failing tests: the flags are stored and only by their owner; a tagged memory refuses `inRooms`; an edit that does not say leaves them. Web: each memory shows `Only {agent}` or `All my agents`, and `OK in shared rooms` with `People there will hear it if it comes up. Turning it off later takes back nothing already said.`; a refused change shows why.
- [ ] README "Memory", the page's description, the roadmap (memory by sensitivity: piece 1 done, piece 2 next). Core, Web and Vue suites. Commit.

Deploy: core only. Before it: the count of memories per agent, so the owner is told what narrows.
