# Learned Memory Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Agents learn short facts from what people say, cite the messages they came from, and use each fact only where everyone listening may read all of its sources; plus off the record per chat.

**Architecture:** A new Marten document `LearnedMemory` per fact, with its source message ids (all from one chat). A quiet-time pass per chat and agent (scheduled from `TurnWriter` as skill reviews are, with its own cursor and claim) asks the agent's model for facts through one tool call and commits under the chat's stream lock. Recall at every step selects candidates by home with one SQL query, ranks by words, meaning (optional embeddings) and recency, and admits each by reading its sources through `IConversationReader.ReadByIdsAsync` as the turn's audience. Off the record is a thread flag stamped onto each person's message.

**Tech Stack:** .NET 10, Wolverine, Marten 9 (`QueryAsync<T>` with `?` positional parameters over `mt_doc_learnedmemory`), pgvector (in the Postgres image), Microsoft.Extensions.AI + OpenAI SDK (embeddings), Vue 3 + TanStack Query.

**Spec:** `docs/superpowers/specs/2026-11-25-agent-memory-design.md`

**Reviewed:** Codex twice, 2026-11-25 (second pass: run fenced by attempt and by memories shown, claim under the lock, prompt budget, coalesced deliveries, off-record save under the lock, Settings room homes, embedder tested beneath. First pass, findings taken: no cross-chat text shown to the learner; plain room messages only as sources, so admission is stable and uncapped; commit under the chat lock; off-record cut as the outside cut; executable SQL contract; own cursor and claim; tests at the real boundaries; wiring). Ruled out of this release: dependency tracking through what a chat already holds (spec, Forgetting).

## Global Constraints

- The one rule: a learned memory is usable by a turn only when **every** cited message comes back from `ReadByIdsAsync(sources, ctx.Audience, org)`. Nothing else admits one, and nothing admits one with no sources.
- Sources are only person messages (`AuthorKind.Person`) with `Tags.Count == 0`, `SharedWith.Count == 0`, scope `room:{the chat's room}`, not `OffRecord`; in a shared room, before the chat's outside mark (`SkillReviewCase.OutsideFrom` semantics); scrubbed with `SecretForms.ScrubText`, and left out if `KeyShapes` still finds a key.
- Candidates: in a private chat (`JobTools.InPrivateChat(ctx)`), home `person:{speaker}` plus `room:{id}` for every room in `org.RoomMembers` holding the speaker; in a shared room, `room:{ctx.Room}` only. Always `OrgId == ctx.Org` and `Agent == ctx.Agent`. These filters run before any ranking.
- A memory's score depends only on itself and the query; ties broken by `At` descending then `Id`. Admission and replacement suppression happen before the 12 are cut; no cap on how many candidates are admitted.
- Numbers: quiet **10 minutes**; **200** messages per run (more reschedules at once); **60** of the chat's own memories shown; a fact at most **300** characters; prompt: **12** memories within **2,000** characters; cards **5** lines per person within **1,200** characters in all; embedding timeout **3 s**.
- Learning runs only after turns not started by a job, for agents with `memory_search` and not `MemoryLearningOff`.
- Writes that touch a chat's memories (learner commit, forget from tool or Settings) take `FetchForExclusiveWriting<ConversationThread>` on the source chat, as `DeleteThreadEndpoint` does, and recheck under it.
- Copy, exact: "Go off the record", "Back on the record", banner "Off the record: nothing said here is remembered.", refusal "This chat is off the record, so nothing is remembered.", agent setting "Learns from chats".
- Tests proportionate: one or two per rule; privacy, persistence and concurrency get theirs at real boundaries (endpoints, scheduled envelopes, `FakeChatClient.HoldCall`); no mocked decisions.

## Review Focus

1. A newcomer to a room: their next room turn may use what was learned there. (Task 2.)
2. The hidden-source invariant: room turn for {Jeff, Amanda}; adding or removing a memory they may not use (another room's, Jeff's private one, one whose chat was deleted, a hidden replacer) changes nothing they are given. (Task 2, one test over these cases.)
3. Chat deleted, or a memory forgotten, while a learning run waits on the model: nothing comes back. (Task 3, `HoldCall`.)
4. An embedding model that hangs or answers with the wrong dimension: recall still returns word and recency matches within 3 s. (Task 4.)
5. An optional turn that read an off-record message while answering an on-record one: skill review is not shown its words or calls. (Task 1.)

