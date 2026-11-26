# Hindsight for Private Chats Implementation Plan

> **On hold (2026-11-25, evening), do not execute.** Probably replaced: see `docs/research/2026-11-25-memory-clean-sheet/`.

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A person who asks for it has their private chats with one agent remembered in a Hindsight bank of their own and recalled before each reply there, so the agent knows them; nothing of it is reachable from anywhere else.

**Architecture:** The chats stay the record. After a private turn ends, a durable message sends that exchange to the bank as one document (the person's message, id: the message's); before a private turn's first step one recall is made and kept on the turn. A small `IMemoryEngine` with one implementation, over HTTP to an address an admin sets, as web search is. What is off the record is never sent; a deleted chat's documents are deleted; a bank can be emptied and filled again from the chats.

**Tech Stack:** Wolverine durable messages and scheduled sends, Marten, `System.Net.Http`, Vue 3 with TanStack Query. Hindsight's HTTP API as of 0.10.3.

**Spec:** `docs/superpowers/specs/2026-11-25-agent-memory-design.md`.

## Global Constraints

- **Private chats only.** Sent from and recalled in a chat whose room is `Room.PrivateRoomId(person, agent)`, heard by that person alone (`JobTools.InPrivateChat`), for a turn no job set going. Checked where it is queued, where it is sent, and where it is recalled. No other turn ever names a bank.
- **Asked for by the person**, per agent, in Settings; never set for them by an admin. The admin sets only the address and key. Asking covers chats from then on, not older ones.
- The page says plainly where it goes: the server at the admin's address, and the model that server uses, read what is sent; that the admin of that server can read it; and that replies already given, backups and that server's logs are not changed by forgetting.
- The bank's id comes from the org, person and agent (a hash, so it names no one) and nothing else. Off the record, forgetting and deleting act on the document ids Meshstead recorded, never on a search.
- Sent: the person's message alone, one document each (id: the message's). Never the agent's reply (it can repeat a page, a file or something forgotten), a tool call, a result, a file, another person's words, or a message from a chat's off-the-record part. Text goes through the secret scrubbing a prompt gets; text that still holds something key-shaped (`KeyShapes`) is not sent. Tagged turns are not sent.
- Recall: one request, budget `low`, at most 1,500 tokens, `prefer_observations` on, 3 seconds. Late, failing or absent: the turn goes on without. Its text enters the prompt as the notebook's does (the untrusted wrapper, after the history) and marks the turn as having read something private, as notes do. Kept on the turn so every step sees the same; erased with it.
- Hindsight down: sends wait in the durable queue with backoff for a day, then are dropped and counted on the page; no reply waits.
- **Revocation wins.** Withdrawing consent, going off the record, forgetting and deleting raise the bank's generation first: recall stops at once, a send carries the generation it was queued under and is not made under an older one, and one that was already in flight is deleted when it returns. Sends and deletes to one bank run one at a time. What was forgotten stays listed (ids only) so a refill leaves it out.
- **One recall a turn, kept.** Its result, or that there was none, is stored with the bank's generation before the model is called; a retry or a compaction reads it back; it is dropped if the generation moved. `ReadPrivate` is set before any tool runs, and a turn that recalled may not save to a shared place by any path that a turn which read private may not.
- Off the record stops everything that records: the bank, the notebook's saves and the skills review.
- A switch to another server erases the old banks first, or says they are left and whose they are.
- One adapter. `IMemoryEngine` is internal to the module; its shape is whatever this needs.
- Tests: what a person would write, against a stub HTTP server. Mutation checks only for: private only, opt-in, off the record, delete, the bank id.
- Usage: Hindsight reports no tokens for queued work, so its model cost is not in Meshstead's usage; the page says so.

## Codex review (2026-11-25, verdict: revise)

Taken: the person's words only; revocation, generations and serial sends; recall made durable; off the record covers the notebook and skills; the API spelled out (create the bank, `operation_id` reused over retries, completion followed, extras off, local caps); private deployment and consent bound to the destination; refill UI and slash aliases after the pilot. Its answer on fragmentation: links across walls are lost, the bank per agent for approved general facts is right, and copy-down is not worth it (stale copies, more erasing): removed from the design.

## Not here

Rooms, sorting, the knowledge bank, the notebook's own changes, importing old chats or another bank, more than one engine, editing a single fact (forgetting is per message or everything), the refill page and `/onrecord` aliases beyond the chat menu (Task 4 keeps `/offrecord` and the menu).

## Spike first (nothing in the product)

Task 0 proves on the owner's Hindsight, in a bank of its own with made-up words, then deletes the bank: document upsert and delete; that a deleted document's facts and the observations drawn from it are not recalled (asked by canary words, and after a consolidation); `low` recall under 3 s; what `async` retain of one message costs and how soon it is recalled; a lost acknowledgment and a retain that finishes after its delete; a canary in one bank never recalled from another; the same at ten concurrent recalls. The owner types the key in; it is never printed or stored in the repository. If observations survive a delete, forgetting empties and refills the bank (Task 3), and the page says it takes a while. If a low recall is slower than 3 s, stop and report.

## Review Focus

