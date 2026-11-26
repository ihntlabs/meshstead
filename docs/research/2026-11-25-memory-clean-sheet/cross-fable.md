# Cross-critique: Codex's design, and what to settle

Fable, 2026-11-25. Paths under `/home/jeff/source/porchlight-wt/memory-architecture/src`. Nothing run.

## 1. Attack

**"A grant held when posted and still active" fights the product.**
- A turn's audience is every person in the room, not who is typing **(F** `Meshstead.Agent/Turns/TurnContextBuilder.cs:69`**)**. So the day Dana joins #eng, no earlier #eng memory covers "everyone who could receive the answer". The agent forgets the room, in that room, for good.
- Meanwhile Dana reads the whole history: room visibility is present membership **(F** `Meshstead.Core/Visibility/VisibilityPolicy.cs:34-38`, `Meshstead.Core/Rooms/MartenConversationReader.cs:74`**)**, and the model is handed that same history. The agent "does not know" what is on screen and in its own prompt. Nothing is protected.
- To make it hold, history, summaries and stored replies must all become "since you joined". A reply is stored at room scope **(F** `Meshstead.Agent/Turns/DecideNextHandler.cs:397-399`**)**; its "eventual recipients" are future members, unknowable at commit. Each reply would need a frozen share list, and newcomers would see a room full of holes. That rewrites room visibility.
- No grant IDs exist: one `JoinedAt` time per person, removed on leaving **(F** `Meshstead.Core/Rooms/Room.cs:24`, `RoomOwnership.cs:18,24`**)**.

**Independent supports.** The idea is right, the machinery is early. With one row per telling, the runbook copy already stands alone; grouping is display dedupe. Claim keys, input versions, recording epochs and grant IDs are ceremony until a measured need. A wrong claim key is harmless only while texts are never merged.

**Turn-time conclusions.** The model thinking over top-k facts: free, safe, and not what makes Hindsight feel alive. Nothing accumulates; no card of a person forms. "If saved, record every input the writer saw": a speaking turn saw its whole prompt, so the saved conclusion is as narrow as that turn, and it is written by the one model exposed to injection.

**Gating everything.** Correct, but a list, not a mechanism. The mechanism exists (the private-read mark); Codex does not say memory must feed it.

**Three to five weeks.** Plausible with reads-it-now. With was-there reaching history, replies and summaries, it touches the reader, compaction, `TurnOutputs` and the 785-line `DecideNextHandler`: not under eight.

## 2. Where Codex is right and I was thin

- **Outputs.** I wrote "already narrowed". False for memory: the mark is computed from history and tool results only **(F** `DecideNextHandler.cs:693-700`**)**; the memory block enters the prompt separately **(F** `PromptBuilder.cs:186`**)**. My room turn reading another shared room's facts would post at room scope, and a later joiner of this room who is not in the other reads it. A real leak.
- **Resurrection.** "One transaction" ignores an extractor that read a message before its deletion and commits after. Codex's tombstones and commit-time recheck are needed; likewise for forgetting a fact whose message stays.
- **Off the record** must cancel pending capture, not only skip sources.
- **Release** from free private chat should start with approval, automatic only for narrow routes.
- **The test.** "Change only a hidden source; nothing an unauthorised audience gets may change" beats my "count leaks".
- **My size** was too small: no embedding client exists in the code (grep).

## 3. Settled

| Difference | Recommendation |
|---|---|
| Was-there vs reads-it-now | **Reads-it-now**, because memory must follow the message rule or the agent contradicts the screen. If Jeff means "were", that is one decision about room history (`VisibilityPolicy` plus `JoinedAt`); memory that cites messages then follows with no change. Ask him that, about rooms. |
| Conclusions | Turn-time in release one (free). Background per-view pass second, people cards first, only if the replay shows the gap. Never saved by the speaking turn. |
| Independent supports | One row per telling now, never merged; dedupe at read. Claim keys later. |
| Rooms in release one | Yes, one room. A room turn reads **its own room and released facts only**; other shared rooms are read in private chats only. This removes my leak. |
| Where the rule must reach | Memory block → private-read mark; extractor commit recheck; summaries; tool destinations; jobs; thread erasure (leaves memories today, **F** `Meshstead.Web/Lifecycle/ThreadEraser.cs:32-43`). |
| Broken today? | Under reads-it-now I found none, but did not audit lists and workspace writes. Under was-there, yes: any joiner reads history. |
| First release, honest size | One agent, private chats plus one room, facts with sources, semantic and text recall, forget with tombstones, off the record, silent sorting page. About six pull requests, three to four weeks. |
| Experiment | Codex's hidden-source test as a permanent automated check. The experiment is the replay: stonewall rate, wrong releases, blind preference against Hindsight per wall. Add one join and one in-flight delete. |

## 4. Worth owning over Hindsight per wall?

**Yes: own the small core; do not yet own the engine.** The expensive part of both our designs (tying memory to the private-read mark, erasure, off the record, extraction that cannot resurrect) is needed whoever stores the text; Hindsight per wall removes none of it and adds a second deletion path that raced and kept traces in the test. Per wall also cannot give one agent whose private chat with Jeff links across every room he is in (the fragmentation he named). What is not yet earned is rebuilding consolidation. So: facts with sources in Postgres, turn-time conclusions, and the replay decides whether a background pass, or Hindsight fed per view as a rebuildable cache, supplies the "alive". If stonewalls are rare and per-wall Hindsight is clearly preferred, ship the draft instead.