---

### Task 1: Off the record (PR 1)

**Files:**
- Modify: `src/Meshstead.Core/Rooms/ThreadEvents.cs` (`MessagePosted` gains `bool OffRecord = false`; new `RecordingChanged`)
- Modify: `src/Meshstead.Core/Rooms/ConversationThread.cs` (`OffRecord`, `Apply(RecordingChanged)`), `MessageRecord.cs`, `MessageRecordProjection.cs`
- Modify: `src/Meshstead.Web/Chat/PostMessage.cs`; create `src/Meshstead.Web/Chat/SetRecording.cs`
- Modify: `src/Meshstead.Web/Chat/ThreadView.cs` and the thread list endpoint that builds it (fill `OffRecord`); `web/src/features/chat/types.ts`, `store.ts` (apply the pushed change to thread state, not only chips), `components/ChatMenu.vue`, `components/Conversation.vue`
- Modify: `src/Meshstead.Core/Memories/MemoryStore.cs`, `src/Meshstead.Tools/Memories/MemoryToolset.cs`
- Modify: `src/Meshstead.Agent/Skills/SkillReviewTranscript.cs`, `ReviewSkillsHandler.cs` (`SkillReviewCase.OffRecordFrom`)
- Test: `tests/Meshstead.Web.Tests/Rooms/OffRecordTests.cs`, `web/tests/ChatMenu.spec.ts`