1. A turn in a shared room, a job, a listening turn or another person reaching a bank. (Tasks 1, 2)
2. Going off the record, opting out or deleting the chat while a send is queued or running. (Tasks 1, 3)
3. The engine's answer carrying instructions from a web page the agent once read. (Global; Task 2)
4. The engine slow, down, or answering nonsense or very much. (Task 2)
5. The admin changing the address or key while banks exist. (Task 1: the old banks are left, the page says so, and sends go to the new one from then on)

---

### Task 0: the spike

- [ ] A script in the scratchpad (not the repository) with the checks above; results written into this plan under "Spike". Nothing else starts before the owner has seen them.

### Task 1: sending

**Files:** create `src/Meshstead.Core/Memories/{MemoryEngineSetting,MemoryConsent,SentExchange}.cs`, `src/Meshstead.Agent/Memories/{IMemoryEngine,HindsightEngine,MemoryTransport,SendExchange,SendExchangeHandler}.cs`; modify `TurnWriter.cs`, `TurnConfiguration.cs`, `Program.cs`, `ConversationThread.cs`; create `src/Meshstead.Web/Admin/{AdminMemoryEngine,PutMemoryEngine}.cs`, `src/Meshstead.Web/Memories/{GetMemoryConsent,PutMemoryConsent}.cs`.

**Interfaces (produces):**
- `MemoryEngineSetting` (org's: `Url`, `ProtectedKey?`, as `SearchSetting`), `MemoryConsent` (id `{person:N}:{agent}`, `On`, `Since`), `SentExchange` (id the turn's: thread, bank, state `Waiting|Sent|Dropped|Deleting`).
- `interface IMemoryEngine { Task RetainAsync(string bank, string document, string text, DateTimeOffset at, ct); Task<IReadOnlyList<string>> RecallAsync(string bank, string query, ct); Task DeleteAsync(string bank, string document, ct); Task DeleteBankAsync(string bank, ct); }`; `MemoryBank.IdFor(org, person, agent)`.
- `ConversationThread.OffRecord` (event `ThreadOffRecord(By)`, `ThreadOnRecord(By)`, version numbers of both kept), `RecordedFrom`: the earliest version that may be sent.
- `[MessageIdentity("meshstead.memories.send.v1")] SendExchange(Guid ThreadId, Guid TurnId)`, scheduled five minutes after a private turn ends (time to go off the record), queue `memories`. The handler re-reads consent, the thread and the messages under the thread's lock state and drops silently when any rule above fails; it records `SentExchange` before sending, so a delete always knows of it.

- [ ] Failing tests with the stub: `what_is_said_in_private_is_sent_once_and_to_its_own_bank`; `nothing_is_sent_without_the_persons_consent` (nor after it is withdrawn while waiting); `a_shared_room_and_a_job_send_nothing`; `off_the_record_is_never_sent` (from that point, what was waiting, and after going back on); `outside_content_sends_only_the_persons_words`; `a_key_is_not_sent`; Core: `a_banks_id_is_its_persons_agents_and_orgs_alone`.
- [ ] Implement. Core and Web suites. Commit.

### Task 2: recall

**Files:** `src/Meshstead.Agent/Turns/{DecideNextHandler,PromptBuilder,TurnWriter}.cs`, `TurnRecord.cs` (`Recalled`).

- [ ] Failing tests: `a_private_turn_is_given_what_the_bank_recalls_as_data`; `every_step_of_a_turn_sees_the_same_recall`; `a_slow_or_failing_engine_delays_a_reply_by_at_most_its_deadline`; `no_other_turn_asks_the_engine` (shared room, job, another person's chat, listening); an answer is cut to the limit; the text cannot close its wrapper.
- [ ] Implement: at step 1 only, from the trigger message's text cut to 500 characters. Suites. Commit.

### Task 3: forgetting and deleting

**Files:** create `src/Meshstead.Agent/Memories/{ForgetExchange,RefillBank}.cs` and handlers; modify `ThreadEraser.cs`, `PutMemoryConsent.cs`, `DeleteRoomHandler.cs`; `src/Meshstead.Web/Memories/ForgetMyExchange.cs`.

**Interfaces:** `ThreadEraser` returns the thread's `SentExchange`s to delete, which `DeleteExchanges` (durable, retried until done) sends; consent withdrawn: delete the bank, after its waiting sends are dropped; `RefillBank(person, agent)`: delete the bank, then queue every exchange that may be sent (consented, on record, not forgotten, thread open).

- [ ] Failing tests: `deleting_a_chat_deletes_what_it_sent_and_a_send_in_flight_is_deleted_too`; `forgetting_an_exchange_removes_it_and_a_refill_leaves_it_out`; `withdrawing_consent_deletes_the_bank`; a delete that fails is retried and shown.
- [ ] Implement. Suites. Commit.

### Task 4: what people see

**Files:** Admin page for the address and key (beside search); Settings → Memory; chat menu and composer (`ChatMenu.vue`, `Composer.vue`) and badge; README, roadmap.

- [ ] Failing Vue tests: each agent's switch with the plain words above; the chats it holds (title, date, exchanges, `Forget` each, `Forget everything`, `Fill again`); `/offrecord`, `/onrecord` and the menu do the same and show the badge, and are never posted as a message; nothing shows for an agent with no engine set.
- [ ] Implement. Core, Web, Vue suites. Commit.

Deploy: core only. The owner sets the address and key himself, turns it on for Bill, and judges after a few days: did Bill feel like someone who knows him, how much slower were replies, what did Hindsight's model cost.