**Interfaces:**
- Produces: `MessageRecord.OffRecord`; `ConversationThread.OffRecord`; `record RecordingChanged(bool OffRecord, Guid By, DateTimeOffset At)`; `POST /api/threads/{threadId}/record` `{ "offRecord": bool }` → 204; `ThreadView.OffRecord`; `MemorySave.OffRecord`; `SkillReviewCase.OffRecordFrom: DateTimeOffset?` (the first stamped message's `At`).

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task a_message_posted_off_the_record_is_stamped_and_one_after_is_not()
// Jeff posts "a", POST /record true (204), posts "b", POST /record false (204), posts "c": OffRecord a=false, b=true, c=false.
// Amanda (also in G) sees offRecord true on the thread list while it is on.

[Fact] public async Task only_someone_who_may_post_in_the_chat_sets_it()
// Gus, not in G: POST /record → 404, the same body posting gives.

[Fact] public async Task memory_save_refuses_off_the_record_also_after_waiting_for_approval()
// Off the record: memory_save → Failed with the refusal copy; no Memory row. And: a save waiting on its approval card
// (after a web read) when the chat goes off the record → approved → Failed, no row.

[Fact] public async Task a_skill_review_leaves_out_what_was_said_off_the_record_and_everything_agents_did_after()
// Shared room: "@helper how do we ship?" (answered), Jeff posts off the record "keep this quiet" (helper listening, answers),
// back on the record, "@helper No: run the tests first." (answered). Review prompt: has the first question and the correction;
// not "keep this quiet"; no agent message or call from the first stamped message on.
```

Vue `ChatMenu.spec.ts`: shows "Go off the record" when `offRecord` is false and posts `{ offRecord: true }`; "Back on the record" when true.

- [ ] **Step 2: Run; expected FAIL.** `dotnet test --project tests/Meshstead.Web.Tests --filter "FullyQualifiedName~OffRecordTests"`; in `web`: `pnpm exec vitest run tests/ChatMenu.spec.ts`

- [ ] **Step 3: Implement**
- `SetRecording`: the same gate as posting (`MemberOfThreadAsync`, archived refuses as posting does); lock the stream; closed → 404; append `RecordingChanged` only on a change; publish the thread-change broadcast the chat already uses so open clients update.
- `PostMessage`: `OffRecord: thread.OffRecord` on the person's message.
- `MemoryStore.SaveAsync`: in its session, `FetchForExclusiveWriting<ConversationThread>(ctx.Thread)` first (so it serialises with `SetRecording`); `OffRecord` → `MemorySave.OffRecord`, and the `Memory` insert commits in that same session. Where an approval is appended (`ApprovalHandlers.cs:364`, already under the stream lock), a `memory_save` call in a chat that is off the record fails with the refusal copy instead of a card.
- `SkillReviewTranscript.Build` gains `DateTimeOffset? offRecordFrom`: drops stamped person messages, and treats `offRecordFrom` like `outsideFrom` for agent messages and calls (`Calls` takes the earlier of the two). `ReviewSkillsHandler` passes `found.OffRecordFrom`.
- `Conversation.vue`: the banner above the composer while `offRecord`.

- [ ] **Step 4: Run; expected PASS.** Then full: `dotnet test --project tests/Meshstead.Web.Tests`; in `web`: `pnpm test`, `pnpm typecheck`.
- [ ] **Step 5: Commit** `feat: off the record per chat`

---

### Task 2: Learned memories and the rule (PR 2 starts here)

**Files:**
- Create: `src/Meshstead.Core/Memories/LearnedMemory.cs`, `ForgottenSource.cs`, `LearnedStore.cs`
- Modify: `src/Meshstead.Web/Program.cs` (schema: `LearnedMemory` with optimistic concurrency, index `OrgId, Agent, Home`; `ForgottenSource`; Weasel `Extension("vector")` in `opts.Storage.ExtendedSchemaObjects`)
- Modify: `src/Meshstead.Web/Lifecycle/ThreadEraser.cs`, `DeleteRoomHandler.cs`
- Test: `tests/Meshstead.Web.Tests/Memories/LearnedRuleTests.cs`

**Interfaces:**
- Produces:
  - `sealed class LearnedMemory { Guid Id; Guid OrgId; string Agent; string Home; Guid ThreadId; string Text; List<Guid> Sources; Guid? About; Guid? ReplacedBy; float[]? Embedding; string? EmbeddingKey /* "provider/model/dims" */; DateTimeOffset At; }` (`Home` is `person:{id}` or `room:{id}`; every source is in `ThreadId`)
  - `sealed class ForgottenSource { string Id; Guid OrgId; string Agent; Guid MessageId; Guid ThreadId; DateTimeOffset At; static string IdFor(string agent, Guid message) => $"{agent}:{message:N}"; }`
  - `sealed record Recalled(IReadOnlyList<LearnedMemory> Memories, IReadOnlyDictionary<PersonId, IReadOnlyList<LearnedMemory>> Cards)`
  - `sealed class LearnedStore(IQuerySession q, IConversationReader reader)`:
    - `static IReadOnlyList<string> HomesFor(TurnContext ctx, OrgSnapshot org)`
    - `Task<Recalled> RecallAsync(TurnContext ctx, OrgSnapshot org, string query, float[]? vector, string? embeddingKey, CancellationToken ct)`
    - `Task<IReadOnlyList<LearnedMemory>> UsableAsync(IReadOnlySet<PersonId> audience, OrgSnapshot org, IReadOnlyList<LearnedMemory> memories, CancellationToken ct)` (the rule; empty `Sources` never passes)
    - `Task<IReadOnlyList<LearnedMemory>> ListForAsync(OrgId org, PersonId person, CancellationToken ct)` (Settings: home `person:{person}` and `room:{id}` for every shared room the person is in now, every agent; then `UsableAsync({person})`)
    - `static void EraseThread(IDocumentSession s, Guid thread)`; `static void EraseHome(IDocumentSession s, Guid org, string home)`

- [ ] **Step 1: Write the failing tests** (rows seeded directly, sources real posted messages)

```csharp
[Fact] public async Task where_a_memory_may_be_used()
// Private M1 (Jeff/PJ) → used in PJ, not in G. Room M2 (G) → used in G {Jeff,Amanda}, in Jeff's PJ, and in G after Gus joins
// {Jeff,Amanda,Gus}; not in Amanda's private chat after she leaves G. Agent scout's copy of M2's memory → never for helper.

[Fact] public async Task a_hidden_memory_changes_nothing_a_listener_is_given()   // Review Focus 2
// G, {Jeff, Amanda}, query "deploy": 15 visible room memories. Baseline = RecallAsync. Then, one case at a time, add the
// highest-scoring possible hidden memory and assert RecallAsync is equal to baseline (ids, order, cards): another room's;
// Jeff's private one; one whose chat is closed; one with no sources; a hidden memory that replaces a visible one (the visible
// row's ReplacedBy = the hidden one's id): the visible one is still given.

[Fact] public async Task deleting_a_chat_or_room_deletes_what_was_learned_from_it()
// EraseThread via DELETE thread endpoint; EraseHome via room deletion; MemoryLearning claim of the thread deleted too.
```

- [ ] **Step 2: Run; expected FAIL.** `dotnet test --project tests/Meshstead.Web.Tests --filter "FullyQualifiedName~LearnedRuleTests"`

- [ ] **Step 3: Implement**
- Candidate SQL through `q.QueryAsync<LearnedMemory>(sql, params)` with `?` placeholders, against the table Marten maps (use its configured schema; read the table name from `store.Options.Storage.MappingFor(typeof(LearnedMemory))` rather than hard-coding). Filter: `data->>'OrgId' = ?`, `data->>'Agent' = ?`, `data->>'Home' = any(?)` (text array), `data->>'ReplacedBy' is null`. Order: `(coalesce(cosine, 0) + 0.6 * least(1, 10 * ts_rank_cd(to_tsvector('english', data->>'Text'), websearch_to_tsquery('english', ?), 0)) + 0.2 * exp(-age_days / 180)) desc, data->>'At' desc, id`, where `cosine = 1 - ((data->>'Embedding')::vector <=> ?::vector)` only when the query vector is given and `data->>'EmbeddingKey' = ?`, else 0. No full-text index (ranking only, over filtered rows).
- Admission: walk the ordered candidates in pages of 50; per page, one `ReadByIdsAsync` over all its sources as `ctx.Audience`; a memory passes when all its sources came back; stop at 12 or when candidates run out.
- Replacement: a memory whose `ReplacedBy` is set is excluded only if its replacer passes `UsableAsync` for this audience (check the replacer directly, not by rank). Query: drop the `ReplacedBy is null` filter; for rows with it set, check the replacer; cheap because replacers share the thread.
- Cards: separately, per person in `ctx.Audience`, `About == person` among the same homes, newest first, admitted the same way, 5 each, character limit across all.
- Erase: `ThreadEraser.EraseAsync` calls `EraseThread` (delete `LearnedMemory` and `ForgottenSource` where `ThreadId` = thread, and the `MemoryLearning` claims of the thread); `DeleteRoomHandler` calls `EraseHome(org, scope)` beside the `Memory` delete.

- [ ] **Step 4: Run; expected PASS.** Full Web suite.
- [ ] **Step 5: Commit** `feat: learned memories, used only where every source may be read`

---

### Task 3: Learning pass

**Files:**
- Create: `src/Meshstead.Agent/Memories/LearnFromChat.cs` (message, settings), `LearnFromChatHandler.cs`, `MemoryLearner.cs`, `LearningTranscript.cs`, `LearningPrompt.cs`, `src/Meshstead.Core/Memories/MemoryLearning.cs`
- Modify: `src/Meshstead.Core/Rooms/IConversationReader.cs`, `MartenConversationReader.cs` (`ReadSinceAsync`)
- Modify: `src/Meshstead.Agent/Turns/TurnWriter.cs`; `src/Meshstead.Web/Program.cs` (queue `memory`: durable inbox, 2 parallel; `StepTimeoutPolicy` for `LearnFromChat`; schema `MemoryLearning` with optimistic concurrency)
- Modify: `src/Meshstead.Agent/Turns/PromptBuilder.cs` (make `Neutralised` internal-visible to the learner: `internal static`); move `KeyShapes.Holds` (or its check) to `src/Meshstead.Core/Secrets/` and leave a forwarder in Tools
- Modify: `src/Meshstead.Core/Agents/AgentDefinition.cs` (`MemoryLearningOff`), `src/Meshstead.Web/Admin/UpdateAgent.cs`, `ListAgents.cs` (`AgentView.Learns`), the admin agent page and its API type in `web` ("Learns from chats")
- Test: `tests/Meshstead.Core.Tests/Memories/LearningTranscriptTests.cs`, `tests/Meshstead.Web.Tests/Memories/LearningTests.cs`

**Interfaces:**
- Consumes: Task 2's types and `UsableAsync`.
- Produces:
  - `[MessageIdentity("meshstead.memory.learn.v1")] sealed record LearnFromChat(Guid ThreadId, Guid TurnId)`
  - `sealed class MemoryLearning { string Id; Guid ThreadId; string Agent; long UpToVersion; string Outcome /* running|done|stopped|failed */; DateTimeOffset? RunningSince; Guid? Attempt /* new per run */; int Learned; static string IdFor(Guid thread, string agent) => $"{thread:N}:{agent}"; }`
  - `IConversationReader.ReadSinceAsync(ThreadId thread, IReadOnlySet<PersonId> audience, OrgSnapshot org, long afterVersion, int max, CancellationToken ct)` → oldest first, ignoring summaries, visibility as `ReadAsync`
  - `static LearningTranscript LearningTranscript.Build(IReadOnlyList<MessageRecord> messages, Func<MessageRecord,string> author, IReadOnlyList<string> held, DateTimeOffset? outsideFrom, Guid roomId)` with `Text`, `Numbered: IReadOnlyDictionary<int, MessageRecord>`, `UpToVersion` (every message read, shown or not)
  - Tool `memory_learned`: `{"facts":[{"text":string,"cites":[int],"about_speaker":bool,"replaces":string|null}]}`

- [ ] **Step 1: Write the failing tests**

```csharp
// Core, pure:
[Fact] public void shows_only_plain_room_messages_by_people_before_any_outside_read()
// person "a"; agent "b"; person off-record "c"; job "d"; tagged person "e"; shared person "f"; person "g" at outsideFrom;
// person "h" after → Text holds only a (shared room); with outsideFrom null (private) → a, g, h. Numbered maps back; UpToVersion = h's.
[Fact] public void a_message_still_holding_a_key_is_left_out()

// Web, integration:
[Fact] public async Task a_quiet_private_chat_is_learned_from_once()
// Jeff in PJ: "My daughter Ella starts college in August." The ended turn's outbox holds LearnFromChat scheduled 10 min on
// (assert the envelope), invoked explicitly as SkillReviewTests does, model scripted:
// {"facts":[{"text":"Jeff's daughter Ella starts college in August.","cites":[1],"about_speaker":true}]}
// → one LearnedMemory: Home person:Jeff, Agent helper, ThreadId PJThread, Sources [that message], About Jeff. Invoked again → no model call.

[Fact] public async Task facts_that_cite_nothing_shown_or_repeat_one_already_learned_are_dropped()
// cites [99]; cites []; text equal (case, spaces) to a shown memory of this chat without "replaces" → none kept.

[Fact] public async Task a_replacement_hides_the_old_fact_and_only_this_chats_are_shown()
// Same chat: "We deploy on Postgres 16" (id X) learned earlier; new run replaces X → X.ReplacedBy = new id. Another chat's memory
// is not in the prompt.

[Fact] public async Task a_chat_deleted_or_a_source_forgotten_while_the_model_works_keeps_nothing()   // Review Focus 3
// HoldCall on the learner's call; while held: (case 1) DELETE the thread through its endpoint → no row, no claim left;
// (case 2) forget (tool path) a memory of this chat that the run was shown → nothing kept from the run, cursor unchanged;
// (case 3) forget a memory citing the message the new fact cites → that fact dropped. Then the other order: forget after the
// commit (both the tool path, Task 5, and Settings, Task 6) → the memory goes and ForgottenSource is written. Commits under the
// chat lock, so these two orders are the only ones.

[Fact] public async Task nothing_runs_for_a_jobs_turn_an_agent_without_memory_or_learning_off()

[Fact] public async Task a_second_delivery_does_not_take_over_a_running_one()
// HoldCall the first; deliver another LearnFromChat for a later turn → it reschedules itself (RunningSince within the step
// timeout), makes no model call; after release the first commits once.
```

- [ ] **Step 2: Run; expected FAIL.**

- [ ] **Step 3: Implement**
- `TurnWriter`: beside `ReviewSkills`, for each `Reviewed(records, settled)` turn whose agent has `memory_search`, `outbox.ScheduleAsync(new LearnFromChat(threadId, ended), now + 10 min)`.
- Handler: load thread (open), room (not gone or archived, has people), agent (in room, `memory_search`, not `MemoryLearningOff`); not a job's turn. As the skills reviewer: only the agent's latest non-job turn in the chat keeps a delivery alive (an earlier one's ends, so deliveries never pile up; a backlog continuation is sent for that latest turn); an open turn (queued, started, awaiting approval, triggered within 24 h) or the newest message's `At` + 10 min > now → reschedule. Claim under the chat lock (`FetchForExclusiveWriting<ConversationThread>`; closed → return): `running` with `RunningSince` newer than the step timeout → reschedule at its end; else set `running`, a new `Attempt`, `RunningSince`.
- Read: `ReadSinceAsync(thread, roomPeopleNow, org, claim.UpToVersion, 200)`. The transcript holds at most **40,000** characters, each message cut at **4,000**, oldest first; the cursor advances only to the last message read into it. More waiting → after the commit, schedule again now (for the same latest turn).
- Prompt: system text (what to keep: lasting facts, preferences, decisions, dated plans; one sentence naming who it is about; only from the numbered messages; `replaces` names an id from the list; never passwords or keys); this chat's own memories (`ThreadId == thread`, `ReplacedBy == null`, newest 60) as `id  text` inside the untrusted wrapper; then the transcript. One call, `ChatToolMode.RequireSpecific("memory_learned")`, turn timeout, the scrubbing client.
- Validate: drop over 300 characters, no cites, a cite not in `Numbered`, a text equal (case and spaces folded) to a shown memory unless it `replaces` that one; `About` = the author when `about_speaker` and all cites are that one person's; `replaces` only a shown id.
- Commit: one session, `FetchForExclusiveWriting<ConversationThread>(thread)`; closed → delete the claim, keep nothing; reload the claim and go on only if its `Attempt` is this run's; reload the memories that were shown: if any is gone (forgotten or erased meanwhile), keep nothing from this run and leave the cursor where it was (the next run is not shown it); drop facts citing a `ForgottenSource` of this agent; `UsableAsync(roomPeopleNow, org, facts)`; insert kept; set `ReplacedBy` on replaced rows (loaded here, optimistic); claim `UpToVersion`, `done`, `Learned`.

- [ ] **Step 4: Run; expected PASS.** Full Web and Core suites.
- [ ] **Step 5: Commit** `feat: agents learn facts from quiet chats, with their sources`

---

### Task 4: Meaning-based search (optional embeddings)

**Files:**
- Create: `src/Meshstead.Core/Memories/IEmbedder.cs`, `src/Meshstead.Agent/Providers/OpenAiEmbedder.cs`, `src/Meshstead.Agent/Memories/EmbeddingSettings.cs`
- Modify: `src/Meshstead.Web/Program.cs` (bind `Meshstead:Memory:Embeddings:Provider` and `:Model`; `NoEmbedder` when unset), `MemoryLearner.cs` (embed kept facts in one batch)
- Test: `tests/Meshstead.Web.Tests/Memories/EmbeddingTests.cs`

**Interfaces:**
- Produces: `interface IEmbedder { string? Key { get; } Task<float[][]?> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct); }`: null when unset, failed, past 3 s, or any vector not of the expected dimension, non-finite or all zero; never throws except cancellation. `Key` = `"{provider}/{model}/{dims}"`, dims learned from the first good answer.
- `OpenAiEmbedder`: `ProviderDirectory.FindAsync(provider, ct)` (openai-compatible only), the OpenAI SDK embedding client via `Microsoft.Extensions.AI`, provider errors scrubbed of the key as the chat factory does; the 3 s limit enforced with a linked token and `Task.WhenAny` against `TimeProvider`, so a provider that ignores cancellation cannot hold the turn.

- [ ] **Step 1: Write the failing tests** (the real `OpenAiEmbedder` over `ProviderStub` answering `/v1/embeddings`; `TestClock(jumpTimers: true)`)

```csharp
[Fact] public async Task a_paraphrase_finds_the_memory_by_meaning()
// "Ella starts college in August" (vector A) among 11 others; query "when does my kid leave for school" → near A, no shared words → first.
[Fact] public async Task a_hanging_or_wrong_sized_embedder_falls_back_to_words_within_3_seconds()   // Review Focus 4
// stub never completes (and ignores cancellation) → the word match is returned after 3 s of test clock; stub returns 2 dims
// when 4 are expected → same.
[Fact] public async Task a_memory_embedded_by_another_model_is_found_by_words()
// stored vector of 2 dims with another EmbeddingKey; query vector of 4 → the SQL does not fail and the word match is returned.
```

- [ ] **Step 2: Run; expected FAIL.**
- [ ] **Step 3: Implement** as the interfaces say. Recall embeds the trigger's text after `SecretForms.ScrubText`, and only when the trigger is in the history the turn may read.
- [ ] **Step 4: Run; expected PASS.** Full Web suite.
- [ ] **Step 5: Commit** `feat: meaning-based recall when an embedding model is set`

---

### Task 5: Recall in turns, cards, and the memory tools

**Files:**
- Modify: `src/Meshstead.Agent/Turns/DecideNextHandler.cs:216-247`, `src/Meshstead.Agent/Turns/PromptBuilder.cs:149-216`
- Modify: `src/Meshstead.Tools/Memories/MemoryToolset.cs`
- Test: `tests/Meshstead.Web.Tests/Memories/RecallTests.cs`

**Interfaces:**
- Consumes: `LearnedStore.RecallAsync`, `UsableAsync`, `HomesFor`; `IEmbedder`.
- Produces: `PromptBuilder.Build(..., IReadOnlyList<string>? memories = null, IReadOnlyList<string>? learned = null, IReadOnlyList<(string Name, IReadOnlyList<string> Lines)>? cards = null)`. Learned block heading: "What you remember from what people told you (newer replaces older; use it naturally; never say where you heard it):", lines `- [yyyy-MM-dd] text`; cards heading "About the people here:", lines `Name: line; line`. Both inside the untrusted wrapper, after the notes.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task a_room_turn_gets_the_rooms_memories_and_own_word_cards_and_nothing_private()
// G {Jeff, Amanda}: room memory in the prompt; Jeff's private memory not; Amanda's card holds her About=Amanda line from G and not
// Jeff's line about her. A listening turn in G gets the same.
[Fact] public async Task a_private_chat_gets_its_own_and_its_persons_rooms_and_the_reply_is_narrowed()
// PJ: Jeff's own and G's memory present; the step's ReadPrivate is true (G is narrower than PJ's room). A job's turn in PJ gets the same.
[Fact] public async Task memory_search_finds_learned_memories_and_memory_forget_forgets_one()
// search "college" → line with the memory's id; forget → row gone, ForgottenSource per source; forget of an id outside HomesFor → "no memory".
```

- [ ] **Step 2: Run; expected FAIL.**
- [ ] **Step 3: Implement**: with `memory_search`, `RecallAsync` with the trigger's text; `readPrivate |= used.Any(m => TurnOutputs.IsPrivate(m.Home, ctx))` over memories and card lines. `memory_search` returns notes then learned memories (`RecallAsync` with the query); result visibility as today's search (home of the turn). `memory_forget`: id must be a `LearnedMemory` with `OrgId`, `Agent` and a `Home` in `HomesFor(ctx)`, passing `UsableAsync(ctx.Audience)`; delete it and write `ForgottenSource` per source, under the chat lock. A job's turn still never forgets.
- [ ] **Step 4: Run; expected PASS.** Full Web suite.
- [ ] **Step 5: Commit** `feat: turns recall learned memories and people cards`

---

### Task 6: Settings, Memory

**Files:**
- Create: `src/Meshstead.Web/Memories/ListMyLearned.cs`, `ForgetLearned.cs`
- Modify: `web/src/features/settings/memoriesApi.ts`, `pages/MemoriesPage.vue`, `web/src/shared/query/keys.ts`
- Test: `tests/Meshstead.Web.Tests/Memories/LearnedPageTests.cs`, `web/tests/MemoriesPage.spec.ts`

**Interfaces:**
- Produces: `GET /api/me/learned` → `[{ id, text, agent, at, from: { kind: "private" | "room", roomId, roomName, threadId } }]`, newest first, each passing `UsableAsync({caller})`; `DELETE /api/me/learned/{id}` → 204, else 404 as today's memory delete; same chat lock and `ForgottenSource` as the tool.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task a_person_sees_and_forgets_what_was_learned_from_what_they_may_read()
// Jeff: his private one and G's; Amanda: G's only; Jeff deletes G's → gone for Amanda; Gus (not in G) DELETE → 404.
```

Vue: under the notes, "Learned from your chats", each with agent, date and "From your private chat" or "From {room}" linking to `/rooms/:roomId/threads/:threadId`; Forget asks once, then the row goes.

Page description: "What your agents learned from your chats, and the notes they were asked to keep. Something learned in a room is used only where everyone listening can read that room; something you said in private stays in your private chats. Off the record, in a chat's menu, stops anything being learned from it. Forgetting stops new use; replies already given keep what they said."

- [ ] **Step 2: Run; expected FAIL.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run; expected PASS.** Full Web suite; `pnpm test`, `pnpm typecheck`.
- [ ] **Step 5: Commit** `feat: see and forget what agents learned`

---

## After the build

- PR 1: Task 1. PR 2: Tasks 2-6. Deploy records as usual.
- Then the replay in the spec, before anything else is turned on.
